"""Source-SQL query-plan check on the real isolated candidate schema; not a UI test."""
from pathlib import Path
from typing import Any, cast
import importlib.util,re,secrets,sys,tempfile,threading
REPO=Path(__file__).resolve().parents[1]
spec=importlib.util.spec_from_file_location('owned_feed_fixture',REPO/'tests/feed-identity-http.py')
assert spec is not None and spec.loader is not None
module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module);f=cast(Any,module)
source=(REPO/'src/Dvr.Host/GuideCatalog.cs').read_text()
match=re.search(r'(?:ProjectionLookupSql\s*=\s*|db\.Query\()"(SELECT p\.\* FROM programmes p [^"]+)"',source)
assert match is not None,'Could not identify the actual projection-lookup SQL'
sql=match.group(1)
small=re.search(r'SmallStationProjectionSql\s*=\s*"([^"]+)"',source)
assert small, 'Small-station lookup missing'
candidate=(REPO/(sys.argv[1] if len(sys.argv)>1 else 'artifacts/IPTV-DVR-win-x64-rc12-data')).resolve()
provider=f.ThreadingHTTPServer(('127.0.0.1',0),f.Provider);provider.daemon_threads=True
thread=threading.Thread(target=provider.serve_forever,daemon=True);thread.start();f.BASE='http://127.0.0.1:'+str(provider.server_port);f.MODE='all'
try:
    with tempfile.TemporaryDirectory(prefix='dvr-verify-query-plan-',dir=f.SCRATCH) as directory:
        host=f.Host(candidate,Path(directory))
        try:
            host.start();host.authenticate('fixture-admin',secrets.token_urlsafe(24));sid=host.source();assert host.import_source(sid)[0]==200
            p=f.private(host.db,"SELECT p.start_ms,p.end_ms,p.title FROM programmes p JOIN channels c ON c.id=p.channel_id WHERE c.source_id=? AND c.guide_key='shared' LIMIT 1",(sid,))[0]
            plan=f.private(host.db,'EXPLAIN QUERY PLAN '+sql,(sid,'shared',p['start_ms'],p['end_ms'],p['title']))
            steps=[row['detail'] for row in plan]
            print('QUERY PLAN '+str(steps),flush=True)
            assert steps and re.search(r'^SEARCH p USING (?:COVERING )?INDEX programme_projection_window \(start_ms=\? AND end_ms=\? AND title=\?\)$',steps[0]),'Projection lookup must seek the complete exact window/title prefix on programme_projection_window'
            assert len(steps)==2 and re.search(r'^SEARCH c USING INDEX sqlite_autoindex_channels_1 \(id=\?\)$',steps[1]),'Projection lookup must then resolve the channel primary key, not enumerate source variants'
            args=(sid,'shared',p['start_ms'],p['end_ms'],p['title'])
            small_steps=[r['detail'] for r in f.private(host.db,'EXPLAIN QUERY PLAN '+small.group(1),args)]
            assert 'channels_catalog_guide (source_id=? AND guide_key=? AND catalog_state=?)' in small_steps[0],small_steps
            assert '(channel_id=? AND start_ms=? AND end_ms=? AND title=?)' in small_steps[1],small_steps
            original=f.private(host.db,sql,args)
            assert original and sorted(f.private(host.db,small.group(1),args),key=lambda r:r['id'])==sorted(original,key=lambda r:r['id'])
            assert f.COUNTS['stream']==0
            print('PASS exact projection rows and indexed query plans for both large and small station groups; no streams opened',flush=True)
        finally:host.stop()
finally:provider.shutdown();provider.server_close();thread.join(timeout=5)
