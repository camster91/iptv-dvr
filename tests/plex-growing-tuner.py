"""Exercise the loopback tuner against a disposable real capture with Plex's own decoder."""
import importlib.util
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import urllib.error
import urllib.parse
import urllib.request
import uuid
import winreg
import xml.etree.ElementTree as ET

repo = Path(os.environ.get('DVR_FIXTURE_REPO', Path(__file__).resolve().parents[1]))
spec = importlib.util.spec_from_file_location('fixture', repo / 'tests/core-flow-live.py')
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)


def plex_decoder():
    exe = Path(os.environ['ProgramFiles']) / 'Plex/Plex Media Server/Plex Transcoder.exe'
    version = subprocess.check_output([exe, '-version'], text=True).splitlines()[0].split()[2]
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r'Software\Plex, Inc.\Plex Media Server') as key:
        try:
            root = Path(winreg.QueryValueEx(key, 'LocalAppDataPath')[0])
        except FileNotFoundError:
            root = Path(os.environ['LOCALAPPDATA'])
    codecs = root / 'Plex Media Server/Codecs' / (version + '-windows-x86_64')
    assert (codecs / 'h264_decoder.dll').is_file(), 'Plex H.264 codec unavailable'
    directory = '\\\\?\\' + str(codecs) + '\\'
    escaped = directory.replace('\\', '\\\\').replace(':', '\\:').replace(' ', '\\ ')
    return exe, dict(os.environ, FFMPEG_EXTERNAL_LIBS=escaped)


def read(url, headers=None):
    return urllib.request.urlopen(urllib.request.Request(url, headers=headers or {}), timeout=10)


def denied(url, status, headers=None):
    try:
        with read(url, headers):
            raise AssertionError('unexpectedly accepted')
    except urllib.error.HTTPError as e:
        assert e.code == status, (url, e.code)


def verify_switch(host,stream,rid,opens,peak,primary,alternate,decoder,env,root,mode,baseline):
    # Give Plex its actual upstream HTTP response progressively while preserving those
    # exact bytes for independent per-track timestamp checks.
    captured=root/'received.ts'
    md5=root/'plex.md5'
    args=[decoder,'-v','error','-codec:v','h264','-i','pipe:0','-map','0:v:0','-fps_mode','passthrough',
          '-f','framemd5',str(md5)]
    with subprocess.Popen(args,stdin=subprocess.PIPE,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE,env=env) as plex:
        try:
            with urllib.request.urlopen(stream+'?duration=31',timeout=35) as response, captured.open('wb') as saved:
                while chunk:=response.read1(65536):
                    saved.write(chunk);plex.stdin.write(chunk)
        finally:
            plex.stdin.close()
            if plex.wait(timeout=12): raise AssertionError(plex.stderr.read(250))
    assert opens[0]=='/stream' and opens[-1]=='/alternate' and opens.count('/alternate')==1 and max(peak)==1, (opens,peak)
    rows=host.rows('SELECT DISTINCT epoch FROM recording_segments WHERE recording_id=? ORDER BY epoch',(rid,))
    assert len(rows)==2, rows
    def hashes(path):
        result=subprocess.check_output([decoder,'-codec:v','h264','-v','error','-i',path,'-map','0:v:0','-fps_mode','passthrough',
                                        '-f','framemd5','pipe:1'],text=True,env=env)
        return [r.split(',')[-1].strip() for r in result.splitlines() if re.match(r'^\s*0,',r)]
    actual=[r.split(',')[-1].strip() for r in md5.read_text().splitlines() if re.match(r'^\s*0,',r)]
    primary_hashes=hashes(primary); alternate_hashes=hashes(alternate)
    alternate_set=set(alternate_hashes)
    split=next((i for i,h in enumerate(actual) if h in alternate_set),len(actual))
    # A transport loss can leave the primary source's final access unit incomplete.
    # Validate every delivered frame against the verified recording segments, including
    # what both decoders actually received at that cut, and independently recognize both sources.
    def epoch_file(epoch):
        path=root/f'epoch-{epoch}.ts'
        with path.open('wb') as output:
            for part in host.rows('SELECT relative_path FROM recording_segments WHERE recording_id=? AND epoch=? ORDER BY ordinal',(rid,epoch)):
                output.write((host.media/part['relative_path']).read_bytes())
        return path
    reference_a=hashes(epoch_file(rows[0]['epoch']))
    assert split>=25 and actual[:split]==reference_a and actual[:split-1]==primary_hashes[:split-1], (
        'primary',split,len(actual),len(reference_a),next((i for i,(a,b) in enumerate(zip(actual,reference_a)) if a!=b),None))
    if baseline or mode in ('incompatible','damaged'):
        assert split==len(actual), 'unexpected alternate pictures'
        # The alternate stays independently tunable as the current epoch.
        retune=subprocess.run([decoder,'-v','error','-codec:v','h264','-i',stream+'?duration=12',
            '-map','0:v:0','-frames:v','15','-f','framemd5','pipe:1'],env=env,text=True,capture_output=True,timeout=18)
        retuned=[r.split(',')[-1].strip() for r in retune.stdout.splitlines() if re.match(r'^\s*0,',r)]
        assert retune.returncode==0 and retuned==alternate_hashes[:15], ('retune',len(retuned),retune.returncode)
    else:
        delivered=actual[split:]
        reference_b=hashes(epoch_file(rows[1]['epoch']))
        assert len(delivered)>=25 and delivered==reference_b[:len(delivered)]==alternate_hashes[:len(delivered)], (
            'alternate frames',split,len(actual),next((i for i,(a,b) in enumerate(zip(delivered,reference_b)) if a!=b),None))
        packets=json.loads(subprocess.check_output([fixture.FP,'-v','error','-show_entries',
            'packet=stream_index,dts,duration','-of','json',captured]))['packets']
        for index,nominal in [(0,3600),(1,1920)]:
            stamps=[int(p['dts']) for p in packets if p['stream_index']==index]
            deltas=[b-a for a,b in zip(stamps,stamps[1:])]
            assert min(deltas)>0 and max(deltas)<nominal*3,(index,min(deltas),max(deltas))
        # Verify the two tones in *decoded* audio on opposite sides of the cut.
        from array import array
        pcm=subprocess.check_output([fixture.FF,'-v','error','-i',captured,'-map','0:a:0','-ac','1','-ar','48000','-f','s16le','pipe:1'])
        samples=array('h');samples.frombytes(pcm)
        def frequency(start):
            usable=samples[start:start+24000];assert len(usable)==24000
            return sum(a<=0<b for a,b in zip(usable,usable[1:]))*2
        assert abs(frequency(24000)-660)<12 and abs(frequency(int((split/25+.4)*48000))-990)<12
    print(json.dumps({'mode':mode,'baseline':baseline,'primaryFrames':split,'alternateFramesOnSameConnection':len(actual)-split,
                      'upstreamRequests':opens,'peakUpstreams':max(peak),'decoder':'installed Plex Transcoder'}))


def run(artifact, root, switch=None, baseline=False):
    decoder, decoder_env = plex_decoder()
    sample = root / 'source.ts'
    subprocess.run([fixture.FF, '-v','error','-f','lavfi','-i','testsrc2=size=320x180:rate=25',
                    '-f','lavfi','-i','sine=frequency=660:sample_rate=48000','-t','14' if switch and switch!='damaged' else '50',
                    '-c:v','libx264','-preset','ultrafast','-g','25','-c:a','aac','-muxrate','1600k',
                    '-f','mpegts',sample],check=True,timeout=40)
    alternate = root / 'alternate.ts'
    if switch:
        subprocess.run([fixture.FF,'-v','error','-f','lavfi','-i',
            'testsrc2=size='+('426x240' if switch=='incompatible' else '320x180')+':rate=25,hue=h=90',
            '-f','lavfi','-i','sine=frequency=990:sample_rate=48000','-t','32','-c:v','libx264','-preset','ultrafast',
            '-g','25','-c:a','aac','-muxrate','1600k','-f','mpegts',alternate],check=True,timeout=30)
    tuner = fixture.port()
    origin = f'http://127.0.0.1:{tuner}'
    env = fixture.child_env()
    env['Dvr__PlexTunerPort'] = str(tuner)
    env['Dvr__PlexShowLiveGuideLink'] = 'true'
    if switch: env['Dvr__AutomaticFeedFallback']='true'
    host = fixture.Host(artifact, root, env)
    requests = []
    owners=set(); peak=[]; guard=threading.Lock()
    stopped = threading.Event()
    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *_): pass
        def do_GET(self):
            if self.path in ('/stream','/alternate'):
                with guard:
                    requests.append(self.path)
                    owners.add(id(self));peak.append(len(owners))
                if switch and self.path=='/stream' and requests.count('/stream')>1:
                    self.send_response(503);self.send_header('Content-Length','0');self.end_headers()
                    with guard: owners.discard(id(self))
                    return
                self.send_response(200); self.send_header('Content-Type','video/mp2t'); self.end_headers()
                try:
                    with (alternate if self.path=='/alternate' else sample).open('rb') as source:
                        while block := source.read(188 * 100):
                            if switch=='damaged' and self.path=='/stream' and source.tell()>2_800_000: break
                            self.wfile.write(block)
                            if stopped.wait(len(block) / 200000): break
                except OSError: pass
                finally:
                    with guard: owners.discard(id(self))
                return
            now = time.time()
            stamp = lambda epoch: time.strftime('%Y%m%d%H%M%S +0000',time.gmtime(epoch))
            body = (f'#EXTM3U\n#EXTINF:-1 tvg-id="fixture",Fixture HD\n{provider_origin}/stream\n' + (f'#EXTINF:-1 tvg-id="fixture",Fixture SD\n{provider_origin}/alternate\n' if switch else '')
                    if self.path == '/playlist' else f'<tv><channel id="fixture"><display-name>Fixture</display-name></channel>'
                    f'<programme channel="fixture" start="{stamp(now-5)}" stop="{stamp(now+70)}"><title>Growing sample</title></programme></tv>').encode()
            self.send_response(200); self.send_header('Content-Length',str(len(body))); self.end_headers(); self.wfile.write(body)
    with ThreadingHTTPServer(('127.0.0.1',0),Provider) as server:
        provider_origin = f'http://127.0.0.1:{server.server_port}'
        threading.Thread(target=server.serve_forever,daemon=True).start()
        try:
            host.start()
            discovery = json.load(read(origin+'/discover.json'))
            assert discovery['BaseURL'] == origin and discovery['TunerCount'] == 1  # one connection allowed in this fixture
            channel = json.load(read(discovery['LineupURL']))[0]
            assert channel['GuideNumber'] == '1'
            stream = channel['URL']
            denied(stream,503)
            denied(origin+'/discover.json',403,{'X-Forwarded-Host':'example.invalid'})
            denied(origin+'/api/v1/setup',404)
            assert not requests
            host.token = host.request('GET','/csrf')['csrfToken']
            account = {'username':'fixture-user','password':secrets.token_urlsafe(32)}
            host.request('POST','/setup',{**account,'bootstrapCapability':(host.state/'setup-capability.txt').read_text().strip()})
            host.request('POST','/session',account)
            source = host.request('POST','/sources',{'name':'Plex fixture','playlistUrl':provider_origin+'/playlist','epgUrl':provider_origin+'/guide','enabled':True})
            host.request('POST',f"/sources/{source['id']}/imports")
            host.request('PATCH','/settings',{'freeSpaceReserveBytes':1024**3,'quotaBytes':3*1024**3,'approveStorageRoot':True,'approveStoragePolicy':True,'expectedStorageRoot':str(host.media)})
            selection = {'airingId':host.rows('SELECT id FROM guide_airings WHERE current=1')[0]['id'],
                         'feedId':next(row['id'] for row in host.request('GET','/channels')['items'] if row['name']=='Fixture HD'),'activateFeed':True,
                         'prePaddingSeconds':0,'postPaddingSeconds':0,'acknowledgeLateStart':True,'acknowledgeUnverifiedCompatibility':True}
            query = urllib.parse.urlencode({k:str(v).lower() if isinstance(v,bool) else v for k,v in selection.items()})
            review = host.request('GET','/recording-readiness?'+query)
            assert not review['blockers'], review['blockers']
            receipt = host.request('POST','/recording-intents',{**selection,'expectedSettingsVersion':review['settingsVersion'],
                                   'expectedCatalogueVersion':review['catalogueVersion'],'clientIntentKey':str(uuid.uuid4())})
            rid = receipt['recordingId']
            assert ET.parse(read(origin+'/guide.xml')).find('.//programme/title').text == 'Growing sample'
            count = lambda: host.rows('SELECT COUNT(*) n FROM recording_segments WHERE recording_id=?',(rid,))[0]['n']
            deadline = time.monotonic()+25
            while not count() and time.monotonic()<deadline: time.sleep(.2)
            first = count()
            assert first > 0
            if not baseline:
                assert host.request('GET',f'/recordings/{rid}/plex-live')['guideUrl']=='https://app.plex.tv/desktop/#!/live-tv'
            if switch:
                verify_switch(host,stream,rid,requests,peak,sample,alternate,decoder,decoder_env,root,switch,baseline)
                return
            with read(stream+'?duration=15') as viewer:
                denied(stream,503)
                assert viewer.read(188)[0] == 0x47
            # Closing the competing reader releases its slot at the next write.
            deadline=time.monotonic()+10
            while time.monotonic()<deadline:
                time.sleep(.25)
                try:
                    # A zero duration is rejected only after acquiring the tuner.
                    denied(stream+'?duration=0',400)
                    break
                except AssertionError: pass
            before = count()
            # Ask for footage beyond the current sealed edge to prove this same HTTP response grows.
            available = host.rows('SELECT sum(duration_seconds) s FROM recording_segments WHERE recording_id=?',(rid,))[0]['s']
            frames = int((available+5)*25)
            result = subprocess.run([decoder,'-v','error','-codec:v','h264','-i',stream,'-map','0:v:0','-frames:v',str(frames),
                                     '-f','framemd5','pipe:1'],env=decoder_env,text=True,capture_output=True,timeout=35)
            assert result.returncode==0, result.stderr[:350]
            hashes=[line for line in result.stdout.splitlines() if re.match(r'^\s*0,',line)]
            assert len(hashes)==frames and count()>before, (len(hashes),frames,count(),before,
                host.rows('SELECT epoch,ordinal,duration_seconds FROM recording_segments WHERE recording_id=?',(rid,)),
                host.rows('SELECT state,reason FROM jobs WHERE recording_id=?',(rid,)),result.stderr[:350])
            assert host.rows('SELECT state FROM jobs WHERE recording_id=?',(rid,))[0]['state']=='recording'
            assert len(requests)==1
            def review(reason):
                if reason=='known-provider-slate':
                    with closing(sqlite3.connect(host.db)) as con, con:
                        con.execute("INSERT OR REPLACE INTO recording_content_reviews(recording_id,reason) VALUES(?,?)",(rid,reason))
                else:
                    assert host.request('POST',f'/recordings/{rid}/content-review/{reason}')['reason']==reason
            deadline=time.monotonic()+8
            while True:
                try:
                    active=read(stream)
                    break
                except urllib.error.HTTPError as error:
                    assert error.code==503 and error.headers.get('X-HDHomeRun-Error')=='805 All Tuners In Use' and time.monotonic()<deadline
                    time.sleep(.2)
            with active:
                assert active.read(188)[0]==0x47
                review('wrong-programme')
                start=time.monotonic()
                try: active.read()
                except (http.client.IncompleteRead,ConnectionResetError): pass
                assert time.monotonic()-start<4, 'reported stream did not terminate promptly'
            assert host.request('GET',f'/recordings/{rid}/content-review/feed')['channel']['id']==selection['feedId']
            assert host.request('GET',f'/recordings/{rid}/plex-live')['guideUrl'] is None
            assert ET.parse(read(origin+'/guide.xml')).find('.//programme') is None
            assert host.rows('SELECT state FROM jobs WHERE recording_id=?',(rid,))[0]['state']=='recording'
            for reason in ('wrong-programme','known-provider-slate'):
                review(reason)
                deadline = time.monotonic()+10
                while True:
                    try:
                        with read(stream): pass
                        raise AssertionError('content review accepted')
                    except urllib.error.HTTPError as error:
                        assert error.code==503
                        code=error.headers.get('X-HDHomeRun-Error')
                        if code=='807 No Video Data': break
                        assert code=='805 All Tuners In Use' and time.monotonic()<deadline, code
                    time.sleep(.25)
            review('reviewed-ok')
            assert ET.parse(read(origin+'/guide.xml')).find('.//programme/title').text=='Growing sample'
            with read(stream) as resumed:
                assert resumed.read(188)[0] == 0x47
            print(json.dumps({'decodedBy':'installed Plex Transcoder','decodedVideoFrames':frames,'sealedBefore':before,
                              'sealedAfter':count(),'providerConnections':len(requests),'jobStillRecording':True,'heldForBothReviewReasons':True,'pairedWithPlex':False}))
        finally:
            stopped.set(); fixture.stop(host.p)
            for log in host.logs: log.close()
            server.shutdown()

if __name__=='__main__':
    with tempfile.TemporaryDirectory(prefix='plex-dvr-tuner-',dir=fixture.SCRATCH) as tmp:
        mode='damaged' if '--damaged' in sys.argv else 'incompatible' if '--incompatible' in sys.argv else 'compatible' if '--switch' in sys.argv else None
        run(Path(sys.argv[1]).resolve(), Path(tmp).resolve(), mode, '--baseline' in sys.argv)
