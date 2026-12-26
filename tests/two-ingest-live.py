"""Two overlapping recordings on different stations with Dvr:MaxConcurrentIngests=2, and the refusal when only one is allowed."""
import importlib.util
import json
import secrets
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess

spec = importlib.util.spec_from_file_location('two_ingest_fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = fixture
spec.loader.exec_module(fixture)
need = fixture.need
STATIONS = (('one', 'Station One'), ('two', 'Station Two'), ('three', 'Station Three'))


def run(artifact, root, transport, mode):
    root.mkdir()
    env = fixture.child_env()
    if mode == 'two-at-once':
        env['Dvr__MaxConcurrentIngests'] = '2'
    host = fixture.Host(artifact, root, env)
    start = datetime.now(timezone.utc).replace(microsecond=0) + timedelta(seconds=15)
    end = start + timedelta(seconds=30)
    lock = threading.Lock()
    state = {'active': 0, 'peak': 0, 'opens': {}}

    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def reply(self, status, body):
            self.send_response(status)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            if self.path == '/playlist':
                return self.reply(200, ('#EXTM3U\n' + ''.join(
                    f'#EXTINF:-1 tvg-id="{key}",{label}\n{upstream}/{key}\n' for key, label in STATIONS)).encode())
            if self.path == '/guide':
                fmt = '%Y%m%d%H%M%S +0000'
                return self.reply(200, ('<tv>' + ''.join(
                    f'<programme channel="{key}" start="{start.strftime(fmt)}" stop="{end.strftime(fmt)}"><title>Show {key}</title></programme>'
                    for key, _ in STATIONS) + '</tv>').encode())
            name = self.path.removeprefix('/')
            if name not in dict(STATIONS):
                return self.reply(404, b'')
            with lock:
                state['opens'][name] = state['opens'].get(name, 0) + 1
                state['active'] += 1
                state['peak'] = max(state['peak'], state['active'])
            try:
                self.send_response(200)
                self.send_header('Content-Type', 'video/mp2t')
                self.end_headers()
                for _ in range(20):
                    self.wfile.write(transport)
                    self.wfile.flush()
                    time.sleep(2)
            except OSError:
                pass
            finally:
                with lock:
                    state['active'] -= 1

    with ThreadingHTTPServer(('127.0.0.1', 0), Provider) as provider:
        upstream = f'http://127.0.0.1:{provider.server_port}'
        threading.Thread(target=provider.serve_forever, daemon=True).start()
        try:
            host.start()
            password = secrets.token_urlsafe(30)
            host.token = host.request('GET', '/csrf')['csrfToken']
            capability = (host.state / 'setup-capability.txt').read_text().strip()
            host.request('POST', '/setup', {'username': 'two-test', 'password': password, 'bootstrapCapability': capability})
            host.request('POST', '/session', {'username': 'two-test', 'password': password})
            actor = host.request('GET', '/session')['userId']
            source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': upstream + '/playlist', 'epgUrl': upstream + '/guide', 'enabled': True})
            host.request('POST', f"/sources/{source['id']}/imports")
            channels = {row['name']: row['id'] for row in host.request('GET', '/channels')['items']}
            host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1024**3, 'quotaBytes': 3 * 1024**3,
                         'approveStorageRoot': True, 'approveStoragePolicy': True, 'expectedStorageRoot': str(host.media)})
            health = host.request('GET', '/health')
            need(health.get('ingestLimit') == (2 if mode == 'two-at-once' else 1), f"ingest limit not reported {health.get('ingestLimit')}")

            def book(key, label):
                airing = host.rows("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.guide_key=?", (key,))[0]['id']
                selection = {'airingId': airing, 'feedId': channels[label], 'prePaddingSeconds': 0, 'postPaddingSeconds': 0,
                             'activateFeed': False, 'acknowledgeUnverifiedCompatibility': True, 'acknowledgeLateStart': True}
                readiness = host.request('GET', '/recording-readiness?' + urllib.parse.urlencode(selection))
                intent = {**selection, 'clientIntentKey': str(uuid.uuid4()), 'expectedCatalogueVersion': readiness['catalogueVersion'],
                          'expectedSettingsVersion': readiness['settingsVersion']}
                request = urllib.request.Request(host.origin + '/api/v1/recording-intents', json.dumps(intent).encode(), headers={
                    'Content-Type': 'application/json', 'Origin': host.origin, 'X-DVR-CSRF': host.token, 'X-DVR-Expected-User': actor})
                try:
                    with host.opener.open(request, timeout=10) as response:
                        body = json.load(response)
                except urllib.error.HTTPError as error:
                    body = json.loads(error.read() or b'{}')
                return readiness, body

            results = [book(key, label) for key, label in STATIONS]
            outcomes = [body.get('outcome') or body.get('code') or body.get('state') for _, body in results]
            accepted = [body for _, body in results if body.get('recordingId')]
            if mode == 'one-at-once':
                need(len(accepted) == 1 and 'one-ingest-conflict' in json.dumps(results[1]), f'second overlap not refused {outcomes}')
                return {'mode': mode, 'accepted': 1, 'secondRefused': True}
            need(len(accepted) == 2 and 'one-ingest-conflict' in json.dumps(results[2]), f'expected two accepted and third refused {results}')
            ids = [body['recordingId'] for body in accepted]
            deadline = time.monotonic() + 120
            while time.monotonic() < deadline:
                rows = [host.rows('SELECT status,has_media,published_path FROM recordings WHERE id=?', (rid,))[0] for rid in ids]
                if all(row['status'] in ('complete', 'partial', 'failed') for row in rows):
                    break
                time.sleep(.5)
            need(all(row['has_media'] and row['published_path'] for row in rows), f'not both recordings saved {rows}')
            need(state['peak'] == 2 and 'three' not in state['opens'], f"upstream peak {state['peak']} opens {state['opens']}")
            for row in rows:
                media = fixture.beneath(host.media / row['published_path'], host.media)
                subprocess.run([str(fixture.FF), '-v', 'error', '-xerror', '-i', str(media), '-map', '0:v:0', '-frames:v', '5', '-f', 'null', '-'],
                               check=True, capture_output=True, timeout=30)
            return {'mode': mode, 'bothSaved': True, 'thirdRefused': True, 'peakUpstream': state['peak'],
                    'statuses': [row['status'] for row in rows]}
        except Exception:
            for log in sorted(root.glob('host-*.log')):
                print(log.read_text(errors='replace')[-6000:], file=sys.stderr)
            raise
        finally:
            fixture.stop(host.p)
            for stream in host.logs:
                stream.close()
            provider.shutdown()


if __name__ == '__main__':
    fixture.memory_guard()
    package = fixture.beneath(Path(sys.argv[1]), fixture.REPO / 'artifacts')
    with tempfile.TemporaryDirectory(prefix='dvr-two-', dir=fixture.SCRATCH) as directory:
        root = Path(directory)
        media = root / 'fixture.ts'
        subprocess.run([str(fixture.FF), '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=25', '-t', '2',
                        '-c:v', 'libx264', '-preset', 'ultrafast', '-g', '25', '-f', 'mpegts', str(media)], check=True, timeout=20, capture_output=True)
        payload = media.read_bytes()
        for mode in sys.argv[2:] or ('one-at-once', 'two-at-once'):
            print(json.dumps(run(package, root / mode, payload, mode)), flush=True)
