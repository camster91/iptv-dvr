"""Provenance, reversible history and the actual recording review/editor on a disposable DVR."""
from contextlib import closing
import importlib.util
import os
from pathlib import Path
import sqlite3
import sys
import time
import urllib.request
from playwright.sync_api import sync_playwright,expect

spec=importlib.util.spec_from_file_location('fixture',Path(__file__).with_name('core-find-http.py'))
fixture=importlib.util.module_from_spec(spec); spec.loader.exec_module(fixture)
fixture.ARTIFACT=Path(sys.argv[1]).resolve()
case=fixture.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
try:
    case.setUp()
    host,provider=case.host,case.fixture
    provider.feeds=[('garden','standard','Garden Television'),('garden','hd','Garden Television HD')]
    provider.airings=[('one','garden','Review fixture',-2,30)]
    source=case.sources['one']
    assert host.import_source(source)[0]==200
    group=host.get('/find?search=Review%20fixture')['items'][0]['id']
    airing=host.get('/find/groups/'+group+'/airings')['items'][0]['id']
    path='/find/airings/'+airing+'/feeds'
    def winner(): return host.get(path)['items'][0]['id']
    primary=winner()
    alternate=next(x['id'] for x in host.get(path)['items'] if x['id']!=primary)
    now=int(time.time()*1000)
    with closing(sqlite3.connect(host.db)) as db:
        def seed(id,status='partial',media=True):
            with db:
                db.execute('INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,?,?,?,?,?,?,?)',
                           ('job-'+id,primary,'Review '+id,now-25000,now-10000,'complete',id,now-30000))
                db.execute('INSERT INTO recordings(id,job_id,title,status,has_media,finished_ms) VALUES(?,?,?,?,?,?)',
                           (id,'job-'+id,'Review '+id,status,int(media),now))
        def epoch(id,number,feed,reason='producer-start'):
            with db:
                db.execute('INSERT INTO recording_epochs(recording_id,epoch,directory_name,started_ms,reason,capture_channel_id) VALUES(?,?,?,?,?,?)',
                           (id,number,f'epoch-{number}',now,reason,feed))
                db.execute('INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length) VALUES(?,?,?,?,?,1,?,188)',
                           (id+str(number),id,number,0,f'.working/{id}/s-{number}.ts',now))
        def decide(id,reason):
            code,res=host.request('POST',f'/recordings/{id}/content-review/{reason}')
            assert code==200 and res['reason']==reason,(code,res)
        def channel(id): return host.get(f'/recordings/{id}/content-review/feed')['channel']
        seed('idle','scheduled',False)
        assert host.request('POST','/recordings/idle/content-review/wrong-programme')[0]==409
        seed('empty','growing')
        assert host.request('POST','/recordings/empty/content-review/wrong-programme')[0]==409
        for id in ('single','mixed','unknown','legacy','observed','changed'): seed(id)
        epoch('single',0,alternate)
        epoch('mixed',0,primary);epoch('mixed',1,alternate,'feed-fallback')
        epoch('unknown',0,None,'feed-fallback')
        epoch('legacy',0,None,'provider-redirect')
        epoch('observed',0,None,'feed-fallback')
        epoch('changed',0,alternate)
        with db:
            db.execute('INSERT INTO feed_capture_samples VALUES(?,?,?,?,?,NULL)',('single',0,alternate,now,75))
            db.execute('INSERT INTO feed_capture_samples VALUES(?,?,?,?,?,NULL)',('observed',0,alternate,now-35*86400000,4))
        assert winner()==alternate
        for id in ('single','mixed','unknown','legacy','observed','changed'): decide(id,'wrong-programme')
        initial=channel('changed')
        epoch('changed',1,primary,'feed-fallback')
        code,conflict=host.request('PATCH','/channels/'+alternate,{'enabled':True,'clearGuideKey':True,
            'expectedVersion':initial['version'],'recordingReviewId':'changed'})
        assert code==409 and conflict['code']=='recording-source-changed',(code,conflict)
        assert channel('single')['id']==alternate and channel('legacy')['id']==primary and channel('observed')['id']==alternate
        assert channel('mixed') is None and channel('unknown') is None
        assert winner()==primary, 'wrong programme still contributed positive media evidence'
        assert all(row[0]==1 for row in db.execute('SELECT enabled FROM channels WHERE id IN (?,?)',(primary,alternate)))
        decide('single','reviewed-ok')
        assert winner()==alternate
        assert host.request('GET','/recordings/single/content-review/feed')[0]==404
        decide('single','wrong-programme')
        with db: db.execute("UPDATE feed_capture_samples SET source_error='source-closed' WHERE recording_id='single'")
        # With positive evidence suppressed, the observed transport error must still rank below an unknown feed.
        with db: db.execute("INSERT INTO feed_capture_samples VALUES('other-run',0,?,?,0,'source-empty')",(primary,now-10*86400000))
        assert winner()==primary,'wrong-programme report erased a genuine transport error'
        chromium=os.environ.get('PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH','')
        jar=next(h.cookiejar for h in host.opener.handlers if isinstance(h,urllib.request.HTTPCookieProcessor))
        with sync_playwright() as driver:
            browser=driver.chromium.launch(executable_path=chromium); context=browser.new_context()
            context.route('**/*',lambda r:r.continue_() if r.request.url.startswith(host.origin+'/') else r.abort())
            context.add_cookies([{'name':c.name,'value':c.value,'url':host.origin} for c in jar])
            page=context.new_page()
            page.goto(host.origin+'/settings?recordingFeed=mixed')
            expect(page.get_by_text('The saved footage cannot be traced to one available feed.')).to_be_visible()
            expect(page.get_by_role('button',name='Save channel')).to_have_count(0)
            page.goto(host.origin+'/recordings')
            row=page.locator('article').filter(has=page.get_by_text('Review single',exact=True)).first
            row.get_by_text('Recording review',exact=True).click()
            row.get_by_role('button',name='Review recording source').click()
            expect(page.get_by_role('heading',name=channel('single')['name'],exact=True)).to_be_visible()
            page.get_by_label('Guide assignment').select_option('cleared')
            page.get_by_role('button',name='Save channel').click()
            expect(page.get_by_text('Channel updated.',exact=True)).to_be_visible()
            assert db.execute('SELECT guide_override_state,enabled FROM channels WHERE id=?',(alternate,)).fetchone()==('cleared',1)
            browser.close()
    print('Passed idle/growing guards, terminal reversal, proven single/unknown/mixed/legacy provenance, neutral wrong-content success with negative transport evidence, and exact channel editor clear.')
finally: case.doCleanups()
