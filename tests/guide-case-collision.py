"""Reproduce the provider's BabyTV.uk/babytv.uk collision across import, admission and scheduled start."""
import importlib.util
from contextlib import closing
from pathlib import Path
import sqlite3
import sys
import time
from urllib.parse import urlencode
import uuid

spec=importlib.util.spec_from_file_location('find_fixture',Path(__file__).with_name('core-find-http.py'))
fixture=importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
fixture.ARTIFACT=Path(sys.argv[1]).resolve()
case=fixture.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
try:
    case.setUp()
    host=case.host
    provider=case.fixture
    provider.feeds=[('BabyTV.uk','euro','UK EUROSPORT'),('ordinary','ordinary','Another station')]
    provider.airings=[('one','BabyTV.uk','Baby guide disputed',-2,2.5),('one','BabyTV.uk','Before correction',.5,1),
                      ('one','ordinary','Other programme',-2,6)]
    def reimport():
        status,body=host.import_source(case.sources['one'])
        assert status==200,(status,body)
    reimport()
    def read(sql,args=()):
        with closing(sqlite3.connect(host.db)) as db:return db.execute(sql,args).fetchall()
    def airing(title):
        return read('SELECT id FROM guide_airings WHERE title=? AND current=1',(title,))[0][0]
    def inventory():
        return {r['name']:r for r in host.get('/channels/page?listings=all')['items']}
    wrong=inventory()['UK EUROSPORT']['id']
    scheduled=airing('Before correction')
    assert host.request('PATCH','/settings',{'freeSpaceReserveBytes':1024**3,'quotaBytes':3*1024**3,'approveStorageRoot':True,
        'approveStoragePolicy':True,'expectedStorageRoot':str(host.root/'media')})[0]==204
    def selection(show,feed):
        return {'airingId':show,'feedId':feed,'prePaddingSeconds':0,'postPaddingSeconds':0,'activateFeed':False,
                'acknowledgeUnverifiedCompatibility':True,'acknowledgeLateStart':True}
    params=selection(scheduled,wrong)
    initial=host.get('/recording-readiness?'+urlencode(params));assert initial['confirmationAllowed'],initial
    status,job=host.request('POST','/recording-intents',{**params,'clientIntentKey':str(uuid.uuid4()),
        'expectedCatalogueVersion':initial['catalogueVersion'],'expectedSettingsVersion':initial['settingsVersion']})
    assert status==201,job
    provider.feeds += [('BabyTV.uk','sky','UK SKY CINEMA'),('BabyTV.uk','tnt','UK TNT'),
        ('babytv.uk','healthy','UK Baby TV HD'),('babytv.uk','hd','Baby TV (FHD) (S)'),('babytv.uk','shift','UK Baby TV +1'),
        ('CartoonNet.ca','cartoon','CA Cartoon Net HD'),('CartoonNet.ca','alt','CA Sports'),
        ('sports','sport1','Fixture Sports East'),('sports','sport2','Fixture Sports West')]
    provider.airings += [('one','babytv.uk','True Baby TV',-2,6),('one','CartoonNet.ca','Cartoon fixture',-2,6),
                         ('one','sports','Opaque guide fixture',-2,6)]
    reimport()
    bad=airing('Baby guide disputed')
    good=airing('True Baby TV')
    expected={'UK EUROSPORT','UK SKY CINEMA','UK TNT','UK Baby TV +1','CA Sports'}
    def verify():
        channels=inventory()
        excluded={name for name,r in channels.items() if r.get('guide_conflict')==1}
        assert excluded==expected,excluded
        assert host.get('/guide/channels?search=EUROSPORT')['items']==[]
        assert host.get('/guide/channels?listings=all&search=SKY')['items']==[]
        assert host.get('/find?search=Baby%20guide%20disputed')['items']==[]
        assert host.request('GET','/find/airings/'+bad+'/feeds')[0]==404
        assert host.request('GET','/guide/airings/'+bad+'/now-next')[0]==404
        assert host.request('POST','/guide/airings/'+bad+'/viewers')[0]==404
        assert host.get('/guide/airings/'+good+'/now-next')['current']['title']=='True Baby TV'
        assert {r['name'] for r in host.get('/find/airings/'+good+'/feeds')['items']}=={'UK Baby TV HD','Baby TV (FHD) (S)'}
        assert {r['name'] for r in host.get('/find/airings/'+airing('Opaque guide fixture')+'/feeds')['items']}=={'Fixture Sports East','Fixture Sports West'}
        code,body=host.request('GET','/recording-readiness?'+urlencode(params))
        assert code==409 and body['code']=='provider-guide-station-mismatch',(code,body)
        assert not host.get('/channels/'+wrong+'/master')['canPrefer']
        backups=host.get('/find/airings/'+good+'/feeds/'+channels['UK Baby TV HD']['id']+'/backups')['items']
        assert [r['name'] for r in backups] == ['Baby TV (FHD) (S)'],backups

    verify()
    # Simulate upgrading a database first imported by the older application.
    host.stop()
    with closing(sqlite3.connect(host.db)) as db,db:
        db.execute('DELETE FROM guide_mapping_conflicts')
        db.execute('DELETE FROM guide_collision_scans')
    host.start()
    verify()
    deadline=time.monotonic()+45
    while time.monotonic()<deadline:
        state=read('SELECT state,reason FROM jobs WHERE id=?',(job['jobId'],))[0]
        if state[0]=='failed': break
        time.sleep(.25)
    assert state==('failed','provider-guide-station-mismatch'),state
    assert not any(k.startswith('/stream/') for k in provider.counts())
    print('Qualified case collision on import and upgraded startup: sports/cinema/TNT/shifted feeds excluded, both genuine Baby TV variants retained, opaque guide preserved; previously scheduled wrong feed failed without an upstream request.')
finally:
    case.doCleanups()
