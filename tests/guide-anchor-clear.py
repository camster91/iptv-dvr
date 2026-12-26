"""An explicit anchor correction keeps only the same station available for guided Watch and recording."""
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
from pathlib import Path
import sqlite3
import sys
import threading
from unittest.mock import patch

spec = importlib.util.spec_from_file_location('fixture', Path(__file__).with_name('core-find-http.py'))
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
fixture.ARTIFACT = Path(sys.argv[1]).resolve()
requests = []
opened, release = threading.Event(), threading.Event()

class Stream(BaseHTTPRequestHandler):
    def log_message(self, *args): pass
    def do_GET(self):
        requests.append(self.path.partition('?')[0])
        opened.set()
        release.wait(12)
        try: self.send_response(204); self.end_headers()
        except OSError: pass

server = ThreadingHTTPServer(('127.0.0.1', 0), Stream)
server.daemon_threads = True
thread = threading.Thread(target=server.serve_forever, daemon=True)
thread.start()
case = fixture.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
try:
    case.setUp()
    host, provider, source = case.host, case.fixture, case.sources['one']
    key = 'AlJazeeraEnglish.qa'
    provider.feeds = [(key,'hd','UK: AL JAZEERA HD')]
    provider.airings = [('one',key,'News bulletin',-2,15)]
    metadata = provider.playlist
    def playlist(which):
        return metadata(which).replace((provider.base+'/stream/').encode(),f'http://127.0.0.1:{server.server_port}/stream/'.encode())
    def refresh():
        code, body = host.import_source(source)
        assert code == 200,(code,body)
    with patch.object(provider,'playlist',playlist), closing(sqlite3.connect(host.db)) as db:
        refresh()
        def group():
            return db.execute('SELECT id,anchor_channel_id FROM source_guides WHERE source_id=? AND guide_key=?',
                              (source,key)).fetchone()
        guide, old = group()
        airing = db.execute("SELECT id FROM guide_airings WHERE guide_id=? AND current=1",(guide,)).fetchone()[0]
        provider.feeds += [(key,'correct','UK: AL JAZEERA FHD'),(key,'another','UK Museum TV HD'),
                           (key,'shift','UK: AL JAZEERA +1'),('elsewhere','other','UK: AL JAZEERA HD')]
        refresh()
        rows = host.get('/channels')['items']
        good = next(r['id'] for r in rows if r['name']=='UK: AL JAZEERA FHD')
        def clear(feed):
            return host.request('PATCH','/channels/'+feed,{'enabled':True,'clearGuideKey':True})
        assert clear(old)[0]==200
        def verify():
            if group()!=(guide,good):
                choices=host.get('/find/airings/'+airing+'/feeds')['items']
                code, reason=host.request('POST','/guide/airings/'+airing+'/viewers')
                raise AssertionError(('stale anchor', 'recommended',[r['id'] for r in choices if r.get('isRecommended')], 'watch',code,reason))
            state = db.execute('SELECT guide_key,guide_override_state FROM channels WHERE id=?',(old,)).fetchone()
            assert state==(None,'cleared'),state
            items=host.get('/find/airings/'+airing+'/feeds')['items']
            assert [(r['id'],r.get('isRecommended',False)) for r in items]==[(good,True)],items
        verify()
        # A previous release could have persisted the cleared HD reference with a completed generation scan.
        host.stop()
        with db:
            db.execute('UPDATE source_guides SET anchor_channel_id=? WHERE id=?',(old,guide))
        host.start()
        verify()
        refresh()
        verify()
        code,viewer=host.request('POST','/guide/airings/'+airing+'/viewers')
        assert code==200 and opened.wait(5) and requests==['/stream/correct.ts'],(code,viewer,requests)
        assert host.request('DELETE','/live-viewers/'+viewer['id'])[0]==204
        release.set()
        assert clear(good)[0]==200
        assert host.request('POST','/guide/airings/'+airing+'/viewers')[0] in (404,409)
        refresh()
        code, body=host.request('POST','/guide/airings/'+airing+'/viewers')
        assert code in (404,409),(code,body)
        assert group()==(guide,good)
        assert db.execute('SELECT COUNT(*) FROM programmes p JOIN channels c ON c.id=p.channel_id WHERE p.airing_id=? AND p.projection_state=?',
                          (airing,'current')).fetchone()[0]==0
        assert requests==['/stream/correct.ts'],requests
    print('Same guide and airing IDs survived clear and reimport. Only the FHD sibling was recommended and opened. Clearing it refused guided Watch.')
finally:
    release.set()
    case.doCleanups(); server.shutdown(); server.server_close(); thread.join(3)
