"""Watching live channels through the Plex tuner, on a throwaway DVR with a deliberately bad local provider (about a minute):
one stream shared by everyone on a station, a feed that freezes, one that stutters, a quick retune, and never more than four streams.
Usage: python tests/streams-live.py <folder holding Dvr.Host.dll>"""
import importlib.util
import json
import secrets
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

spec = importlib.util.spec_from_file_location('streams_fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = fixture
spec.loader.exec_module(fixture)
need = fixture.need
SECONDS = 100
# Route, guide id, name, how it behaves.
FEEDS = (('freezes', 'game', 'TSN HD', 'freeze'), ('steady', 'game', 'TSN', 'steady'), ('stutters', 'news', 'CBC', 'stutter'),
         ('film', 'film', 'CTV', 'steady'), ('kids', 'kids', 'Treehouse', 'steady'), ('music', 'music', 'Much', 'steady'), ('dead', 'dead', 'Global', 'dead'))
KEYS = sorted({key for _, key, _, _ in FEEDS})


class Viewer(threading.Thread):
    """Reads a tuner channel the way Plex does and notes when bytes arrived."""
    def __init__(self, url, seconds, path):
        super().__init__(daemon=True)
        self.url, self.seconds, self.path = url, seconds, path
        self.first, self.gap, self.error, self.size = None, 0, None, 0
        self.start()

    def run(self):
        begun = last = time.monotonic()
        try:
            with urllib.request.urlopen(self.url, timeout=30) as reply, open(self.path, 'wb') as out:
                while time.monotonic() - begun < self.seconds:
                    part = reply.read1(65536)
                    now = time.monotonic()
                    if not part:
                        self.error = f'ended after {now - begun:.1f}s'
                        return
                    if self.first is None:
                        self.first = now - begun
                    else:
                        self.gap = max(self.gap, now - last)
                    last = now
                    out.write(part)
                    self.size += len(part)
        except urllib.error.HTTPError as error:
            self.error = f"{error.code} {error.headers['X-HDHomeRun-Error']}"
        except Exception as error:  # the main thread reports it
            self.error = repr(error)


def check_video(path):
    """Decodes everything: pictures shown, seconds covered, and whether the clock ever went backwards or jumped."""
    out = subprocess.run([str(fixture.FP), '-v', 'error', '-select_streams', 'v:0', '-show_entries', 'packet=dts_time', '-of', 'csv=p=0', str(path)],
                         capture_output=True, text=True, timeout=30).stdout
    clock = [float(line.strip(',')) for line in out.split() if line.strip(',') not in ('', 'N/A')]
    steps = [b - a for a, b in zip(clock, clock[1:])]
    decoded = subprocess.run([str(fixture.FF), '-v', 'error', '-i', str(path), '-map', '0:v:0', '-map', '0:a:0', '-f', 'null', '-'],
                             capture_output=True, text=True, timeout=40)
    return {'pictures': len(clock), 'seconds': round(clock[-1] - clock[0], 1), 'back': sum(s <= 0 for s in steps), 'jump': round(max(steps), 2),
            'errors': decoded.stderr.strip().splitlines()[:4]}


def run(artifact, root, media):
    tuner = fixture.port()
    env = {**fixture.child_env(), 'Dvr__MaxConcurrentIngests': '4', 'Dvr__PreRollFeedCheck': 'false', 'Dvr__PlexChannels': 'true',
           'Dvr__PlexTunerPort': str(tuner), 'Dvr__PlexWarmSeconds': '12', 'ASPNETCORE_WEBROOT': str(fixture.REPO / 'src/Dvr.Host/wwwroot')}
    host = fixture.Host(artifact, root, env)
    now = datetime.now(timezone.utc)
    lock, state = threading.Lock(), {'active': 0, 'peak': 0, 'opens': {}}
    behaviour = {route: how for route, _, _, how in FEEDS}
    epoch = time.monotonic()

    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_GET(self):
            route = self.path.removeprefix('/')
            if route in ('playlist', 'guide'):
                fmt = '%Y%m%d%H%M%S +0000'
                body = ('#EXTM3U\n' + ''.join(f'#EXTINF:-1 tvg-id="{key}",{name}\n{upstream}/{r}\n' for r, key, name, _ in FEEDS) if route == 'playlist'
                        else '<tv>' + ''.join(f'<programme channel="{key}" start="{(now - timedelta(minutes=30)).strftime(fmt)}" '
                                              f'stop="{(now + timedelta(minutes=30)).strftime(fmt)}"><title>Show {key}</title></programme>' for key in KEYS) + '</tv>').encode()
                self.send_response(200)
                self.send_header('Content-Length', str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
            how = behaviour.get(route)
            with lock:
                state['opens'][route] = state['opens'].get(route, 0) + 1
            if how in (None, 'dead'):
                self.send_error(404)
                return
            with lock:
                state['active'] += 1
                state['peak'] = max(state['peak'], state['active'])
            try:
                self.send_response(200)
                self.send_header('Content-Type', 'video/mp2t')
                self.end_headers()
                rate = len(media) / SECONDS
                opened = time.monotonic()
                # Everyone joins the same live programme, with the couple of seconds a real provider sends at once.
                sent = int((opened - epoch) * rate) // 188 * 188
                while sent < len(media):
                    t = time.monotonic() - opened
                    if how == 'freeze' and t > 8:
                        self.connection.settimeout(.5)
                        try:
                            if not self.connection.recv(1):
                                break
                        except TimeoutError:
                            pass
                        continue
                    if how == 'stutter' and t % 6 > 3:  # three seconds of video, then three of nothing
                        time.sleep(.1)
                        continue
                    due = min(len(media), int((time.monotonic() - epoch + 2) * rate) // 188 * 188)
                    if due > sent:
                        self.wfile.write(media[sent:due])
                        self.wfile.flush()
                        sent = due
                    time.sleep(.1)
            except OSError:
                pass
            finally:
                with lock:
                    state['active'] -= 1

    with ThreadingHTTPServer(('127.0.0.1', 0), Provider) as provider:
        provider.daemon_threads = True
        upstream = f'http://127.0.0.1:{provider.server_port}'
        threading.Thread(target=provider.serve_forever, daemon=True).start()
        try:
            host.start()
            password = secrets.token_urlsafe(30)
            host.token = host.request('GET', '/csrf')['csrfToken']
            capability = (host.state / 'setup-capability.txt').read_text().strip()
            host.request('POST', '/setup', {'username': 'streams', 'password': password, 'bootstrapCapability': capability})
            host.request('POST', '/session', {'username': 'streams', 'password': password})
            source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': upstream + '/playlist', 'epgUrl': upstream + '/guide', 'enabled': True})
            host.request('POST', f"/sources/{source['id']}/imports")
            lineup = {row['GuideName']: row['URL'] for row in json.load(urllib.request.urlopen(f'http://127.0.0.1:{tuner}/lineup.json', timeout=10))}
            need({'CBC', 'CTV', 'Treehouse', 'Much', 'Global'} <= set(lineup) and upstream not in json.dumps(lineup), f'Plex lineup {lineup}')
            game = next(url for name, url in lineup.items() if name.startswith('TSN'))

            one, two = Viewer(game, 36, root / 'one.ts'), Viewer(game, 36, root / 'two.ts')
            bad = Viewer(lineup['CBC'], 36, root / 'stutter.ts')
            none = Viewer(lineup['Global'], 5, root / 'none.ts')
            time.sleep(6)
            need(state['opens'].get('freezes', 0) + state['opens'].get('steady', 0) == 1, f"two viewers, streams opened: {state['opens']}")
            need(none.error and '807' in none.error, f'dead channel answered {none.error}')
            film = Viewer(lineup['CTV'], 6, root / 'film.ts')
            kids = Viewer(lineup['Treehouse'], 28, root / 'kids.ts')
            time.sleep(4)
            fifth = Viewer(lineup['Much'], 3, root / 'fifth.ts')
            fifth.join(6)
            need(fifth.error and '805' in fifth.error, f'fifth stream answered {fifth.error}')
            film.join(6)
            opens = dict(state['opens'])
            again = Viewer(lineup['CTV'], 5, root / 'again.ts')  # Plex often retunes straight away
            again.join(10)
            need(state['opens'] == opens or state['opens'].get('film') == 1, f"retune opened the feed again: {state['opens']}")
            need(again.first is not None and again.first < 1.5, f'retune took {again.first} {again.error}')
            # CTV is only being kept ready now, so another channel may have its stream.
            much = Viewer(lineup['Much'], 5, root / 'much.ts')
            much.join(12)
            need(not much.error and much.size > 50_000, f'channel kept ready was not given up: {much.error}')
            report = host.request('GET', '/streams')
            need(upstream not in json.dumps(report), 'the report shows a provider address')
            for viewer in (one, two, bad, kids):
                viewer.join(40)
            result = {}
            for name, viewer in (('one', one), ('two', two), ('kids', kids), ('stutter', bad), ('again', again)):
                need(viewer.error is None, f'{name}: {viewer.error}')
                result[name] = {'startedAfter': round(viewer.first, 2), 'longestQuiet': round(viewer.gap, 2), **check_video(viewer.path)}
            print(json.dumps(result, indent=1), flush=True)
            need(state['opens'].get('freezes') and state['opens'].get('steady'), f"no switch to the backup copy {state['opens']}")
            for name, seconds in (('one', 28), ('two', 28), ('kids', 24), ('stutter', 24)):
                seen = result[name]
                # A switch has to wait for the next full picture, and this clip has one a second.
                need(seen['back'] == 0 and seen['jump'] < 1.2, f'{name}: clock {seen}')
                need(seen['seconds'] >= seconds and seen['longestQuiet'] < 2.5, f'{name}: {seen}')
                need(seen['startedAfter'] < 6, f'{name} started slowly: {seen}')
            need(state['peak'] <= 4, f"provider saw {state['peak']} streams")
            until = time.monotonic() + 16
            while (host.request('GET', '/streams')['used'] or state['active']) and time.monotonic() < until:
                time.sleep(.5)
            need(host.request('GET', '/streams')['used'] == 0 and state['active'] == 0, 'a stream stayed open after everyone left')
            for log in root.glob('host-*.log'):
                need(upstream not in log.read_text(errors='replace'), 'the log shows a provider address')
            return {'providerPeak': state['peak'], 'opens': state['opens']}
        except Exception:
            print(json.dumps(state), file=sys.stderr)
            for log in sorted(root.glob('host-*.log')):
                print(log.read_text(errors='replace')[-5000:], file=sys.stderr)
            raise
        finally:
            fixture.stop(host.p)
            for stream in host.logs:
                stream.close()
            provider.shutdown()


if __name__ == '__main__':
    fixture.memory_guard()
    package = Path(sys.argv[1])
    fixture.SCRATCH.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='dvr-streams-', dir=fixture.SCRATCH, ignore_cleanup_errors=True) as folder:
        work = Path(folder)
        clip = work / 'live.ts'
        subprocess.run([str(fixture.FF), '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=25', '-f', 'lavfi', '-i', 'sine=frequency=880:sample_rate=48000',
                        '-t', str(SECONDS), '-c:v', 'libx264', '-preset', 'ultrafast', '-pix_fmt', 'yuv420p', '-g', '25', '-b:v', '800k', '-minrate', '800k',
                        '-maxrate', '800k', '-bufsize', '400k', '-c:a', 'aac', '-muxrate', '1200k', '-f', 'mpegts', str(clip)], check=True, timeout=60)
        print(json.dumps(run(package, work, clip.read_bytes())))
