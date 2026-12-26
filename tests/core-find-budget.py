"""Owned SQLite query-workload fixture, not importer/identity or production evidence.
Run: python tests/core-find-budget.py CANDIDATE
Seeds synthetic query rows only. No streams, recording or UI operations.
"""
from pathlib import Path
from contextlib import closing
from typing import Any, cast
import argparse, base64, importlib.util, json, re, sqlite3, time

REPO=Path(__file__).resolve().parents[1]
parser=argparse.ArgumentParser()
parser.add_argument('candidate')
parser.add_argument('--extra-feeds',type=int,default=5000)
parser.add_argument('--extra-airings',type=int,default=500)
parser.add_argument('--historical-airings',type=int,default=0)
parser.add_argument('--orphan-feeds',type=int,default=0)
args=parser.parse_args()
assert 1<=args.extra_feeds<=45000 and 1<=args.extra_airings<=450000
assert 0<=args.historical_airings<=500000 and 0<=args.orphan_feeds<=100000
spec=importlib.util.spec_from_file_location('owned_find_budget',REPO/'tests/core-find-http.py')
assert spec is not None and spec.loader is not None
m=cast(Any,importlib.util.module_from_spec(spec));spec.loader.exec_module(m)
m.ARTIFACT=(REPO/args.candidate).resolve()
case=m.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
try:
    case.setUp()
    initial_groups=case.groups()
    db_path=case.host.db.resolve()
    assert db_path.is_relative_to(Path(case.temp.name).resolve())
    assert Path(case.temp.name).name.startswith('dvr-verify-core-find-')
    with closing(sqlite3.connect(db_path,timeout=5)) as db:
        source=case.sources['one']
        template=db.execute('SELECT a.guide_id,a.generation,a.identity,a.category FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.source_id=? AND g.guide_key=? AND a.current=1 LIMIT 1',(source,'shared')).fetchone()
        assert template is not None
        db.execute('BEGIN IMMEDIATE')
        db.execute('''WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<?)
            INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,version,guide_key,suggested_guide_key,guide_override_state,catalog_state,last_seen_generation,identity_version)
            SELECT printf('budget-feed-%05d',i),?,printf('budget-key-%05d',i),printf('Budget Feed %05d',i),'fixture-unused-reference',0,1,'shared','shared','provider','active',?,1 FROM n''',(args.extra_feeds,source,template[1]))
        db.execute('''WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<?)
            INSERT INTO guide_airings(id,guide_id,title,start_ms,end_ms,episode_key,identity,category,metadata_fingerprint,generation,current)
            SELECT printf('budget-airing-%05d',i),?,printf('Budget Show %05d',i),?+i*1000,?+i*1000+30000,NULL,?,?,printf('%064x',i),?,1 FROM n''',
            (args.extra_airings,template[0],case.from_ms+3600000,case.from_ms+3600000,template[2],template[3],template[1]))
        db.execute('''INSERT INTO feed_presentations(id,source_id,channel_id,name,guide_key,group_title,language,advertised_quality,presentation_key,generation)
            SELECT 'presentation-'||id,source_id,id,name,guide_key,'Budget fixture','en-CA','FHD',name,last_seen_generation
            FROM channels WHERE id LIKE 'budget-feed-%' ''')
        if args.historical_airings:
            db.execute('''WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<?)
                INSERT INTO guide_airings(id,guide_id,title,start_ms,end_ms,episode_key,identity,category,metadata_fingerprint,generation,current)
                SELECT printf('history-airing-%05d',i),?,printf('Historical Show %05d',i),?-i*1000,?-i*1000+30000,NULL,?,?,printf('%064x',i),0,0 FROM n''',
                (args.historical_airings,template[0],case.from_ms-86400000,case.from_ms-86400000,template[2],template[3]))
        if args.orphan_feeds:
            db.execute('''WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<?)
                INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,version,guide_key,suggested_guide_key,guide_override_state,catalog_state,last_seen_generation,identity_version)
                SELECT printf('orphan-feed-%05d',i),?,printf('orphan-key-%05d',i),printf('Historical Feed %05d',i),'fixture-unused-reference',0,1,'shared','shared','provider','orphan',0,1 FROM n''',
                (args.orphan_feeds,source))
        db.commit()
        counts={'physicalChoices':db.execute("SELECT COUNT(*) FROM channels WHERE source_id=? AND guide_key='shared' AND catalog_state='active'",(source,)).fetchone()[0],
                'currentAirings':db.execute('SELECT COUNT(*) FROM guide_airings WHERE guide_id=? AND current=1',(template[0],)).fetchone()[0],
                'historicalAirings':db.execute('SELECT COUNT(*) FROM guide_airings WHERE current=0').fetchone()[0],
                'orphanFeeds':db.execute("SELECT COUNT(*) FROM channels WHERE catalog_state='orphan'").fetchone()[0],
                'currentPresentations':db.execute('SELECT COUNT(*) FROM feed_presentations WHERE source_id=? AND generation=?',(source,template[1])).fetchone()[0]}
        # Plan-only mirror under Python SQLite: actual HTTP below exercises the
        # real app's winsqlite3/dvr_fold. Do not conflate these two engines.
        db.create_function('dvr_fold',1,lambda value: None if value is None else value.strip().lower(),deterministic=True)
        db.create_function('dvr_title_search',1,lambda value: None if value is None else
                           value.strip().lower().replace("’", "'").replace("s's ", "s ").replace("'", ""),deterministic=True)
        source_text=(REPO/'src/Dvr.Host/FindService.cs').read_text()
        cte=re.search(r'private const string Search = """(.*?)"""',source_text,re.S)
        grouped=re.search(r'var rows = store.Db.Query\(Search \+ """(.*?)"""',source_text,re.S)
        assert cte is not None and grouped is not None
        plan=[row[3] for row in db.execute('EXPLAIN QUERY PLAN '+cte.group(1)+grouped.group(1),
              (case.from_ms,case.from_ms+7*m.DAY,case.from_ms,'zzzz-not-present-anywhere',0,0,'','',21))]
        assert sum('MATERIALIZE matched_guides' in step for step in plan)==1, 'Matching guide set must be materialized once'
        assert not any('CORRELATED LIST SUBQUERY' in step for step in plan), 'Matching-guide membership must not be rebuilt per airing'
        presentation_step=next(index for index,step in enumerate(plan) if 'SEARCH p USING' in step and 'feed_presentations_source' in step)
        channel_step=next(index for index,step in enumerate(plan) if 'SEARCH c USING' in step and 'sqlite_autoindex_channels_1' in step)
        assert presentation_step<channel_step, 'Alias search must scan current presentations then channel PK, not rescan source presentations per channel'
        print(json.dumps({'planEngine':'Python SQLite '+sqlite3.sqlite_version,'sourceSqlPlan':plan}),flush=True)
    observed={}
    first=None
    for name,query in [('default',{}),('title-hit',{'search':'Budget Show'}),('title-and-feed-miss',{'search':'zzzz-not-present-anywhere'})]:
        start=time.perf_counter()
        page=case.get(case.query(limit=20,**query))
        if name=='default':first=page
        elapsed=time.perf_counter()-start
        assert len(page['items'])<=20
        if name=='title-and-feed-miss':assert page['items']==[]
        if name=='title-hit':
            expected=list(range(1,min(20,args.extra_airings)+1))
            assert [row['id'] for row in page['items']]==[f'budget-airing-{i:05d}' for i in expected], 'Title-hit page omitted or substituted seeded groups'
            assert [row['title'] for row in page['items']]==[f'Budget Show {i:05d}' for i in expected]
            assert all(row['airingCount']==1 for row in page['items']), 'Physical presentations multiplied canonical airing counts'
        observed[name]=round(elapsed,3)
        print(json.dumps({'case':name,'elapsedSeconds':observed[name],**counts}),flush=True)
    if first is not None and first['nextCursor']:
        # Crafted unsigned *read-only metadata* cursor, not an auth token: seek
        # near the seeded tail without thousands of warm-up requests. This is
        # late-keyset workload evidence, not a full UI pagination journey.
        token=first['nextCursor']
        cursor=json.loads(base64.urlsafe_b64decode(token+'='*((4-len(token)%4)%4)))
        tail=max(1,args.extra_airings-30)
        cursor.update(LastText=f'budget-airing-{tail:05d}',LastTime=case.from_ms+3600000+tail*1000,LastCategory=template[3])
        token=base64.urlsafe_b64encode(json.dumps(cursor,separators=(',',':')).encode()).decode().rstrip('=')
        start=time.perf_counter()
        late=case.get(case.query(limit=20,cursor=token))
        observed['late-keyset-seek']=round(time.perf_counter()-start,3)
        assert late['items'] and len(late['items'])<=20
        assert not ({row['id'] for row in first['items']} & {row['id'] for row in late['items']})
        after=(cursor['LastTime'],f'budget show {tail:05d}',template[3])
        candidates=[(row['nextStartUtcMs'],row['title'].strip().lower(),row['category'],row['id'])
                    for row in initial_groups
                    if (row['nextStartUtcMs'],row['title'].strip().lower(),row['category'])>after]
        candidates.extend((cursor['LastTime']+(i-tail)*1000,f'budget show {i:05d}',template[3],f'budget-airing-{i:05d}')
                          for i in range(tail+1,min(args.extra_airings,tail+20)+1))
        assert [row['id'] for row in late['items']]==[row[3] for row in sorted(candidates)[:20]], 'Late-keyset page did not match the exact seeded tail'
        print(json.dumps({'case':'late-keyset-seek','elapsedSeconds':observed['late-keyset-seek'],**counts}),flush=True)
    assert max(observed.values())<2.5,'Small catalogue query budget exceeded: search must not rescan all matching feeds for every airing'
    print('PASS bounded-query workload fixture; not maximum-catalogue or importer certification',flush=True)
finally:
    assert case.doCleanups(), 'Owned query fixture cleanup failed'
    assert not Path(case.temp.name).exists(), 'Owned query fixture state was not removed'
