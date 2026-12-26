"""The whole DVR on a throwaway state folder and port, with a local provider and a stand-in Plex (under two minutes):
records a show while its feed drops, delivers it to Plex, tests every feed, answers every read endpoint and opens every page.
Usage: python tests/whole-app-live.py <folder holding Dvr.Host.dll> <folder for screenshots> [booking]
With 'booking' it only books and cancels a show in the browser.
Needs PLAYWRIGHT_MODULE and PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH for the pages; without them only the endpoints are tried."""
import importlib.util
import json
import os
import re
import secrets
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import uuid
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

spec = importlib.util.spec_from_file_location('whole_fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = fixture
sys.path.insert(0, str(Path(__file__).parent))
import extra_tracks
spec.loader.exec_module(fixture)
need = fixture.need
SECRET = 'hunter2secret'  # stands in for the provider login inside every stream address
LENGTH = 40
# Clip name: picture size, moving, sound.
CLIPS = {'sd': ('640x360', True, True), 'fhd': ('1920x1080', True, True), 'uhd': ('3840x2160', True, True),
         'still': ('1280x720', False, True), 'silent': ('1280x720', True, False)}
# Route, guide id, name, group, clip, drops the line after this many seconds.
FEEDS = (('cbc-sd', 'cbc.ca', 'CA: CBC Toronto', 'CA| GENERAL', 'sd', None), ('cbc-fhd', 'cbc.ca', 'CA: CBC Toronto FHD', 'CA| GENERAL', 'fhd', None),
         ('ctv-uhd', 'ctv.ca', 'CA: CTV Toronto 4K', 'CA| GENERAL', 'uhd', None), ('bbc-fhd', 'bbc1.uk', 'UK: BBC ONE FHD', 'UK| GENERAL', 'still', None),
         ('nbc', 'nbc.us', 'US: NBC New York HD', 'US| GENERAL', 'silent', None), ('court', 'court.us', 'US: Justice Central', 'US| LAW', 'sd', 12),
         ('dead', 'abc.us', 'US: ABC New York', 'US| GENERAL', None, None))
SHOWS = {'cbc.ca': 'Hockey Night', 'ctv.ca': 'The Evening Movie', 'bbc1.uk': 'EastEnders', 'nbc.us': 'Late Show', 'court.us': 'Judge Fixture', 'abc.us': 'Morning News'}


def make(folder, name):
    size, moving, sound = CLIPS[name]
    picture = f'testsrc2=size={size}:rate=25' if moving else f'color=c=blue:size={size}:rate=25'
    path = folder / f'{name}.ts'
    subprocess.run([str(fixture.FF), '-v', 'error', '-f', 'lavfi', '-i', picture, *(['-f', 'lavfi', '-i', 'sine=frequency=880:sample_rate=48000'] if sound else []),
                    '-t', str(LENGTH), '-c:v', 'libx264', '-preset', 'ultrafast', '-pix_fmt', 'yuv420p', '-g', '25', '-b:v', '2M', '-maxrate', '2M', '-bufsize', '2M',
                    *(['-c:a', 'aac'] if sound else []), '-f', 'mpegts', str(path)], check=True, timeout=120)
    # The two shows it records come from channels with teletext and with ad markers.
    extra = {'fhd': 'teletext', 'sd': 'markers'}.get(name)
    return name, extra_tracks.add(path.read_bytes(), extra) if extra else path.read_bytes()


def run(artifact, root, clips, shots):
    now = datetime.now(timezone.utc)
    start, stop = now - timedelta(minutes=10), now + timedelta(seconds=45)
    lock, state = threading.Lock(), {'active': 0, 'peak': 0, 'opens': {}, 'plex': []}
    feeds = {route: (clip, drops) for route, _, _, _, clip, drops in FEEDS}
    plex_root = root / 'plex' / 'IPTV DVR'
    plex_root.mkdir(parents=True)

    class Local(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def answer(self, body, kind='text/plain'):
            self.send_response(200)
            self.send_header('Content-Type', kind)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            path = self.path.split('?')[0]
            if path.startswith('/library'):
                state['plex'].append(self.path)
                self.answer(json.dumps({'MediaContainer': {'Directory': [{'key': '7', 'type': 'show', 'Location': [{'path': str(plex_root.parent)}]}]}
                                        if path == '/library/sections' else {'size': 0}}).encode(), 'application/json')
                return
            if path == '/playlist':
                self.answer(('#EXTM3U\n' + ''.join(f'#EXTINF:-1 tvg-id="{key}" group-title="{group}",{name}\n{upstream}/live/{SECRET}/{route}\n'
                                                  for route, key, name, group, _, _ in FEEDS)).encode())
                return
            if path == '/guide':
                fmt = '%Y%m%d%H%M%S +0000'
                body = '<tv>'
                for key, title in SHOWS.items():
                    for n in range(6):
                        a, b = (start, stop) if n == 0 else (stop + timedelta(minutes=30 * (n - 1)), stop + timedelta(minutes=30 * n))
                        body += (f'<programme channel="{key}" start="{a.strftime(fmt)}" stop="{b.strftime(fmt)}"><title>{title}</title><desc>About it.</desc>'
                                 f'<sub-title>Part {n + 1}</sub-title><episode-num system="onscreen">S02E{n + 1:02}</episode-num></programme>')
                self.answer((body + '</tv>').encode())
                return
            route = path.rsplit('/', 1)[-1]
            clip, drops = feeds.get(route, (None, None))
            with lock:
                state['opens'][route] = state['opens'].get(route, 0) + 1
            if clip is None:
                self.send_error(404)
                return
            with lock:
                state['active'] += 1
                state['peak'] = max(state['peak'], state['active'])
            try:
                self.send_response(200)
                self.send_header('Content-Type', 'video/mp2t')
                self.end_headers()
                media, opened, sent = clips[clip], time.monotonic(), 0
                rate = len(media) / LENGTH
                while sent < len(media) and not (drops and time.monotonic() - opened > drops):
                    due = min(len(media), int((time.monotonic() - opened + 2) * rate) // 188 * 188)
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

    with ThreadingHTTPServer(('127.0.0.1', 0), Local) as local:
        local.daemon_threads = True
        upstream = f'http://127.0.0.1:{local.server_port}'
        threading.Thread(target=local.serve_forever, daemon=True).start()
        host = fixture.Host(artifact, root, {**fixture.child_env(), 'Dvr__MaxConcurrentIngests': '4', 'Dvr__PlexChannels': 'true', 'Dvr__AutomaticFeedFallback': 'true',
                                             'Dvr__PlexTunerPort': str(fixture.port()), 'Dvr__PlexExportRoot': str(plex_root), 'Dvr__PlexServerUrl': upstream,
                                             'Dvr__SonarrConfigPath': str(root / 'none.xml'), 'ASPNETCORE_WEBROOT': str(fixture.REPO / 'src/Dvr.Host/wwwroot')})
        try:
            host.start()
            password = secrets.token_urlsafe(30)
            host.token = host.request('GET', '/csrf')['csrfToken']
            capability = (host.state / 'setup-capability.txt').read_text().strip()
            host.request('POST', '/setup', {'username': 'whole', 'password': password, 'bootstrapCapability': capability})
            host.request('POST', '/session', {'username': 'whole', 'password': password})
            settings = host.request('GET', '/settings')
            host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1 << 30, 'quotaBytes': 3 << 30, 'approveStorageRoot': True, 'approveStoragePolicy': True,
                                                'expectedStorageRoot': settings['storageRoot']})
            source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': f'{upstream}/playlist', 'epgUrl': f'{upstream}/guide', 'enabled': True})
            host.request('POST', f"/sources/{source['id']}/imports")

            def airing(title):
                show = host.rows('SELECT id FROM guide_airings WHERE title=? ORDER BY start_ms', (title,))[0]['id']
                return show, host.request('GET', f'/find/airings/{show}/feeds')['items'][0]['id']

            def book(title):
                show, feed = airing(title)
                chosen = {'airingId': show, 'feedId': feed, 'activateFeed': True, 'acknowledgeUnverifiedCompatibility': True, 'acknowledgeLateStart': True,
                          'prePaddingSeconds': 0, 'postPaddingSeconds': 0}
                ready = host.request('GET', '/recording-readiness?' + '&'.join(f'{k}={str(v).lower() if isinstance(v, bool) else v}' for k, v in chosen.items()))
                need(ready['confirmationAllowed'], f"{title}: {ready['blockers']}")
                return host.request('POST', '/recording-intents', {'clientIntentKey': str(uuid.uuid4()), 'airingId': show, 'feedId': feed,
                                                                   'expectedCatalogueVersion': ready['catalogueVersion'], 'expectedSettingsVersion': ready['settingsVersion'],
                                                                   **{k: v for k, v in chosen.items() if k not in ('airingId', 'feedId')}})
            def browse(only=False):
                started = subprocess.Popen(['node', str(Path(__file__).with_name('whole-app-browser.mjs'))], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                           stderr=subprocess.STDOUT, text=True, encoding='utf-8')
                started.stdin.write(json.dumps({'origin': host.origin, 'username': 'whole', 'password': password, 'shots': str(shots), 'secret': SECRET, 'upstream': upstream, 'only': only}))
                started.stdin.close()
                return started
            if 'booking' in sys.argv[3:]:
                pages = browse(True)
                print(pages.stdout.read()[-6000:], flush=True)
                need(pages.wait(90) == 0, 'booking failed')
                return {'passed': True}
            steady, dropping = book('Hockey Night'), book('Judge Fixture')
            need(host.rows('SELECT name FROM channels WHERE id=?', (airing('Hockey Night')[1],))[0]['name'].endswith('FHD'), 'the sharper copy was not picked first')
            host.request('POST', '/feed-scan')
            chosen = host.request('GET', '/plex-channels')
            names = [x['name'] for x in chosen['items']]
            need(any('CBC' in n for n in names) and chosen['items'][0]['why'] == 'top-ca', f'Plex list {chosen}')
            until, pages = time.monotonic() + 150, None
            while time.monotonic() < until:
                scan = host.request('GET', '/feed-scan')
                kept = {r['id']: r for r in host.request('GET', '/recordings')['items']}
                if all(kept.get(x['recordingId'], {}).get('plex_state') == 'delivered' for x in (steady, dropping)):
                    # The pages are opened while the channel check is still going.
                    if pages is None and os.environ.get('PLAYWRIGHT_MODULE'):
                        pages = browse()
                    if scan['state'] == 'done':
                        break
                time.sleep(3)
            print(json.dumps({'scan': scan, 'recordings': [{k: r.get(k) for k in ('title', 'status', 'reason', 'plex_state', 'gap_count', 'captured_seconds')} for r in kept.values()],
                              'delivered': [str(p.relative_to(plex_root)) for p in plex_root.rglob('*') if p.is_file()], 'peak': state['peak'], 'opens': state['opens'],
                              'plex': sorted(set(state['plex']))}, indent=1), flush=True)
            copies = {f['name']: f for g in host.request('GET', '/stations?search=')['groups'] + host.request('GET', '/stations?search=o')['groups'] for s in g['stations'] for f in s['feeds']}
            seen = {name: (f['quality'], f['test'], f['testProblem']) for name, f in copies.items()}
            print(json.dumps(seen, indent=1), flush=True)
            need(scan['state'] == 'done', 'the channel check never finished')
            need(state['peak'] <= 4, f"provider saw {state['peak']} streams")
            for name, wanted in {'CA: CBC Toronto FHD': ('Full HD', 'good', None), 'CA: CTV Toronto 4K': ('4K', 'good', None), 'UK: BBC ONE FHD': ('HD', 'bad', 'frozen'),
                                 'US: NBC New York HD': ('HD', 'bad', 'no-sound'), 'US: ABC New York': (None, 'bad', 'not-opening')}.items():
                need(name in seen and seen[name][1:] == wanted[1:] and (wanted[0] is None or seen[name][0] == wanted[0]), f'{name}: {seen.get(name)}')
            for booked in (steady, dropping):
                need(kept[booked['recordingId']].get('plex_state') == 'delivered', 'a recording never reached Plex')
            need(any('/library/sections/7/refresh' in x for x in state['plex']) or not fixture_token(), 'Plex was not asked to look')
            for video in plex_root.rglob('*.*'):
                if video.is_file():
                    need(re.fullmatch(r'(Hockey Night|Judge Fixture)/Season 02/\1 - S02E01 - [0-9a-f]{8}( \(Partial\))?\.\w+', video.relative_to(plex_root).as_posix()), f'delivered as {video}')

            # Every read endpoint answers, and none gives away a provider address.
            row = host.rows("SELECT a.id,p.channel_id FROM guide_airings a JOIN programmes p ON p.airing_id=a.id WHERE a.title='EastEnders' ORDER BY a.start_ms LIMIT 1 OFFSET 3")[0]
            show, feed = row['id'], row['channel_id']
            guide = host.rows("SELECT id FROM source_guides WHERE guide_key='bbc1.uk'")[0]['id']
            rec, hour = steady['recordingId'], int(time.time() * 1000)
            window = f'fromUtcMs={hour}&toUtcMs={hour + 7200000}'
            refused = {}
            for path in ('/streams', '/plex-channels', '/feed-scan', '/guide/matches', '/channels/page', '/channels', '/stations?search=bbc', f'/channels/{feed}/feed-history',
                         f'/channels/{feed}/master', f'/find/airings/{show}/feeds', f'/find/airings/{show}/feeds/{feed}', f'/find/airings/{show}/feeds/{feed}/backups',
                         f'/guide/channels?{window}', '/guide/favorites', f'/guide/channels/{guide}/favorite', f'/guide/channels/{guide}/programmes?{window}', f'/find?{window}',
                         '/find?limit=1', '/guide/refresh', '/activity', '/session', '/setup', '/sources', '/guide', '/jobs', '/jobs?view=active', '/recordings', '/recordings?filter=playable',
                         '/recordings?filter=commercials-removed', '/recordings?search=hockey', f'/recordings/{rec}/content-review/feed', '/settings', '/health', '/health/everything', '/ad-settings', '/own-backups', '/plex/episodes/status',
                         '/padding/suggestion?title=EastEnders', '/health/weekly-note', '/cleanup/candidates', '/schedule/outlook', '/series-watch', '/api-credentials',
                         '/integrations/sonarr/airings'):
                try:
                    answer = json.dumps(host.request('GET', path))
                    need(SECRET not in answer and upstream not in answer, f'{path} gives away a provider address')
                except urllib.error.HTTPError as error:
                    refused[path] = f'{error.code} {error.read(200).decode(errors="replace")}'
            print(json.dumps({'refused': refused}, indent=1), flush=True)
            need(not any(answer.startswith('5') for path, answer in refused.items() if 'sonarr' not in path), 'an endpoint failed')

            if pages:
                print(pages.stdout.read()[-6000:], flush=True)
                need(pages.wait(90) == 0, 'a page failed')
            need(host.rows('PRAGMA integrity_check')[0]['integrity_check'] == 'ok', 'database damaged')
            for log in root.glob('host-*.log'):
                need(SECRET not in log.read_text(errors='replace'), 'the log gives away a provider address')
            return {'passed': True, 'providerPeak': state['peak'], 'pages': 'ok' if pages else 'skipped'}
        except Exception:
            for log in sorted(root.glob('host-*.log')):
                print(re.sub(r'(?m)^.*(Hosting\.Diagnostics|Routing|Http\.Result).*\n.*\n', '', log.read_text(errors='replace'))[-6000:], file=sys.stderr)
            raise
        finally:
            fixture.stop(host.p)
            for stream in host.logs:
                stream.close()
            local.shutdown()


def fixture_token():
    """Only true when this PC has a Plex sign-in to send; without one the DVR rightly says nothing to Plex."""
    if os.name != 'nt':
        return False
    import winreg
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r'Software\Plex, Inc.\Plex Media Server') as key:
            return bool(winreg.QueryValueEx(key, 'PlexOnlineToken')[0])
    except OSError:
        return False


if __name__ == '__main__':
    fixture.memory_guard()
    fixture.SCRATCH.mkdir(parents=True, exist_ok=True)
    screenshots = Path(sys.argv[2])
    screenshots.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='dvr-whole-', dir=fixture.SCRATCH, ignore_cleanup_errors=True) as folder:
        work = Path(folder)
        print(json.dumps(run(Path(sys.argv[1]), work, dict(ThreadPoolExecutor(2).map(lambda name: make(work, name), CLIPS)), screenshots)))
