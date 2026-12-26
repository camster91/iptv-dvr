"""Zero-padding bookings: a provider redirect hop just after the airing starts is setup, not a gap.

Runs a private Host (never the live install) against a loopback provider:
  * 'hop'  feed: first request 302-redirects, the redirect target streams immediately.
             Expected: status 'complete', no gaps, coverage verified.
  * 'late' feed: first media byte is withheld for 7 s (beyond the 5 s startup grace).
             Expected: status 'partial' with job reason/coverage marking a late start.
Usage: python tests/zero-padding-start-live.py <published Host folder> [--hop-only]
"""
import importlib.util
import json
import secrets
import sys
import tempfile
import threading
import time
import uuid
import urllib.parse
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

repo = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location('core_fixture', repo / 'tests/core-flow-live.py')
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)


def run(artifact, root, hop_only):
    fixture.memory_guard()
    sample = root / 'testsrc.ts'
    fixture.subprocess.run([str(fixture.FF), '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=25',
                            '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000', '-t', '240',
                            '-c:v', 'libx264', '-preset', 'ultrafast', '-g', '25', '-c:a', 'aac',
                            '-muxrate', '1600k', '-f', 'mpegts', str(sample)], check=True, timeout=120)
    now = datetime.now(timezone.utc).replace(microsecond=0)
    hop_start = now + timedelta(seconds=100)
    hop_end = hop_start + timedelta(seconds=40)
    late_start = hop_end + timedelta(minutes=4)  # clear of the 3-minute finalization handoff window
    late_end = late_start + timedelta(seconds=40)
    rows = [('hop', 'Hop fixture', hop_start, hop_end)] + ([] if hop_only else [('late', 'Late fixture', late_start, late_end)])
    keys = [r[0] for r in rows]
    guide = ('<tv>' + ''.join(f'<channel id="{k}"><display-name>{k}</display-name></channel>' for k in keys) + ''.join(
        f'<programme channel="{k}" start="{s:%Y%m%d%H%M%S} +0000" stop="{e:%Y%m%d%H%M%S} +0000"><title>{t}</title></programme>'
        for k, t, s, e in rows) + '</tv>').encode()
    opens, shutdown = [], threading.Event()

    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_GET(self):
            if self.path in ('/guide', '/playlist'):
                playlist = '#EXTM3U\n' + ''.join(f'#EXTINF:-1 tvg-id="{k}",{k}\n{origin}/{k}\n' for k in keys)
                body = guide if self.path == '/guide' else playlist.encode()
                self.send_response(200); self.send_header('Content-Length', str(len(body))); self.end_headers()
                self.wfile.write(body)
            elif self.path == '/hop' and '/hop' not in opens:
                # The live provider refuses the first request just after the airing starts
                # (there a 302 hop); a retryable refusal exercises the same capture-loop gap path.
                opens.append(self.path)
                self.send_response(503); self.send_header('Content-Length', '0'); self.end_headers()
            elif self.path in ('/hop', '/late'):
                opens.append(self.path)
                self.send_response(200); self.send_header('Content-Type', 'video/mp2t'); self.end_headers()
                try:
                    if self.path == '/late' and shutdown.wait(7):
                        return
                    with sample.open('rb') as media:
                        while chunk := media.read(188 * 100):
                            self.wfile.write(chunk)
                            if shutdown.wait(len(chunk) / 200000):
                                break
                except OSError:
                    pass
            else:
                self.send_error(404)

    host = fixture.Host(artifact, root, {**fixture.child_env(), 'Dvr__PreRollFeedCheck': 'false'})  # the check would use up the one refusal
    with ThreadingHTTPServer(('127.0.0.1', 0), Provider) as provider:
        origin = f'http://127.0.0.1:{provider.server_port}'
        threading.Thread(target=provider.serve_forever, daemon=True).start()
        try:
            host.start()
            host.token = host.request('GET', '/csrf')['csrfToken']
            account = {'username': 'fixture-user', 'password': secrets.token_urlsafe(30)}
            host.request('POST', '/setup', {**account, 'bootstrapCapability': (host.state / 'setup-capability.txt').read_text().strip()})
            host.request('POST', '/session', account)
            source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': origin + '/playlist',
                                                       'epgUrl': origin + '/guide', 'enabled': True})
            host.request('POST', f"/sources/{source['id']}/imports")
            host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1024**3, 'quotaBytes': 3 * 1024**3,
                                                'approveStorageRoot': True, 'approveStoragePolicy': True,
                                                'expectedStorageRoot': str(host.media)})
            airings = {r['title']: r['id'] for r in host.rows('SELECT title,id FROM guide_airings WHERE current=1')}
            feeds = {c['name']: c['id'] for c in host.request('GET', '/channels')['items']}
            booked = {}
            for key, title, _, _ in rows:
                q = urllib.parse.urlencode({'airingId': airings[title], 'feedId': feeds[key], 'prePaddingSeconds': 0,
                                            'postPaddingSeconds': 0, 'activateFeed': 'true',
                                            'acknowledgeUnverifiedCompatibility': 'true'})
                review = host.request('GET', '/recording-readiness?' + q)
                receipt = host.request('POST', '/recording-intents', {
                    'clientIntentKey': str(uuid.uuid4()), 'airingId': airings[title], 'feedId': feeds[key],
                    'expectedCatalogueVersion': review['catalogueVersion'], 'expectedSettingsVersion': review['settingsVersion'],
                    'activateFeed': True, 'acknowledgeUnverifiedCompatibility': True, 'acknowledgeLateStart': False,
                    'prePaddingSeconds': 0, 'postPaddingSeconds': 0})
                booked[key] = receipt['recordingId']
            jobs = host.rows('SELECT j.start_ms,a.start_ms AS airing FROM jobs j JOIN programmes p ON p.id=j.programme_id JOIN guide_airings a ON a.id=p.airing_id')
            assert jobs and all(j['start_ms'] == j['airing'] for j in jobs), ('booking is not zero-padding', jobs)
            final_by = (rows[-1][3] - datetime.now(timezone.utc)).total_seconds() + 150
            deadline = time.monotonic() + final_by
            results = {}
            while time.monotonic() < deadline and len(results) < len(booked):
                for key, rid in booked.items():
                    r = host.rows('SELECT r.status,r.gap_count,r.coverage_uncertain,r.published_path,j.reason FROM recordings r JOIN jobs j ON j.recording_id=r.id WHERE r.id=?', (rid,))[0]
                    if r['status'] in ('complete', 'partial', 'failed') and r['published_path']:
                        results[key] = r
                time.sleep(3)
            print(json.dumps({'opens': opens, 'results': results}, indent=1))
            hop = results.get('hop')
            assert hop, 'hop recording did not finish'
            assert opens[:2] == ['/hop', '/hop'], opens
            gaps = host.rows('SELECT cause,start_ms,end_ms FROM gaps WHERE recording_id=?', (booked['hop'],))
            assert hop['status'] == 'complete' and hop['gap_count'] == 0 and hop['coverage_uncertain'] == 0 and '(Partial)' not in hop['published_path'], (hop, gaps)
            if not hop_only:
                late = results.get('late')
                assert late and late['status'] == 'partial' and late['coverage_uncertain'] == 1 and '(Partial)' in late['published_path'], late
            print('PASS zero-padding redirect hop is complete' + ('' if hop_only else '; 7 s late start stays partial'))
        finally:
            shutdown.set()
            fixture.stop(host.p)
            for log in host.logs:
                log.close()
            provider.shutdown()


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='dvr-zero-pad-', dir=fixture.SCRATCH) as directory:
        run(Path(sys.argv[1]).resolve(), Path(directory).resolve(), '--hop-only' in sys.argv[2:])
