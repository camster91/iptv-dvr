"""Independent private HTTP persistence/isolation/scale and real bundle/backend verification.
Synthetic accounts and loopback metadata only. No production state.
"""
from contextlib import closing
from concurrent.futures import ThreadPoolExecutor
import importlib.util,json,os,secrets,sqlite3,subprocess,sys,time,urllib.parse,uuid
from pathlib import Path
spec=importlib.util.spec_from_file_location('favorite_persistence_find',Path(__file__).with_name('core-find-http.py'))
m=importlib.util.module_from_spec(spec);spec.loader.exec_module(m)
m.ARTIFACT=Path(sys.argv[1]).resolve()
case=m.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
checks=[];result={'passed':False,'checks':checks,'cleanupVerified':False}
login={}
original=m.FindHost.authenticate
def capture(self,username,password):
    login.update(username=username,password=password)
    return original(self,username,password)
m.FindHost.authenticate=capture

def need(ok,label):
    if not ok:raise AssertionError(label)
def sql(statement,args=()):
    with closing(sqlite3.connect(case.host.db,timeout=5)) as db:
        with db:return db.execute(statement,args).fetchall()
def page(**extra):
    return case.host.request('GET','/guide/channels?'+urllib.parse.urlencode(dict(fromUtcMs=case.from_ms,toUtcMs=case.from_ms+86400000,**extra)))
def saved(**extra):return case.host.request('GET','/guide/favorites?'+urllib.parse.urlencode(extra))
def exact(g):return case.host.request('GET','/guide/channels/'+g+'/favorite')
def put(g,flag,v):return case.host.request('PUT','/guide/channels/'+g+'/favorite',{'isFavorite':flag,'expectedVersion':v})
def restart(artifact=None):
    case.host.stop()
    if artifact is not None:case.host.artifact=artifact
    case.host.start();original(case.host,login['username'],login['password'])
try:
    import ctypes
    class Memory(ctypes.Structure):
        _fields_=[('length',ctypes.c_ulong),('load',ctypes.c_ulong)]+[(name,ctypes.c_ulonglong) for name in ('total','available','totalPage','availablePage','totalVirtual','availableVirtual','extended')]
    memory=Memory();memory.length=ctypes.sizeof(memory)
    need(ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory)) and memory.available>3*2**30,'available-memory-must-exceed-3GiB')
    case.setUp();status,p=page();need(status==200,'list-failed');ids=[x['id'] for x in p['items']];g=ids[-1]
    need(put(g,True,0)[0]==200,'star-failed')
    # Concurrent CAS has one winner and one stale refusal, never two toggles.
    with ThreadPoolExecutor(max_workers=2) as pool:
        statuses=list(pool.map(lambda _:put(g,False,1)[0],range(2)))
    need(sorted(statuses)==[200,409] and exact(g)[1]['version']==2,'concurrent-cas-failed')
    need(put(g,True,2)[0]==200,'restar-failed');checks.append('concurrent-cas-single-winner')
    # Native synthetic account B uses the same fixture password hash, then logs in through real HTTP.
    actor=sql('SELECT id FROM users')[0][0];other=uuid.uuid4().hex
    sql("INSERT INTO users(id,username,password_hash,auth_version,created_ms) SELECT ?,'fixture-second',password_hash,1,created_ms FROM users WHERE id=?",(other,actor))
    need(case.host.request('DELETE','/session')[0]==204,'logout-failed')
    original(case.host,'fixture-second',login['password'])
    need(exact(g)[1]['isFavorite'] is False and exact(g)[1]['version']==0,'account-isolation-failed')
    need(page(scope='favorites')[1]['items']==[],'account-list-isolation-failed')
    need(saved(limit=1)==(200,dict(items=[],nextCursor=None,catalogueVersion=saved(limit=1)[1]['catalogueVersion'])),'saved-account-list-isolation-failed')
    case.host.request('DELETE','/session');original(case.host,login['username'],login['password'])
    need(exact(g)[1]['isFavorite'] is True and exact(g)[1]['version']==3,'login-persistence-failed')
    checks.append('real-login-account-isolation-and-return')
    restart();need(exact(g)[1]['version']==3 and exact(g)[1]['isFavorite'] is True,'restart-persistence-failed')
    checks.append('owned-host-restart-persistence')
    before=exact(g)[1];case.fixture.renamed=True
    for source in case.sources.values():need(case.host.import_source(source)[0]==200,'reimport-failed')
    need(exact(g)[1]==before and any(x['id']==g and x['isFavorite'] for x in page()[1]['items']),'stable-reimport-identity-failed')
    checks.append('renamed-reimport-stable-exact-guide-key')
    # Populate the existing 40000-physical-channel shape without ever opening its unused stream refs.
    source=case.sources['one'];generation=sql('SELECT catalog_generation FROM sources WHERE id=?',(source,))[0][0]
    sql("""WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<40000)
    INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,version,guide_key,suggested_guide_key,guide_override_state,catalog_state,last_seen_generation,identity_version)
    SELECT printf('favorite-scale-%05d',i),?,printf('favorite-key-%05d',i),printf('Scale HD %05d',i),'unused-fixture-reference',0,1,'shared','shared','provider','active',?,1 FROM n""",(source,generation))
    for target in ids:
        current=exact(target)[1];need(put(target,True,current['version'])[0]==200,'page-seed-explicit-star-failed')
    hits=case.fixture.counts();t=time.monotonic();seen=[];cursor=None
    while True:
        status,p=page(scope='favorites',limit=1,**({'cursor':cursor} if cursor else {}))
        need(status==200 and len(p['items'])<=1 and len(json.dumps(p).encode())<81920,'bounded-favorite-page-failed')
        seen.extend(x['id'] for x in p['items']);cursor=p['nextCursor']
        if cursor is None:break
        need(len(seen)<30,'pagination-loop')
    need(sorted(seen)==sorted(ids) and len(seen)==len(set(seen)) and time.monotonic()-t<5,'favorite-pagination-loss-or-budget')
    status,p=page(scope='favorites',limit=1);cursor=p['nextCursor'];need(cursor,'cursor-required')
    need(page(scope='all',limit=1,cursor=cursor)[0]==422,'cursor-scope-not-bound')
    current=exact(g)[1];need(put(g,False,current['version'])[0]==200,'cursor-mutation-failed')
    need(page(scope='favorites',limit=1,cursor=cursor)[0]==409,'cursor-revision-not-bound')
    need(case.fixture.counts()==hits,'favorite-read-fetched-provider')
    checks.append('forty-thousand-channels-filtered-keyset-pages-budget-and-invalidation')
    # Session saved-list pages have no programme window and bind actor, limit,
    # catalogue and preference revision. Exercise actual HTTP, not SQL extraction.
    current=exact(g)[1];need(put(g,True,current['version'])[0]==200,'saved-cursor-setup')
    status,sp=saved(limit=1);need(status==200 and len(sp['items'])==1 and sp['nextCursor'],'saved-cursor-required')
    saved_cursor=sp['nextCursor'];seen_saved=[];c=None
    while True:
        status,sp=saved(limit=1,**({'cursor':c} if c else {}))
        need(status==200 and len(sp['items'])<=1 and len(json.dumps(sp).encode())<81920,'saved-page-bound')
        seen_saved.extend(x['guideId'] for x in sp['items']);c=sp['nextCursor']
        if c is None:break
        need(len(seen_saved)<=len(ids),'saved-page-loop')
    need(seen_saved==sorted(ids) and len(set(seen_saved))==len(ids),'saved-page-loss-order-duplicate')
    need(saved(limit=2,cursor=saved_cursor)[0]==409,'saved-limit-cursor-not-bound')
    need(case.host.request('DELETE','/session')[0]==204,'saved-cursor-logout')
    original(case.host,'fixture-second',login['password'])
    need(saved(limit=1,cursor=saved_cursor)[0]==409,'saved-cursor-account-not-bound')
    case.host.request('DELETE','/session');original(case.host,login['username'],login['password'])
    current=exact(g)[1];need(put(g,False,current['version'])[0]==200,'saved-revision-mutation')
    need(saved(limit=1,cursor=saved_cursor)[0]==409,'saved-revision-cursor-not-bound')
    current=exact(g)[1];need(put(g,True,current['version'])[0]==200,'saved-revision-restore')
    status,sp=saved(limit=1);saved_cursor=sp['nextCursor'];need(saved_cursor,'saved-catalogue-cursor-required')
    owner_for_cursor=sql('SELECT source_id FROM source_guides WHERE id=?',(g,))[0][0]
    sql('UPDATE sources SET version=version+1 WHERE id=?',(owner_for_cursor,))
    need(saved(limit=1,cursor=saved_cursor)[0]==409,'saved-catalogue-cursor-not-bound')
    # A current channel without eligible airings remains Available in management.
    airings=sql('SELECT id,current FROM guide_airings WHERE guide_id=?',(g,))
    sql('UPDATE guide_airings SET current=0 WHERE guide_id=?',(g,))
    try:
        status,sp=saved(limit=40)
        row=next(x for x in sp['items'] if x['guideId']==g)
        need(status==200 and row['available'] is True and not any(x['id']==g for x in page()[1]['items']),'saved-no-programme-availability')
    finally:
        for airing,was_current in airings:sql('UPDATE guide_airings SET current=? WHERE id=?',(was_current,airing))
    need(case.fixture.counts()==hits,'saved-list-fetched-provider')
    checks.append('session-saved-list-account-limit-catalogue-revision-pages-and-no-programmes')
    # Disabled source retains a truthful unavailable favorite which can be removed.
    current=exact(g)[1];need(put(g,True,current['version'])[0]==200,'unavailable-setup-star')
    owner=sql('SELECT source_id FROM source_guides WHERE id=?',(g,))[0][0]
    sql('UPDATE sources SET enabled=0,version=version+1 WHERE id=?',(owner,))
    current=exact(g)[1];need(current['available'] is False and current['isFavorite'] is True,'unavailable-readback-lost')
    need(put(g,True,current['version'])[0]==409,'unavailable-star-allowed')
    unavailable_version=current['version']
    unavailable_name=sql("SELECT COALESCE((SELECT MIN(name) FROM channels WHERE source_id=? AND guide_key=(SELECT guide_key FROM source_guides WHERE id=?)),'Unavailable channel')",(owner,g))[0][0]
    checks.append('unavailable-retention-before-real-browser-removal')
    # Real browser against the actual owned backend, normal UI login; two independent contexts.
    node=r"""
const {createRequire}=await import('node:module');const require=createRequire(process.cwd()+'/fixture.cjs');const {chromium}=require(process.env.PLAYWRIGHT_MODULE);
let input='';for await(const c of process.stdin)input+=c;const x=JSON.parse(input);const browser=await chromium.launch({headless:true,executablePath:process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
try{let puts=0,reads=0;const bad=[];for(let i=0;i<2;i++){const context=await browser.newContext({viewport:{width:390,height:844},serviceWorkers:'block'});try{const page=await context.newPage();page.setDefaultTimeout(10000);await page.goto(x.origin+'/guide');await page.getByLabel('Username',{exact:true}).fill(x.username);await page.getByLabel('Password',{exact:true}).fill(x.password);await page.getByRole('button',{name:'Sign in',exact:true}).click();await page.getByRole('button',{name:'All channels',exact:true}).waitFor();await page.getByRole('button',{name:'Manage favorites',exact:true}).click();const region=page.getByRole('region',{name:'Saved favorites',exact:true});await region.getByText('Loading saved favorites…',{exact:true}).waitFor({state:'hidden'});const remove=region.getByRole('button',{name:'Remove '+x.name+' from favorites',exact:true});if(i===0){await remove.waitFor();if(!/Unavailable/.test(await remove.locator('..').innerText()))throw Error('unavailable-label-missing');for(const width of [320,390,700]){await page.setViewportSize({width,height:900});if(!await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1))throw Error('overflow');const box=await remove.boundingBox();if(!box||box.width<44||box.height<44)throw Error('remove-target-size');}page.on('request',r=>{const u=new URL(r.url());if(r.method()!=='GET'){if(r.method()!=='PUT'||u.pathname!=='/api/v1/guide/channels/'+x.guide+'/favorite')bad.push('unrelated-write');else{const b=r.postDataJSON();if(JSON.stringify(b)!==JSON.stringify({isFavorite:false,expectedVersion:x.version}))bad.push('removal-body');puts++;}}if(r.method()==='GET'&&u.pathname==='/api/v1/guide/channels/'+x.guide+'/favorite')reads++;});await remove.focus();await page.keyboard.press('Space');await remove.waitFor({state:'detached'});await page.getByRole('status').filter({hasText:'Favorite updated for'}).waitFor();if(puts!==1||reads!==1||bad.length)throw Error('exact-removal-readback');if(!await region.getByRole('button',{name:'Reload favorites',exact:true}).evaluate(b=>b===document.activeElement))throw Error('removal-focus');}else if(await remove.count())throw Error('second-context-retained-selection');await page.reload();await page.getByRole('button',{name:'Manage favorites',exact:true}).click();await region.getByText('Loading saved favorites…',{exact:true}).waitFor({state:'hidden'});if(await remove.count())throw Error('reload-retained-selection');}finally{await context.close();}}console.log(JSON.stringify({passed:true,contexts:2,realBackend:true,unavailableRemovedBeforeRestoration:true,puts,exactReads:reads}));}finally{await browser.close();}
"""
    env=os.environ.copy()
    env.setdefault('PLAYWRIGHT_MODULE','')
    env.setdefault('PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH','')
    browser_baseline={table:sql('SELECT * FROM '+table) for table in ('sources','channels','guide_airings','jobs','recordings','guide_favorites')}
    browser_hits=case.fixture.counts()
    browser=subprocess.run(['node','--input-type=module','-e',node],input=json.dumps(dict(origin=case.host.origin,guide=g,name=unavailable_name,version=unavailable_version,**login)),text=True,capture_output=True,env=env,timeout=100)
    need(browser.returncode==0,'real-browser-backend-failed:'+browser.stderr[-1000:]);result['browser']=json.loads(browser.stdout)
    current=exact(g)[1]
    need(current==dict(guideId=g,isFavorite=False,version=unavailable_version+1,available=False),'real-browser-unavailable-exact-readback')
    for table,rows in browser_baseline.items():
        actual=sql('SELECT * FROM '+table)
        if table=='guide_favorites':
            columns=[r[1] for r in sql('PRAGMA table_info(guide_favorites)')];expected=[]
            for row in rows:
                value=dict(zip(columns,row))
                if value['user_id']==actor and value['guide_id']==g:value.update(is_favorite=0,version=unavailable_version+1)
                expected.append(tuple(value[c] for c in columns))
            need(sorted(actual,key=repr)==sorted(expected,key=repr),'real-browser-unrelated-preference-mutation')
        else:need(sorted(actual,key=repr)==sorted(rows,key=repr),'real-browser-unrelated-business-mutation')
    need(case.fixture.counts()==browser_hits,'real-browser-provider-or-media-request')
    checks.append('actual-bundle-real-backend-unavailable-removal-before-restoration-two-contexts-api-reload')
    sql('UPDATE sources SET enabled=1,version=version+1 WHERE id=?',(owner,))
    if len(sys.argv)>2:
        retained=sql('SELECT user_id,guide_id,is_favorite,version FROM guide_favorites ORDER BY user_id,guide_id')
        restart(Path(sys.argv[2]).resolve())
        need(sql('SELECT user_id,guide_id,is_favorite,version FROM guide_favorites ORDER BY user_id,guide_id')==retained,'old-binary-favorite-retention-failed')
        restart(m.ARTIFACT)
        need(sql('SELECT user_id,guide_id,is_favorite,version FROM guide_favorites ORDER BY user_id,guide_id')==retained,'new-binary-favorite-retention-failed')
        need(page()[0]==200,'rollback-guide-read-failed');checks.append('populated-old-new-reopening-favorites-retained')
    result['passed']=True
except Exception as e:result['failure']=str(e) if isinstance(e,AssertionError) else type(e).__name__
finally:
    login.clear();cleaned=case.doCleanups();result['cleanupVerified']=bool(cleaned and hasattr(case,'temp') and not Path(case.temp.name).exists());result['passed'] &= result['cleanupVerified']
print(json.dumps(result));sys.exit(0 if result['passed'] else 1)
