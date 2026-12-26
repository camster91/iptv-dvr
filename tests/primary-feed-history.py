"""Measure scheduled/live defaults on an isolated real host with controlled history and one slow upstream."""
from contextlib import closing
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
import importlib.util
import os
from pathlib import Path
import sqlite3
import sys
import threading
import time
from unittest.mock import patch
from urllib.parse import urlencode
import uuid
import urllib.request

spec=importlib.util.spec_from_file_location('fixture',Path(__file__).with_name('core-find-http.py'))
fixture=importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
fixture.ARTIFACT=Path(sys.argv[1]).resolve()
requested=[]
opened=threading.Event()
finish=threading.Event()
class Stream(BaseHTTPRequestHandler):
    def log_message(self,*args): pass
    def do_GET(self):
        requested.append(self.path.partition('?')[0]); opened.set()
        finish.wait(20)
        try: self.send_response(204); self.end_headers()
        except OSError: pass

server=ThreadingHTTPServer(('127.0.0.1',0),Stream)
server.daemon_threads=True
thread=threading.Thread(target=server.serve_forever,daemon=True); thread.start()
case=fixture.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
try:
    case.setUp()
    host,provider=case.host,case.fixture
    metadata=provider.playlist
    def playlist(source):
        return metadata(source).replace((provider.base+'/stream/').encode(),
            f'http://127.0.0.1:{server.server_port}/stream/'.encode())
    with patch.object(provider,'playlist',playlist):
        provider.feeds=[('garden',k,'Garden Television'+suffix) for k,suffix in [('base',''),('hd',' HD'),('uhd',' UHD')]]
        provider.feeds.append(('other','shift','Garden Television +1'))
        provider.airings=[('one','garden','History Test',-2,30),('one','other','Shifted Test',-2,30)]
        source=case.sources['one']
        assert host.import_source(source)[0]==200
        group=host.get('/find?search=History%20Test')['items'][0]['id']
        airing=host.get('/find/groups/'+group+'/airings')['items'][0]['id']
        base='/find/airings/'+airing+'/feeds'
        def choices(): return host.get(base)['items']
        def first():
            r=choices()[0]; assert r['isRecommended']; return r['id']
        with closing(sqlite3.connect(host.db)) as db:
            anchor,guide=db.execute("SELECT anchor_channel_id,id FROM source_guides WHERE source_id=? AND guide_key='garden'",(source,)).fetchone()
            names=dict(db.execute("SELECT id,name FROM channels WHERE source_id=? AND catalog_state='active'",(source,)))
            valid=[key for key,v in names.items() if v in ('Garden Television','Garden Television HD','Garden Television UHD')]
            assert first()==anchor and len(valid)==3,(first(),anchor,names)
            now=int(time.time()*1000)
            def sample(feed,seconds,error=None,age=0):
                with db: db.execute('INSERT INTO feed_capture_samples VALUES(?,?,?,?,?,?)',
                    (uuid.uuid4().hex,1,feed,now-age*86400000,seconds,error))
            other,next_best=sorted(x for x in valid if x!=anchor)
            wrong=next(key for key,v in names.items() if v=='Garden Television +1')
            version=db.execute('SELECT version FROM channels WHERE id=?',(wrong,)).fetchone()[0]
            assert host.request('PATCH','/channels/'+wrong,{'enabled':True,'guideKey':'garden','expectedVersion':version})[0]==200
            for _ in range(5): sample(wrong,120)
            assert first()==anchor and host.get(base+'/'+wrong)['items'][0]['guideOnly']
            sample(anchor,0,'source-empty')
            assert first()==other, 'neutral unknown feed must outrank measured failures'
            sample(next_best,120,age=35)
            assert first()==other, 'expired history influenced a recommendation'
            sample(next_best,120)
            assert first()==next_best, 'measured success did not outrank unknown'
            page=host.get(base+'?limit=1')
            observed=[page['items'][0]['id']]
            assert observed==[next_best]
            for _ in range(4): sample(other,120)
            assert first()==other
            while page['nextCursor']:
                page=host.get(base+'?'+urlencode({'limit':1,'cursor':page['nextCursor']}))
                observed.append(page['items'][0]['id'])
            assert len(observed)==4 and set(observed)==set(valid+[wrong]),observed
            explicit=host.get(base+'/'+anchor)['items']
            assert len(explicit)==1 and explicit[0]['id']==anchor and not explicit[0].get('isRecommended')
            selection={'airingId':airing,'feedId':anchor,'prePaddingSeconds':0,'postPaddingSeconds':0,'activateFeed':'false',
                       'acknowledgeUnverifiedCompatibility':'true','acknowledgeLateStart':'true'}
            reviewed=host.get('/recording-readiness?'+urlencode(selection))
            assert reviewed['feedId']==anchor
            if '--browser' in sys.argv[2:]:
                from playwright.sync_api import sync_playwright,expect
                chromium=os.environ.get('PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH',
                    '')
                jar=next(h.cookiejar for h in host.opener.handlers if isinstance(h,urllib.request.HTTPCookieProcessor))
                with sync_playwright() as driver:
                    browser=driver.chromium.launch(executable_path=chromium)
                    context=browser.new_context()
                    context.route('**/*',lambda route:route.continue_() if route.request.url.startswith(host.origin+'/') else route.abort())
                    context.add_cookies([{'name':c.name,'value':c.value,'url':host.origin} for c in jar])
                    tab=context.new_page()
                    url=host.origin+'/find?'+urlencode({'group':group,'airing':airing})
                    for entry,selected in ((url,other),(url+'&feed='+anchor,anchor)):
                        tab.goto(entry)
                        choice=tab.locator('.find-feed-options label').filter(has=tab.get_by_text(names[selected],exact=True))
                        expect(choice.get_by_role('radio')).to_be_checked()
                        tab.get_by_role('button',name='Review recording',exact=True).click()
                        expect(tab.get_by_role('heading',name='Review recording',exact=True)).to_be_visible()
                        assert ('feed='+selected) in tab.url and 'review=1' in tab.url
                    browser.close()
            status,viewer=host.request('POST','/guide/airings/'+airing+'/viewers')
            assert status==200 and opened.wait(5),(status,viewer)
            tokens={'Garden Television':'base','Garden Television HD':'hd','Garden Television UHD':'uhd'}
            assert requested==['/stream/'+tokens[names[other]]+'.ts'],requested
            preference=host.get('/channels/'+anchor+'/master')
            version=db.execute('SELECT version FROM channels WHERE id=?',(anchor,)).fetchone()[0]
            assert host.request('PUT','/channels/'+anchor+'/master/preference',{'guideId':guide,'expectedChannelVersion':version,
                'expectedPreferenceVersion':preference['preferenceVersion'],'preferred':True})[0]==200
            assert first()==anchor and choices()[0]['isPreferred']
            status,viewer2=host.request('POST','/guide/airings/'+airing+'/viewers')
            assert status==200 and len(requested)==1,(status,viewer2,requested)
            for v in (viewer,viewer2): assert host.request('DELETE','/live-viewers/'+v['id'])[0]==204
            finish.set()
            deadline=time.monotonic()+5
            while time.monotonic()<deadline:
                status,fresh=host.request('POST','/guide/airings/'+airing+'/viewers')
                if status==200: break
                assert status==409,fresh
                time.sleep(.05)
            assert status==200
            while len(requested)<2 and time.monotonic()<deadline: time.sleep(.05)
            assert requested==['/stream/'+tokens[names[other]]+'.ts','/stream/'+tokens[names[anchor]]+'.ts'],requested
            host.request('DELETE','/live-viewers/'+fresh['id'])
    print('Passed unknown, measured success, failure, expiry, mismatch, cursor stability, explicit review, pin and two live viewers on the one selected upstream.')
finally:
    finish.set(); case.doCleanups(); server.shutdown(); server.server_close(); thread.join(3)
