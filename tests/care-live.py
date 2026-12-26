"""The helper, backup and check-up endpoints and their screens on one throwaway DVR, in under a minute.
Usage: python tests/care-live.py <folder holding Dvr.Host.dll> [folder for pictures]"""
import importlib.util
import json
import os
import secrets
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
from contextlib import closing
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

spec = importlib.util.spec_from_file_location('care_fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = fixture
spec.loader.exec_module(fixture)
need = fixture.need
SECRET = 'hidden' + secrets.token_hex(8)
READS = ('/helpers', '/cleanup/originals', '/health/care', '/health/warnings', '/health/everything', '/ad-settings', '/own-backups', '/station-clocks', '/recording-checks', '/history', '/backup-guides', '/backup-provider')


def guide(shows):
    start = datetime.now(timezone.utc).replace(minute=0, second=0, microsecond=0)
    def at(t):
        return t.strftime('%Y%m%d%H%M%S +0000')
    return '<tv><channel id="cnn"><display-name>CNN HD</display-name></channel>' + ''.join(
        f'<programme channel="cnn" start="{at(start + timedelta(hours=n))}" stop="{at(start + timedelta(hours=n + 1))}"><title>{title}</title></programme>' for n, title in shows) + '</tv>'


class Provider(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        base = f'http://127.0.0.1:{self.server.server_port}'
        path = self.path.split('?')[0]
        body = {'/get.php': f'#EXTM3U\n#EXTINF:-1 tvg-id="cnn",US: CNN HD\n{base}/live/{SECRET}/1.ts\n', '/guide.xml': guide([(1, 'News'), (2, 'Game')]),
                '/second.xml': guide([(1, 'News'), (3, 'Late Show')]), '/player_api.php': json.dumps({'user_info': {'auth': 1, 'status': 'Active', 'max_connections': '4'}})}.get(path)
        self.send_response(200 if body else 404)
        self.end_headers()
        self.wfile.write((body or '').encode())


def run(package, root, shots):
    with ThreadingHTTPServer(('127.0.0.1', 0), Provider) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        url = f'http://127.0.0.1:{server.server_port}'
        host = fixture.Host(package, root, {**fixture.child_env(), 'Dvr__MaxConcurrentIngests': '4', 'Dvr__SonarrConfigPath': str(root / 'none.xml'),
                                            'ASPNETCORE_WEBROOT': str(fixture.REPO / 'src/Dvr.Host/wwwroot')})
        seen = []

        def ask(method, path, body=None):
            answer = host.request(method, path, body)
            seen.append((path, json.dumps(answer)))
            return answer

        def refused(method, path, body, status, code=None):
            try:
                host.request(method, path, body)
            except urllib.error.HTTPError as error:
                text = error.read(500).decode(errors='replace')
                need(error.code == status and (code is None or code in text), f'{method} {path}: {error.code} {text}')
                need(SECRET not in text, f'{path} gives away a link')
                return
            raise AssertionError(f'{method} {path} was accepted')
        try:
            host.start()
            password = secrets.token_urlsafe(30)
            for path in READS:
                refused('GET', path, None, 401)
            host.token = host.request('GET', '/csrf')['csrfToken']
            host.request('POST', '/setup', {'username': 'care', 'password': password, 'bootstrapCapability': (host.state / 'setup-capability.txt').read_text().strip()})
            host.request('POST', '/session', {'username': 'care', 'password': password})
            for path in READS:
                ask('GET', path)
            main = f'{url}/get.php?username=me&password={SECRET}'
            source = host.request('POST', '/sources', {'name': 'Main', 'playlistUrl': main, 'epgUrl': f'{url}/guide.xml', 'enabled': True})['id']

            for name in ('redo', 'clock', 'sonarr', 'shrink'):
                before = ask('GET', '/helpers')[name]
                need(ask('PUT', f'/helpers/{name}', {'enabled': not before})[name] is not before, f'{name} did not change')
                need(ask('PUT', f'/helpers/{name}', {'enabled': before})[name] is before, f'{name} did not change back')
            refused('PUT', '/helpers/everything', {'enabled': True}, 404)

            refused('PUT', '/backup-provider', {'name': 'Spare', 'playlistUrl': main, 'streams': 4}, 409, 'backup-provider-same-account')
            refused('PUT', '/backup-provider', {'name': 'Spare', 'playlistUrl': f'{url}/get.php?username=other&password={SECRET}2', 'streams': 9}, 422)
            ask('PUT', '/backup-provider', {'name': 'Spare', 'playlistUrl': f'{url}/get.php?username=other&password={SECRET}2', 'streams': 2})
            until = time.monotonic() + 15
            while ask('GET', '/backup-provider')['channels'] != 1:
                need(time.monotonic() < until, 'backup list never read')
                time.sleep(.5)
            ask('POST', '/backup-guides', {'sourceId': source, 'name': 'Second guide', 'url': f'{url}/second.xml'})
            refused('POST', '/backup-guides', {'sourceId': 'nothing', 'name': 'x', 'url': f'{url}/second.xml'}, 404)
            host.request('POST', f'/sources/{source}/imports')
            guides = ask('GET', '/backup-guides')
            need(guides['items'][0]['filled'] == 1 and host.rows("SELECT COUNT(*) n FROM guide_airings WHERE current=1 AND title='Late Show'")[0]['n'] == 1, f'gap not filled: {guides}')
            refused('POST', '/cleanup/originals/none/delete', {}, 409)

            # Finished recordings that need a look, as the checks would leave them.
            fixture.stop(host.p)
            now = int(time.time() * 1000)
            with closing(sqlite3.connect(host.db)) as con, con:
                channel = con.execute('SELECT id FROM channels').fetchone()[0]
                for key, title, code, detail in (('a' * 32, 'Half a Game', 'much-shorter-than-listed', '61'), ('b' * 32, 'The Quiz', 'other-show-listed', 'Late Show'), ('c' * 32, 'Fine Show', None, None)):
                    con.execute("INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,?,?,?,?,?,'partial',?,?)", ('j' + key[1:], channel, 'p' + key, title, now - 7200000, now - 3600000, key, now))
                    con.execute("INSERT INTO recordings(id,job_id,title,status,has_media,started_ms,finished_ms) VALUES(?,?,?,'partial',1,?,?)", (key, 'j' + key[1:], title, now - 7200000, now - 3600000))
                    con.execute('INSERT INTO recording_checks(recording_id,code,detail,checked_ms) VALUES(?,?,?,?)', (key, code, detail, now))
            host.start()
            need(sorted(f['title'] for f in ask('GET', '/recording-checks')['flags']) == ['Half a Game', 'The Quiz'], 'wrong recordings to check')
            for path in READS:
                ask('GET', path)
            pages = 'skipped'
            if os.environ.get('PLAYWRIGHT_MODULE'):
                browser = subprocess.run(['node', str(Path(__file__).with_name('care-browser.mjs'))], input=json.dumps({'origin': host.origin, 'username': 'care', 'password': password, 'shots': str(shots), 'secret': SECRET, 'upstream': url, 'main': main}),
                                         capture_output=True, text=True, encoding='utf-8', timeout=90)
                need(browser.returncode == 0, f'{browser.stdout[-3000:]}{browser.stderr[-2000:]}')
                pages = 'ok'
                need(ask('GET', '/recording-checks')['flags'] == [], 'settled in the browser but still listed')
                need(host.rows('SELECT recording_id,reason FROM recording_content_reviews') == [{'recording_id': 'b' * 32, 'reason': 'wrong-programme'}], 'the wrong recording was marked')
            ask('DELETE', '/backup-guides/' + guides['items'][0]['id'])
            need(ask('DELETE', '/backup-provider')['configured'] is False, 'backup provider not removed')
            for path, answer in seen:
                need(SECRET not in answer and url not in answer, f'{path} gives away a link')
            for log in root.glob('host-*.log'):
                text = log.read_text(errors='replace')
                need(SECRET not in text and url not in text, 'the log gives away a link')
            return {'passed': True, 'pages': pages}
        finally:
            fixture.stop(host.p)
            for log in host.logs:
                log.close()
            server.shutdown()


if __name__ == '__main__':
    fixture.memory_guard()
    shots = Path(sys.argv[2]).resolve() if len(sys.argv) > 2 else None
    with tempfile.TemporaryDirectory(prefix='dvr-care-', dir=fixture.SCRATCH, ignore_cleanup_errors=True) as folder:
        print(json.dumps(run(Path(sys.argv[1]).resolve(), Path(folder), shots or Path(folder))))
