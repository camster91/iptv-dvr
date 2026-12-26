"""Read-only Guide API coverage on an owned 40,000-channel synthetic catalogue."""
import importlib.util
import json
from pathlib import Path
import sqlite3
import sys
import time
from urllib.parse import urlencode
from contextlib import closing

spec=importlib.util.spec_from_file_location('guide_fixture',Path(__file__).with_name('core-find-http.py'))
m=importlib.util.module_from_spec(spec);spec.loader.exec_module(m)
m.ARTIFACT=Path(sys.argv[1]).resolve()
case=m.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
result={'passed':False,'cleanupVerified':False,'checks':[]}
try:
    case.setUp()
    with closing(sqlite3.connect(case.host.db,timeout=5)) as db:
        source=case.sources['one']
        generation=db.execute('SELECT catalog_generation FROM sources WHERE id=?',(source,)).fetchone()[0]
        with db:
            db.execute('''WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<40000)
              INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,version,guide_key,suggested_guide_key,guide_override_state,catalog_state,last_seen_generation,identity_version)
              SELECT printf('guide-scale-%05d',i),?,printf('guide-scale-key-%05d',i),printf('Scale HD %05d',i),'unused-fixture-reference',0,1,'shared','shared','provider','active',?,1 FROM n''',(source,generation))
    before=case.snapshot()
    def get(**extra):
        params={'fromUtcMs':case.from_ms,'toUtcMs':case.from_ms+86400000,**extra}
        return case.host.request('GET','/guide/channels?'+urlencode(params))
    start=time.monotonic()
    status,page=get()
    assert status==200 and 0<len(page['items'])<=20,'guide-page-invalid'
    assert all(1<=len(x['programmes'])<=3 for x in page['items']),'guide-programmes-not-bounded'
    assert time.monotonic()-start<5,'guide-query-budget'
    result['checks'].append('forty-thousand-physical-channels-bounded-guide')
    status,filtered=get(search='Scale HD')
    assert status==200 and len(filtered['items'])==1,'guide-channel-search'
    item=filtered['items'][0]
    original=next(x for x in page['items'] if x['id']==item['id'])
    assert item['channelVersions']==original['channelVersions'] and item['name']==original['name'],'guide-search-changed-group'
    assert item['channelVersions']>=40000,'guide-versions-omitted'
    result['checks'].append('search-preserves-complete-equivalence-group')
    ids=[];cursor=None
    while True:
        status,p=get(limit=1,**({'cursor':cursor} if cursor else {}))
        assert status==200 and len(p['items'])<=1,'guide-keyset-page'
        ids.extend(x['id'] for x in p['items']);cursor=p['nextCursor']
        if not cursor:break
        assert len(ids)<30,'guide-pagination-loop'
    assert len(ids)==len(set(ids)) and ids==[x['id'] for x in page['items']],'guide-pagination-loss'
    status,p=get(limit=1)
    assert p['nextCursor'],'guide-fixture-needs-multiple-groups'
    assert get(limit=1,search='different',cursor=p['nextCursor'])[0]==422,'guide-cursor-scope'
    assert get(limit=21)[0]==422,'guide-limit-not-enforced'
    assert case.snapshot()==before,'guide-read-mutated-state'
    result['checks'].append('paging-scope-and-readonly-state')
    seen=[];cursor=None
    while True:
        params={'fromUtcMs':case.from_ms,'toUtcMs':case.from_ms+86400000,'limit':1}
        if cursor:params['cursor']=cursor
        status,detail=case.host.request('GET','/guide/channels/'+item['id']+'/programmes?'+urlencode(params))
        assert status==200 and len(detail['items'])<=1,'guide-programmes-page'
        seen.extend(x['id'] for x in detail['items']);cursor=detail['nextCursor']
        if not cursor:break
        other=next(x['id'] for x in page['items'] if x['id']!=item['id'])
        assert case.host.request('GET','/guide/channels/'+other+'/programmes?'+urlencode(dict(params,cursor=cursor)))[0]==422,'guide-programmes-cursor-scope'
        assert len(seen)<100,'guide-programmes-pagination-loop'
    with closing(sqlite3.connect(case.host.db,timeout=5)) as db:
        expected=[r[0] for r in db.execute('SELECT id FROM guide_airings WHERE guide_id=? AND current=1 AND end_ms>? AND start_ms<? ORDER BY start_ms,id',(item['id'],case.from_ms,case.from_ms+86400000))]
    assert seen==expected and len(seen)==len(set(seen)),'guide-programmes-channel-isolation'
    assert case.snapshot()==before,'guide-programmes-read-mutated-state'
    result['checks'].append('exact-channel-programmes-and-cursor-isolation')

    status,admin=case.host.request('GET','/channels/page?search=Scale')
    assert status==200 and len(admin['items'])==40 and admin['nextCursor'],'admin-channel-page-bound'
    status,second=case.host.request('GET','/channels/page?'+urlencode({'search':'Scale','after':admin['nextCursor']}))
    assert status==200 and len(second['items'])==40 and not ({x['id'] for x in admin['items']}&{x['id'] for x in second['items']}),'admin-channel-keyset'
    assert all(set(x)=={'id','name','guide_key','suggested_guide_key','guide_override_state','enabled','version'} for x in admin['items']),'admin-channel-private-fields'
    assert case.host.request('GET','/channels/page?'+urlencode({'search':'x'*121}))[0]==400,'admin-search-limit'
    assert case.snapshot()==before,'admin-channel-read-mutated-state'
    result['checks'].append('bounded-private-channel-administration')
    result['passed']=True
except Exception as error:
    result['failure']=str(error) if isinstance(error,AssertionError) else 'guide-fixture-failed'
finally:
    result['cleanupVerified']=case.doCleanups() and not Path(case.temp.name).exists()
    result['passed']=result['passed'] and result['cleanupVerified']
print(json.dumps(result))
sys.exit(0 if result['passed'] else 1)
