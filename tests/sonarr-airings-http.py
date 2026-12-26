"""Local authenticated discovery against a disposable Sonarr and a real DVR host."""
import importlib.util
import json
import secrets
import sys
import tempfile
import threading
import urllib.error
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from datetime import datetime, timedelta, timezone

spec = importlib.util.spec_from_file_location('fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)


def run(candidate, root):
    state = {'redirect': False, 'received': 0}
    secret = secrets.token_hex(16)
    now = datetime.now(timezone.utc)
    stamp = '%Y%m%d%H%M%S +0000'
    xml = (f'<tv><channel id="one"><display-name>One</display-name></channel><programme channel="one" '
           f'start="{now:{stamp}}" stop="{now + timedelta(hours=1):{stamp}}"><title>Cedar News</title></programme></tv>')
    class Source(BaseHTTPRequestHandler):
        def log_message(self, *_): pass
        def do_GET(self):
            if self.path == '/library/api/v3/series':
                assert self.headers['X-Api-Key'] == secret
                state['received'] += 1
                if state['redirect']:
                    self.send_response(302)
                    self.send_header('Location', '/forbidden')
                    self.end_headers()
                    return
                body = json.dumps([{'title':'cedar news','monitored':True}, {'title':'Other show','monitored':False}])
            elif self.path == '/guide':
                body = xml
            elif self.path == '/playlist':
                body = f'#EXTM3U\n#EXTINF:-1 tvg-id="one",One\nhttp://127.0.0.1:{self.server.server_port}/stream\n'
            else:
                state['unexpected'] = self.path
                self.send_error(404)
                return
            self.send_response(200)
            self.send_header('Content-Length', str(len(body.encode())))
            self.end_headers()
            self.wfile.write(body.encode())

    with ThreadingHTTPServer(('127.0.0.1', 0), Source) as source:
        thread = threading.Thread(target=source.serve_forever, daemon=True)
        thread.start()
        config = root / 'sonarr.xml'
        config.write_text(f'<Config><Port>{source.server_port}</Port><UrlBase>/library</UrlBase><ApiKey>{secret}</ApiKey></Config>')
        host = fixture.Host(candidate, root, {**fixture.child_env(), 'Dvr__SonarrConfigPath': str(config)})
        api = '/integrations/sonarr/airings'
        try:
            host.start()
            host.token = host.request('GET', '/csrf')['csrfToken']
            try:
                host.request('GET', api)
                raise AssertionError('unauthenticated discovery accepted')
            except urllib.error.HTTPError as e:
                assert e.code in (401, 403) and state['received'] == 0
            account = {'username':'fixture-user','password':secrets.token_urlsafe(24)}
            host.request('POST','/setup',{**account,'bootstrapCapability':(host.state/'setup-capability.txt').read_text().strip()})
            host.request('POST','/session',account)
            origin = f'http://127.0.0.1:{source.server_port}'
            src = host.request('POST','/sources',{'name':'Fixture','playlistUrl':origin+'/playlist','epgUrl':origin+'/guide','enabled':True})
            host.request('POST',f"/sources/{src['id']}/imports")
            assert host.request('GET',api) == {'configured':True,'monitoredCount':1,'items':[{'title':'Cedar News','airings':1}]}
            state['redirect'] = True
            try:
                host.request('GET',api)
                raise AssertionError('redirect succeeded')
            except urllib.error.HTTPError as e: assert e.code == 503
            assert 'unexpected' not in state and state['received'] == 2
            print('Passed monitored title match, local URL base, session requirement and unavailable Sonarr.')
        finally:
            fixture.stop(host.p)
            for log in host.logs: log.close()
            source.shutdown()
            thread.join()


if __name__ == '__main__':
    candidate = fixture.beneath(Path(sys.argv[1]), fixture.REPO / 'artifacts')
    with tempfile.TemporaryDirectory(dir=fixture.SCRATCH) as root:
        run(candidate, Path(root))
