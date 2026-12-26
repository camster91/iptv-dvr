"""Independent private native/official SDK Favorites paging and encoded budget counterexamples."""
import asyncio,importlib.util,json,os,sys
from pathlib import Path
spec=importlib.util.spec_from_file_location('favorites_sdk_checks',Path(__file__).with_name('local-mcp-favorites-stdio.py'))
f=importlib.util.module_from_spec(spec);spec.loader.exec_module(f)
g=f.guards;need=f.need
failure={};metrics={}
async def protocol(host,server,actor,key,checks):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters,stdio_client
    source=host.rows('SELECT id FROM sources')[0]['id']
    # 45 distinct stable identities with legal, escape-heavy display names, plus 40000 physical variants.
    source_name='源'*400
    g.execute(host,'UPDATE sources SET name=? WHERE id=?',(source_name,source))
    for i in range(45):
        guide='favorite-budget-%03d'%i;keyname='favorite-key-%03d'%i
        g.execute(host,'INSERT INTO source_guides(id,source_id,guide_key,generation,last_success_ms,anchor_channel_id) SELECT ?,id,?,catalog_generation,0,? FROM sources WHERE id=?',(guide,keyname,guide,source))
        g.execute(host,"INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,version,guide_key,suggested_guide_key,guide_override_state,catalog_state,last_seen_generation,identity_version) SELECT ?,id,?,?,'unused-fixture-reference',0,1,?,?,'provider','active',catalog_generation,1 FROM sources WHERE id=?",(guide,keyname,'界'*400+'%03d'%i,keyname,keyname,source))
    g.execute(host,"""WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<40000)
      INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,version,guide_key,suggested_guide_key,guide_override_state,catalog_state,last_seen_generation,identity_version)
      SELECT printf('sdk-physical-%05d',i),?,printf('sdk-key-%05d',i),printf('Scale %05d',i),'unused-fixture-reference',0,1,'favorite-key-000','favorite-key-000','provider','active',catalog_generation,1 FROM sources CROSS JOIN n WHERE sources.id=?""",(source,source))
    baseline=f.preserved(host);hits=server.counts()
    params=StdioServerParameters(command=str(f.support.PYTHON),args=[str(f.support.SERVER),*f.support.arguments(host)],env=f.support.child_env(host))
    with (host.root/'favorite-budget-private.log').open('w',encoding='utf8') as log:
      async with stdio_client(params,errlog=log) as (read,write):
       async with ClientSession(read,write,read_timeout_seconds=20.0) as session:
        await session.initialize();f.schemas(await session.list_tools())
        async def call(name,args,error=False):
            r=await session.call_tool(name,args,read_timeout_seconds=20.0)
            value=r.model_dump(by_alias=True,mode='json')
            # Preserve finite failure for RED even though returned business error is otherwise valid.
            if not error:need(value.get('isError') is False,'legal-favorite-page-refused')
            return f.validate_result(value,host,key,error)
        expected=['favorite-budget-%03d'%i for i in range(45)]
        for guide in expected:
            f.exact(await call('set_favorite',{f.ACTOR:actor,'guide_id':guide,'is_favorite':True,'expected_version':0}),guide,True,1)
        checks.append('forty-five-real-domain-stars-no-default-seeding')
        maximum=0
        for limit in (1,20,40):
            seen=[];cursor=None
            for _ in range(50):
                args={f.ACTOR:actor,'limit':limit,**({'cursor':cursor} if cursor else {})}
                p=await call('list_favorites',args)
                need(len(p['items'])<=limit,'favorite-list-count-budget')
                seen.extend(x['guideId'] for x in p['items']);cursor=p['nextCursor']
                if cursor is None:break
            need(seen==expected and len(seen)==len(set(seen)),'favorite-keyset-loss-or-duplication')
        # Actual delivered call.py and duplicated text + structuredContent envelope at max page.
        p=f.bridge(host,key,'list_favorites',{f.ACTOR:actor,'limit':40})
        need(len(p['items'])==40 and p['nextCursor'] is not None,'favorite-helper-max-page-invalid')
        metrics['maxPageHelperEnvelopeBytes']=(host.root/'favorites-helper-private.out').stat().st_size
        need(metrics['maxPageHelperEnvelopeBytes']<=262144,'favorite-helper-envelope-budget-exceeded')
        import re
        native=(g.core.REPO/'src/Dvr.Host/LocalMcpFavoriteEndpoints.cs').read_text()
        query=re.search(r'var rows = store.Db.Query\("""\n(.*?)\n\s*""", actor.UserId',native,re.S).group(1)
        import sqlite3
        from contextlib import closing
        with closing(sqlite3.connect(host.db.resolve().as_uri()+'?mode=ro',uri=True)) as db:
            db.create_function('dvr_fold',1,lambda x:x.casefold() if isinstance(x,str) else '')
            plan=db.execute('EXPLAIN QUERY PLAN '+query,(actor,'','','','',41)).fetchall()
        metrics['queryPlanEngine']='python-sqlite-'+sqlite3.sqlite_version+' (supplemental; actual query SQL)'
        metrics['queryPlan']=[x[3] for x in plan]
        need(any('SEARCH f USING INDEX' in x and 'user_id=?' in x for x in metrics['queryPlan']),'favorite-account-index-not-used')
        checks.append('actual-list-query-plan-account-index')
        checks.append('default-max-encoded-sdk-pages-no-omissions-duplicates')
        p=await call('list_favorites',{f.ACTOR:actor,'limit':1});cursor=p['nextCursor']
        e=await call('list_favorites',{f.ACTOR:actor,'limit':1,'cursor':cursor,'search':'different'},True)
        need(e=={'code':'machine-control-cursor-stale'},'favorite-search-cursor-not-bound')
        await call('set_favorite',{f.ACTOR:actor,'guide_id':expected[-1],'is_favorite':False,'expected_version':1})
        e=await call('list_favorites',{f.ACTOR:actor,'limit':1,'cursor':cursor},True)
        need(e=={'code':'machine-control-cursor-stale'},'favorite-revision-cursor-not-bound')
        current=await call('list_favorites',{f.ACTOR:actor,'limit':1});cursor=current['nextCursor']
        g.execute(host,'UPDATE sources SET version=version+1 WHERE id=?',(source,))
        e=await call('list_favorites',{f.ACTOR:actor,'limit':1,'cursor':cursor},True)
        need(e=={'code':'machine-control-cursor-stale'},'favorite-catalogue-cursor-not-bound')
        checks.append('sdk-cursors-bind-search-favorite-and-catalogue-revisions')
        # Truthful unavailable retained favorites are included, never remapped.
        g.execute(host,'UPDATE sources SET enabled=0,version=version+1 WHERE id=?',(source,))
        p=await call('list_favorites',{f.ACTOR:actor,'limit':40})
        need(p['items'] and all(x['available'] is False for x in p['items']),'unavailable-favorite-list-not-truthful')
        checks.append('sdk-retained-unavailable-favorites')
        need(server.counts()==hits,'favorite-list-network-side-effect')
        need(host.rows('SELECT COUNT(*) n FROM jobs')[0]['n']==0 and host.rows('SELECT COUNT(*) n FROM recordings')[0]['n']==0 and not host.media.exists(),'favorite-list-media-side-effect')

def qualify(host,server,case,checks,work):
    try:
        actor,source,key,machine,probe=g.setup(host,server,True)
        need(g.send(machine,key,g.envelope(actor,source,key,1))[0]==200,'private-import-failed')
        asyncio.run(asyncio.wait_for(protocol(host,server,actor,key,checks),240))
    except BaseException as e:
        failure['label']=f.finite_failure(e) or 'favorite-budget-fixture-failed';raise
r=g.run_case(Path(sys.argv[1]).resolve(),'favorite-budget',qualify)
if failure:r['failure']=failure['label']
r['metrics']=metrics
print(json.dumps(r));sys.exit(0 if r['passed'] else 1)
