"""Guide refresh on an isolated real Windows host. Provider URLs are loopback fixture data."""
import importlib.util
import threading
import time
import sys
import urllib.request
from concurrent.futures import ThreadPoolExecutor
import json
from contextlib import closing
from pathlib import Path
import sqlite3
from unittest.mock import patch

spec=importlib.util.spec_from_file_location('find_fixture',Path(__file__).with_name('core-find-http.py'))
fixture=importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
fixture.ARTIFACT=Path(sys.argv[1]).resolve()
case=fixture.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
release=threading.Event()
try:
    case.setUp()
    host,provider=case.host,case.fixture
    provider.feeds=[('guide','old','Old'),('guide','keep','Keep')]
    provider.airings=[('one','guide','Test',-1,30)]
    assert host.import_source(case.sources['one'])[0]==200
    with closing(sqlite3.connect(host.db)) as db, db:
        db.execute('UPDATE sources SET enabled=0 WHERE id=?',(case.sources['two'],))
    get=lambda: host.get('/guide/refresh')
    def wait():
        deadline=time.monotonic()+12
        while time.monotonic()<deadline:
            status=get()
            if status['state']!='running': return status
            time.sleep(.03)
        raise AssertionError('refresh timed out')
    initial=get()
    assert initial['state']=='idle' and initial['activeChannels']==2 and initial['lastImportMs']>0,initial
    assert host.send(urllib.request.build_opener(),'GET','/guide/refresh')[0]==401
    assert host.send(host.opener,'POST','/guide/refresh',b'')[0]==403
    original=provider.playlist
    fetched=threading.Event()
    def delayed(source):
        fetched.set()
        assert release.wait(8)
        return original(source)
    baseline=provider.counts()
    with patch.object(provider,'playlist',delayed):
        provider.feeds=[('guide','new','New'),('guide','keep','Keep')]
        code,start=host.request('POST','/guide/refresh')
        assert code==202 and start['state']=='running' and fetched.wait(4),(code,start)
        code,duplicate=host.request('POST','/guide/refresh')
        assert code==202 and duplicate['startedMs']==start['startedMs'] and get()['state']=='running'
        with ThreadPoolExecutor(max_workers=1) as pool:
            overlapping_settings=pool.submit(host.import_source,case.sources['one'])
            time.sleep(.15)
            assert not overlapping_settings.done()
            release.set()
            finished=wait()
            reply,counts=overlapping_settings.result(10)
            assert reply==200 and counts['candidateChannels']==2 and counts['parsedProgrammes']==1,counts
    assert finished['state']=='complete' and finished['completedCount']==1 and finished['failedCount']==0,finished
    assert finished['activeChannels']==finished['previousChannels']==2 and finished['addedChannels']==finished['removedChannels']==1,finished
    assert finished['finishedMs']>=finished['startedMs'] and finished['lastImportMs']>=initial['lastImportMs']
    assert provider.counts()['/one.m3u']==baseline['/one.m3u']+1 and provider.counts()['/one.xml']==baseline['/one.xml']+1
    assert provider.counts()['/two.m3u']==baseline['/two.m3u']
    host.stop();host.start()
    assert get()==finished
    with closing(sqlite3.connect(host.db)) as db, db:
        db.execute('UPDATE sources SET enabled=1 WHERE id=?',(case.sources['two'],))
    xml=provider.xml
    with patch.object(provider,'xml',lambda which: b'bad data' if which=='two' else xml(which)):
        assert host.request('POST','/guide/refresh')[0]==202
        partial=wait()
        assert partial['state']=='partial' and partial['failedCount']==partial['completedCount']==1 and partial['errorCode'],partial
    with closing(sqlite3.connect(host.db)) as db, db:
        db.execute('UPDATE sources SET enabled=0')
    code,body=host.request('POST','/guide/refresh');assert code==409 and body['code']=='no-refreshable-sources'
    with closing(sqlite3.connect(host.db)) as db, db:
        db.execute('UPDATE sources SET enabled=1 WHERE id=?',(case.sources['one'],))
    fetched.clear(); release.clear()
    before=provider.counts()
    with patch.object(provider,'playlist',delayed):
        assert host.request('POST','/guide/refresh')[0]==202 and fetched.wait(3)
        with closing(sqlite3.connect(host.db)) as db, db:
            db.execute('UPDATE sessions SET revoked_ms=1')
        release.set()
        deadline=time.monotonic()+6
        while time.monotonic()<deadline:
            with closing(sqlite3.connect(host.db)) as db:
                state=json.loads(db.execute('SELECT payload FROM manual_guide_refresh').fetchone()[0])
            if state['State']=='failed': break
            time.sleep(.05)
        assert state['ErrorCode']=='session-expired' and state['FailedCount']==1,state
        assert provider.counts()['/one.xml']==before['/one.xml']
    print('Guide refresh passed auth, CSRF, immediate acceptance, duplicate join, exact replacement counts, saved timestamps, disabled sources, reload/restart, partial failure and empty scope.')
finally:
    release.set()
    case.doCleanups()
