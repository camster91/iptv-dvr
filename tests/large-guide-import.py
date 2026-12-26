"""Regression for bounded streaming imports of XMLTV guides larger than 64 MiB.
Uses a local synthetic provider, throwaway state and synthetic credentials only.
"""
from pathlib import Path
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
import datetime,http.cookiejar,json,os,secrets,socket,subprocess,sys,tempfile,threading,time,urllib.request,urllib.error
REPO=Path(__file__).resolve().parents[1];SCRATCH=Path(os.environ.get('DVR_TEST_SCRATCH') or tempfile.gettempdir()).resolve()
artifact=(REPO/(sys.argv[1] if len(sys.argv)>1 else 'artifacts/IPTV-DVR-win-x64-rc9')).resolve()
BLOCK=b' '*65536;PADDING_BLOCKS=1056
now=datetime.datetime.now(datetime.timezone.utc)+datetime.timedelta(hours=1)
fmt=lambda d:d.strftime('%Y%m%d%H%M%S +0000')
programmes=(''.join(f'<programme channel="{ch}" start="{fmt(now)}" stop="{fmt(now+datetime.timedelta(hours=1))}"><title>{title}</title></programme>' for ch,title in [('other','Ignore'),('fixture.news','First'),('fixture.news','Second')])).encode()
requests={}
class Provider(BaseHTTPRequestHandler):
 def log_message(self,format: str,*args: object)->None:pass
 def do_GET(self):
  name=self.path.split('?')[0];requests[name]=requests.get(name,0)+1
  try:
   if name=='/playlist.m3u':
    body=b'#EXTM3U\n#EXTINF:-1 tvg-id="fixture.news",Fixture news\nhttps://synthetic.invalid/never-open.ts\n';self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body);return
   if name=='/bulk.m3u':
    lines=['#EXTM3U']
    for i in range(16000):lines.extend([f'#EXTINF:-1 tvg-id="{("fixture.news" if i==0 else "unused."+str(i))}",Fixture {i}',f'https://synthetic.invalid/never-open-{i}.ts'])
    body=('\n'.join(lines)+'\n').encode();self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body);return
   if name=='/small.xml':
    body=b'<tv>'+programmes+b'</tv>';self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body);return
   if name in ['/declared.xml','/undeclared.xml']:
    self.send_response(200);self.send_header('Content-Type','application/xml')
    if name=='/declared.xml':self.send_header('Content-Length',str(len(b'<tv>')+len(BLOCK)*PADDING_BLOCKS+len(programmes)+len(b'</tv>')))
    self.end_headers();self.wfile.write(b'<tv>')
    for _ in range(PADDING_BLOCKS):self.wfile.write(BLOCK)
    self.wfile.write(programmes);self.wfile.write(b'</tv>');return
   self.send_error(404)
  except (BrokenPipeError,ConnectionResetError):pass
provider=ThreadingHTTPServer(('127.0.0.1',0),Provider);thread=threading.Thread(target=provider.serve_forever,daemon=True);thread.start()
proc=None
try:
 with tempfile.TemporaryDirectory(prefix='dvr-verify-large-guide-',dir=SCRATCH) as d:
  root=Path(d)
  with socket.socket() as s:s.bind(('127.0.0.1',0));port=s.getsockname()[1]
  origin=f'http://127.0.0.1:{port}';base=f'http://127.0.0.1:{provider.server_port}'
  env=dict(os.environ)
  for k in list(env):
   if k.lower().startswith(('dvr_','dvr__')):env.pop(k,None)
  env.update({'DVR_STATE_ROOT':str(root/'state'),'DVR_MEDIA_ROOT':str(root/'media'),'Dvr__ListenUrl':origin,'Dvr__PublicOrigin':'','DVR_ALLOW_SYNTHETIC_LOOPBACK':'true','ASPNETCORE_ENVIRONMENT':'Production'})
  with(root/'host.log').open('wb') as log:
   proc=subprocess.Popen([os.environ.get('DVR_FIXTURE_DOTNET') or str(REPO/'.tools/dotnet/dotnet.exe'),str(artifact/'Dvr.Host.dll')],cwd=artifact,env=env,stdin=subprocess.DEVNULL,stdout=log,stderr=subprocess.STDOUT)
   try:
    opener=urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    def get(path):return json.load(opener.open(origin+path,timeout=10))
    deadline=time.monotonic()+30
    while time.monotonic()<deadline:
     if proc.poll() is not None:raise RuntimeError('Isolated host exited')
     try:get('/api/v1/setup');break
     except Exception:time.sleep(.1)
    else:raise RuntimeError('Host readiness timeout')
    token=get('/api/v1/csrf')['csrfToken']
    def post(path,payload=None):
     req=urllib.request.Request(origin+path,data=json.dumps(payload).encode() if payload is not None else b'',headers={'Origin':origin,'X-DVR-CSRF':token,'Content-Type':'application/json'})
     try:
      with opener.open(req,timeout=120) as r:return r.status,json.load(r)
     except urllib.error.HTTPError as e:return e.code,json.load(e)
    username='fixture-admin';password=secrets.token_urlsafe(24)
    assert post('/api/v1/setup',{'username':username,'password':password,'bootstrapCapability':(root/'state/setup-capability.txt').read_text().strip()})[0]==201
    assert post('/api/v1/session',{'username':username,'password':password})[0]==200
    for endpoint in ['/declared.xml','/undeclared.xml']:
     status,source=post('/api/v1/sources',{'id':None,'name':'large guide fixture','playlistUrl':base+'/playlist.m3u','epgUrl':base+endpoint,'enabled':True,'clearPlaylist':False,'clearEpg':False});assert status==201
     status,result=post('/api/v1/sources/'+source['id']+'/imports')
     assert status==200,f'{endpoint}: expected successful >64 MiB import; got HTTP {status}, code={result.get("code")}'
     assert result['candidateChannels']==1 and result['parsedProgrammes']==2,(endpoint,result)
     print('PASS large-guide streaming:',endpoint,'selected programme count=2; unrelated programme excluded',flush=True)
    assert sum(requests.values())==4,requests
    assert len(get('/api/v1/channels')['items'])==2
    # Real HTTP assertions use only this isolated synthetic catalogue and session.
    def guide_request(query):
     try:
      with opener.open(origin+'/api/v1/guide'+query,timeout=10) as r:return r.status,json.load(r)
     except urllib.error.HTTPError as e:return e.code,json.load(e)
    catalogue=get('/api/v1/channels')['items']
    # New channels start switched on. The rest checks what a switched-off channel shows.
    assert all(c['enabled'] for c in catalogue)
    for channel in catalogue:
     req=urllib.request.Request(origin+'/api/v1/channels/'+channel['id'],method='PATCH',data=json.dumps({'enabled':False}).encode(),headers={'Origin':origin,'X-DVR-CSRF':token,'Content-Type':'application/json'})
     with opener.open(req,timeout=10) as r:assert r.status==200
    catalogue=get('/api/v1/channels')['items']
    assert all(not c['enabled'] for c in catalogue)
    jobs_before=get('/api/v1/jobs')['items']
    assert jobs_before==[]
    status,default=guide_request('');assert status==200 and default['programmes']==[]
    status,preview=guide_request('?includeDisabled=true');assert status==200
    assert preview['importedChannelCount']==2 and preview['enabledChannelCount']==0
    assert len(preview['programmes'])==4
    assert all(p['channel_enabled']==0 for p in preview['programmes'])
    assert all(not any(k in p for k in ('stream_ref','stream_url','playlist_ref','epg_ref')) for p in preview['programmes'])
    ordered=sorted(preview['programmes'],key=lambda p:(p['start_ms'],p['id']))
    assert preview['programmes']==ordered
    status,first=guide_request('?includeDisabled=true&limit=1&offset=0')
    assert status==200 and first['programmes']==ordered[:1] and first['hasMore'] is True and first['nextOffset']==1
    status,second=guide_request('?includeDisabled=true&limit=1&offset=1')
    assert status==200 and second['programmes']==ordered[1:2]
    status,last=guide_request('?includeDisabled=true&limit=1&offset=3')
    assert status==200 and last['programmes']==ordered[3:] and last['hasMore'] is False and last['nextOffset'] is None
    status,beyond=guide_request('?includeDisabled=true&limit=200&offset=4')
    assert status==200 and beyond['programmes']==[] and beyond['hasMore'] is False and beyond['nextOffset'] is None
    from urllib.parse import urlencode
    for term,count in [('fIrSt',2),('FIXTURE NEWS',4),("' OR 1=1 --",0),('x'*120,0)]:
     status,found=guide_request('?'+urlencode({'includeDisabled':'true','search':term,'limit':200,'offset':0}))
     assert status==200 and len(found['programmes'])==count
    import re
    for query in ['limit=0','limit=201','limit=-1','limit=abc','limit=1.5','offset=-1','offset=abc','offset=1.5','offset=999999999999999999999999999999',urlencode({'search':'x'*121})]:
     status,error=guide_request('?includeDisabled=true&'+query)
     assert status==422,'Guide bounds must return HTTP 422'
     assert isinstance(error.get('code'),str) and re.fullmatch(r'[a-z][a-z0-9-]{0,79}',error['code']),'Guide bounds need a finite safe code'
    start_ms=int(now.timestamp()*1000)
    status,error=guide_request('?'+urlencode({'fromUtcMs':start_ms,'toUtcMs':start_ms+7*86400000+1}))
    assert status==422 and error['code']=='guide-window-invalid'
    status,error=post('/api/v1/schedules',{'programmeId':ordered[0]['id'],'prePaddingSeconds':60,'postPaddingSeconds':120})
    assert status==409 and error['code']=='programme-channel-unavailable'
    assert get('/api/v1/jobs')['items']==jobs_before
    chosen=next(c for c in catalogue if c['id']==ordered[0]['channel_id'])
    req=urllib.request.Request(origin+'/api/v1/channels/'+chosen['id'],method='PATCH',data=json.dumps({'enabled':True}).encode(),headers={'Origin':origin,'X-DVR-CSRF':token,'Content-Type':'application/json'})
    with opener.open(req,timeout=10) as r:assert r.status==200;json.load(r)
    after=get('/api/v1/channels')['items']
    for original in catalogue:
     updated=next(c for c in after if c['id']==original['id'])
     for key in ('guide_key','suggested_guide_key','guide_override_state'):assert updated[key]==original[key]
     assert bool(updated['enabled'])==(original['id']==chosen['id'])
    assert get('/api/v1/jobs')['items']==jobs_before
    status,enabled=guide_request('');assert status==200
    assert enabled['enabledChannelCount']==1 and enabled['importedChannelCount']==2
    assert {p['id'] for p in enabled['programmes']}=={p['id'] for p in ordered if p['channel_id']==chosen['id']}
    assert all(p['channel_enabled']==1 for p in enabled['programmes'])
    assert sum(requests.values())==4,requests
    print('PASS guide preview, bounded paging/search, disabled scheduling refusal and mapping-preserving explicit enable; no automatic schedule or streams',flush=True)
    status,source=post('/api/v1/sources',{'id':None,'name':'bulk catalogue fixture','playlistUrl':base+'/bulk.m3u','epgUrl':base+'/small.xml','enabled':True,'clearPlaylist':False,'clearEpg':False});assert status==201
    started=time.monotonic();status,result=post('/api/v1/sources/'+source['id']+'/imports');elapsed=time.monotonic()-started
    assert status==200 and result['candidateChannels']==16000,(status,result)
    assert elapsed<60,'Bulk encrypted catalogue import exceeds 60-second verification budget'
    assert len(get('/api/v1/channels')['items'])==16002
    assert sum(requests.values())==6,requests
    print('PASS 16000-channel encrypted catalogue import; elapsed_seconds='+str(round(elapsed,2)),flush=True)
    assert get('/api/v1/health')['activeLocalIngests']==0
    print('PASS declared/undeclared >64 MiB imports, adjacent selected programmes, no stream requests',flush=True)
   finally:
    if proc.poll() is None:
     proc.terminate()
     try:proc.wait(timeout=8)
     except subprocess.TimeoutExpired:proc.kill();proc.wait(timeout=5)
    proc=None
 print('PASS temporary large-guide fixture removed',flush=True)
finally:
 if proc and proc.poll() is None:proc.kill();proc.wait(timeout=5)
 provider.shutdown();provider.server_close();thread.join(timeout=5)
