"""Backend-only publication atomicity regressions; owned synthetic state, no streams."""
import os
from pathlib import Path
from contextlib import closing
from typing import Any, cast
import datetime, hashlib, importlib.util, json, secrets, sqlite3, sys, tempfile, threading

REPO=Path(__file__).resolve().parents[1]
spec=importlib.util.spec_from_file_location('owned_feed_fixture',REPO/'tests/feed-identity-http.py')
assert spec is not None and spec.loader is not None
module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)
f=cast(Any,module)
SCRATCH=Path(os.environ.get('DVR_TEST_SCRATCH') or tempfile.gettempdir()).resolve()
failures=[]
CHANGE='normal'
original_xml=f.xml

def xml():
    text=original_xml().decode()
    if CHANGE=='category':text=text.replace('<category>Series</category>','<category>Movie</category>',1)
    if CHANGE=='episode':text=text.replace('EPFIX.1','EPFIX.CHANGED',1)
    return text.encode()
f.xml=xml

def check(value,label):
    print(('PASS ' if value else 'FAIL ')+label,flush=True)
    if not value:failures.append(label)

def snapshot(host,source):
    queries=[
      ('source','SELECT catalog_generation,last_import_ms,version FROM sources WHERE id=?',(source,)),
      ('feeds','SELECT * FROM channels WHERE source_id=? ORDER BY id',(source,)),
      ('presentations','SELECT * FROM feed_presentations WHERE source_id=? ORDER BY id',(source,)),
      ('aliases','SELECT * FROM feed_identity_aliases WHERE source_id=? ORDER BY identity_digest',(source,)),
      ('guides','SELECT * FROM source_guides WHERE source_id=? ORDER BY id',(source,)),
      ('airings','SELECT a.* FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.source_id=? ORDER BY a.id',(source,)),
      ('projections','SELECT p.* FROM programmes p JOIN channels c ON c.id=p.channel_id WHERE c.source_id=? ORDER BY p.id',(source,)),
      ('jobs','SELECT j.* FROM jobs j JOIN channels c ON c.id=j.channel_id WHERE c.source_id=? ORDER BY j.id',(source,)),
      ('recordings','SELECT r.* FROM recordings r JOIN jobs j ON j.id=r.job_id JOIN channels c ON c.id=j.channel_id WHERE c.source_id=? ORDER BY r.id',(source,)),
      ('stream-secrets','SELECT s.* FROM stream_secrets s WHERE s.reference IN (SELECT stream_ref FROM channels WHERE source_id=?) ORDER BY s.reference',(source,)),
      ('claims','SELECT x.* FROM series_episode_claims x JOIN series_rules r ON r.id=x.rule_id JOIN channels c ON c.id=r.channel_id WHERE c.source_id=? ORDER BY x.rule_id,x.episode_key',(source,)),
      ('rules','SELECT r.* FROM series_rules r JOIN channels c ON c.id=r.channel_id WHERE c.source_id=? ORDER BY r.id',(source,))]
    return hashlib.sha256(json.dumps({name:f.private(host.db,sql,args) for name,sql,args in queries},sort_keys=True).encode()).hexdigest()

def seed_nonanchor(host,source,*,rule=False,job=True,bad_padding=False,bad_canonical=False):
    guide=f.private(host.db,"SELECT * FROM source_guides WHERE source_id=? AND guide_key='shared'",(source,))[0]
    channel=f.private(host.db,"SELECT * FROM channels WHERE source_id=? AND guide_key='shared' AND id<>? AND catalog_state='active'",(source,guide['anchor_channel_id']))[0]
    airing=f.private(host.db,'SELECT * FROM guide_airings WHERE guide_id=? AND current=1',(guide['id'],))[0]
    pid='selected-'+secrets.token_hex(8);jid='job-'+secrets.token_hex(8);rid='rec-'+secrets.token_hex(8)
    host.stop()
    with closing(sqlite3.connect(host.db)) as db:
        db.execute('UPDATE channels SET enabled=1 WHERE id=?',(channel['id'],))
        db.execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category,airing_id,projection_state,projection_origin) VALUES(?,?,?,?,?,?,?,?,?,'current','selected')",(pid,channel['id'],airing['title'],airing['start_ms'],airing['end_ms'],airing['episode_key'],airing['identity'],airing['category'],airing['id']))
        if job:
            db.execute("INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,?,?,?,?,?,'scheduled',?,?)",(jid,channel['id'],pid,airing['title'],airing['start_ms'],airing['end_ms'],rid,airing['start_ms']-1000))
            db.execute("INSERT INTO recordings(id,job_id,title,status) VALUES(?,?,?,'growing')",(rid,jid,airing['title']))
        if rule:
            db.execute('INSERT INTO series_rules(id,channel_id,title,pre_padding_seconds,post_padding_seconds,created_ms) VALUES(?,?,?,?,0,?)',('rule-'+secrets.token_hex(8),channel['id'],airing['title'],2147483647 if bad_padding else 0,airing['start_ms']-1000))
        if bad_canonical:
            # Owned legacy-corruption fixture: unrelated source must not poison this import.
            db.execute("UPDATE guide_airings SET episode_key='dd_progid:EPFIX.UNRELATED' WHERE id=?",(airing['id'],))
        db.commit()
    return channel['id'],pid,jid

def run_case(candidate,root,name):
    global CHANGE
    CHANGE='normal';f.MODE='all'
    user='fixture-admin';password=secrets.token_urlsafe(24)
    host=f.Host(candidate,root)
    try:
        host.start();host.authenticate(user,password)
        source=host.source();assert host.import_source(source)[0]==200
        if name=='unrelated-rule':
            other=host.source();assert host.import_source(other)[0]==200
            seed_nonanchor(host,other,rule=True,bad_canonical=True)
            host.start();host.authenticate(user,password)
            other_before=snapshot(host,other)
            generation=f.private(host.db,'SELECT catalog_generation AS n FROM sources WHERE id=?',(source,))[0]['n']
            status,_=host.import_source(source)
            check(status==200,'unrelated rule cannot make a valid source import fail')
            check(f.private(host.db,'SELECT catalog_generation AS n FROM sources WHERE id=?',(source,))[0]['n']==generation+1,'valid source advances one generation')
            check(snapshot(host,other)==other_before,'unrelated source rules/projections/jobs remain unchanged')
            return
        seeded=seed_nonanchor(host,source,rule=name=='episode-rule',job=name!='post-publication-failure')
        if name=='post-publication-failure':
            # Owned failure seam AFTER GuideCatalog.Publish; series expansion is
            # deliberately paused, so it is no longer a valid failure injector.
            assert all(c.isalnum() or c in '-_' for c in source)
            with closing(sqlite3.connect(host.db)) as db:
                db.execute("CREATE TRIGGER owned_publication_failure BEFORE UPDATE OF catalog_generation ON sources "
                           "WHEN OLD.id='"+source+"' AND NEW.catalog_generation>OLD.catalog_generation "
                           "BEGIN SELECT RAISE(ABORT,'owned-publication-failure'); END")
                db.commit()
        host.start();host.authenticate(user,password)
        if name!='post-publication-failure':
            before=snapshot(host,source)
            assert host.import_source(source)[0]==200
            check(len(f.private(host.db,'SELECT id FROM programmes WHERE id=?',(seeded[1],)))==1,name+' unchanged-metadata selected projection remains usable')
            check(f.private(host.db,'SELECT channel_id,programme_id FROM jobs WHERE id=?',(seeded[2],))[0]=={'channel_id':seeded[0],'programme_id':seeded[1]},name+' unchanged-metadata exact job references retained')
        before=snapshot(host,source)
        CHANGE='category' if name=='category' else 'episode' if name in ('episode','episode-rule') else 'normal'
        status,_=host.import_source(source)
        check(status==422,name+' unsafe publication or scheduler failure is refused')
        check(snapshot(host,source)==before,name+' refusal preserves complete generation/current flags/projections/jobs/rules')
        check(host.get('/health')['activeLocalIngests']==0,name+' no ingest started')
    finally:host.stop();CHANGE='normal'

def main():
    candidate=(REPO/(sys.argv[1] if len(sys.argv)>1 else 'artifacts/IPTV-DVR-win-x64-rc12-data')).resolve()
    assert (candidate/'Dvr.Host.dll').is_file()
    provider=f.ThreadingHTTPServer(('127.0.0.1',0),f.Provider);provider.daemon_threads=True
    thread=threading.Thread(target=provider.serve_forever,daemon=True);thread.start()
    f.BASE='http://127.0.0.1:'+str(provider.server_port)
    try:
        with tempfile.TemporaryDirectory(prefix='dvr-verify-catalog-atomicity-',dir=SCRATCH) as directory:
            for name in ['category','episode','episode-rule','post-publication-failure','unrelated-rule']:
                root=Path(directory)/name;root.mkdir()
                try:run_case(candidate,root,name)
                except Exception as ex:check(False,name+' owned fixture runtime failure ('+type(ex).__name__+')')
                finally:
                    if f.OWNED:f.OWNED.stop()
    finally:
        if f.OWNED:f.OWNED.stop()
        provider.shutdown();provider.server_close();thread.join(timeout=5)
    check(f.COUNTS['stream']==0,'zero synthetic stream requests')
    print('RESULT failed='+str(len(failures)),flush=True)
    return 1 if failures else 0
if __name__=='__main__':sys.exit(main())
