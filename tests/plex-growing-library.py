"""Exercise the native Plex library folder with an isolated real DVR capture on Windows."""
from contextlib import closing, contextmanager
from datetime import datetime, timedelta, timezone
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
from pathlib import Path
import secrets
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import urlencode
import uuid


def load_tuner_fixture():
    path = Path(__file__).with_name('plex-growing-tuner.py')
    spec = importlib.util.spec_from_file_location('plex_tuner_fixture', path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


tuner = load_tuner_fixture()
fixture = tuner.fixture


def wait_for(label, check, seconds=30):
    deadline = time.monotonic() + seconds
    while True:
        result = check()
        if result:
            return result
        if time.monotonic() >= deadline:
            raise AssertionError(label)
        time.sleep(.2)


def digest(path, limit=None):
    with path.open('rb') as reader:
        if limit is None:
            return hashlib.file_digest(reader, 'sha256').hexdigest()
        return hashlib.sha256(reader.read(limit)).hexdigest()


@contextmanager
def provider(sample, duration):
    opened = []
    done = threading.Event()
    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *args): pass
        def do_GET(self):
            if self.path == '/station':
                opened.append(time.monotonic())
                self.send_response(200)
                self.send_header('Content-Type', 'video/mp2t')
                self.end_headers()
                try:
                    with sample.open('rb') as source:
                        while block := source.read(188 * 50):
                            self.wfile.write(block)
                            if done.wait(len(block) / 100000):
                                break
                except OSError:
                    pass
                return
            if self.path == '/playlist':
                data = f'#EXTM3U\n#EXTINF:-1 tvg-id="studio",Studio\n{origin}/station\n'
            elif self.path == '/xml':
                now = datetime.now(timezone.utc)
                stamp = lambda d: d.strftime('%Y%m%d%H%M%S +0000')
                data = (f'<tv><channel id="studio"><display-name>Studio</display-name></channel>'
                        f'<programme channel="studio" start="{stamp(now-timedelta(seconds=15))}" '
                        f'stop="{stamp(now+timedelta(seconds=duration))}"><title>Native Library Fixture</title>'
                        '<category>Series</category><episode-num system="xmltv_ns">1.8.</episode-num></programme></tv>')
            else:
                self.send_error(404)
                return
            body = data.encode()
            self.send_response(200)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)
    server = ThreadingHTTPServer(('127.0.0.1', 0), Provider)
    server.daemon_threads = True
    origin = f'http://127.0.0.1:{server.server_port}'
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield origin, opened
    finally:
        done.set()
        server.shutdown()
        server.server_close()
        thread.join(timeout=2)


def schedule(host, origin):
    host.token = host.request('GET', '/csrf')['csrfToken']
    account = {'username': 'native-library-fixture', 'password': secrets.token_urlsafe(32)}
    setup = (host.state/'setup-capability.txt').read_text().strip()
    host.request('POST', '/setup', {**account, 'bootstrapCapability': setup})
    host.request('POST', '/session', account)
    source = host.request('POST', '/sources', {'name':'Studio', 'playlistUrl':origin+'/playlist',
                                               'epgUrl':origin+'/xml', 'enabled':True})
    host.request('POST', f"/sources/{source['id']}/imports")
    policy = {'freeSpaceReserveBytes':2**20, 'quotaBytes':2**30, 'approveStorageRoot':True,
              'approveStoragePolicy':True, 'expectedStorageRoot':str(host.media)}
    host.request('PATCH', '/settings', policy)
    selection={'airingId':host.rows('SELECT id FROM guide_airings WHERE current=1')[0]['id'],
               'feedId':host.request('GET','/channels')['items'][0]['id'], 'activateFeed':True,
               'prePaddingSeconds':0, 'postPaddingSeconds':0, 'acknowledgeLateStart':True,
               'acknowledgeUnverifiedCompatibility':True}
    query=urlencode({k:str(v).lower() if isinstance(v,bool) else v for k,v in selection.items()})
    review=host.request('GET','/recording-readiness?'+query)
    assert not review['blockers'],review['blockers']
    receipt=host.request('POST','/recording-intents',{**selection,'clientIntentKey':str(uuid.uuid4()),
                 'expectedSettingsVersion':review['settingsVersion'], 'expectedCatalogueVersion':review['catalogueVersion']})
    return receipt['recordingId']


def probe_duration(path):
    info = subprocess.check_output([fixture.FP, '-v','error','-show_entries',
                                    'format=duration:stream=codec_name', '-of','json', path],timeout=8)
    meta=json.loads(info)
    assert {s['codec_name'] for s in meta['streams']} >= {'h264','aac'}, meta
    return float(meta['format']['duration'])


def decode(path, seek, decoder, env):
    probe=subprocess.run([decoder,'-v','error','-codec:v','h264','-ss',str(seek),'-i',path,
                          '-map','0:v:0','-frames:v','12','-f','framemd5','pipe:1'],
                         text=True, capture_output=True, env=env, timeout=12)
    probe.check_returncode()
    frames = [line for line in probe.stdout.splitlines() if line.startswith('0,')]
    assert len(frames)==12, ('installed Plex decoder frame count', len(frames), seek)
    audio = subprocess.check_output([fixture.FF,'-v','error','-ss',str(seek),'-i',path,'-map',
                                     '0:a:0','-t','0.4','-ar','8000','-ac','1','-f','s16le','pipe:1'],
                                    timeout=10)
    assert len(audio)>=5400 and len(set(audio))>=8, 'expected decoded tone'


def run(candidate, root, mode, sample, decoder, decoder_env):
    library = root/'Plex Library'
    library.mkdir()
    env=fixture.child_env()
    env.update(Dvr__PlexExportRoot=str(library), Dvr__PlexExportQuotaBytes=str(2**30),
               Dvr__ComskipPath='', DVR_TEST_FAKE_SECRET_STORE='true', DVR_TEST_SKIP_ACL='true')
    host=fixture.Host(candidate,root,env)
    expected_title='Native Library Fixture'
    # A completed job should publish a separate finished MKV. Long-running
    # recovery cases leave enough time to examine the live copy after a restart.
    duration=42 if mode in ('finish','remove') else 120
    with provider(sample,duration) as (origin,connections):
        try:
            host.start()
            rid=schedule(host,origin)
            status=lambda: host.rows('SELECT status FROM recordings WHERE id=?',(rid,))[0]['status']
            sealed=lambda: host.rows('SELECT relative_path,epoch,ordinal,byte_length FROM recording_segments WHERE recording_id=? ORDER BY epoch,ordinal',(rid,))
            current=lambda: sorted(library.rglob('*.ts'))
            wait_for('first sealed DVR segment',sealed)
            preview=wait_for('no growing TS appeared in the dedicated library',lambda: next((p for p in current() if p.stat().st_size>0),None),35)
            assert len(current())==1 and expected_title in preview.stem and 'S02E09' in preview.stem and 'Recording' in preview.stem,preview.name
            assert status()=='growing'
            initial_bytes=preview.stat().st_size
            original_prefix=digest(preview,initial_bytes)
            first_duration=probe_duration(preview)
            decode(preview,.2,decoder,decoder_env)
            with preview.open('rb') as open_reader:
                open_reader.seek(initial_bytes)
                wait_for('growing library copy did not append',lambda: preview.stat().st_size>initial_bytes+188)
                packet=open_reader.read(188)
                assert len(packet)==188 and packet[0]==0x47, 'reader could not follow the same growing file'
            assert digest(preview,initial_bytes)==original_prefix
            assert len(connections)==1, 'projection opened an extra upstream'
            assert status()=='growing'
            print(f'{mode}: live library file appeared and grew; both tracks decode',flush=True)
            witness=sealed()[0]
            original=fixture.beneath(host.media/witness['relative_path'],host.media)
            original_digest=digest(original)
            def verify_sealed_prefix(limit):
                h=hashlib.sha256()
                remaining=limit
                for row in sealed():
                    if remaining==0:
                        break
                    segment=fixture.beneath(host.media/row['relative_path'],host.media)
                    assert segment.stat().st_size==row['byte_length']
                    with segment.open('rb') as media:
                        data=media.read(min(remaining,row['byte_length']))
                    h.update(data)
                    remaining-=len(data)
                assert remaining==0 and h.hexdigest()==digest(preview,limit), 'live projection differs from sealed DVR media'
            verify_sealed_prefix(preview.stat().st_size)
            if mode=='follow':
                edge=probe_duration(preview)
                frame_count=int((edge+5)*25)
                # The installed Plex reader opens the file once, at real-time speed,
                # while the same local capture keeps appending behind it.
                result=subprocess.run([decoder,'-v','error','-re','-codec:v','h264','-i',preview,
                          '-map','0:v:0','-frames:v',str(frame_count),'-f','framemd5','pipe:1'],
                         text=True,capture_output=True,env=decoder_env,timeout=edge+22)
                result.check_returncode()
                count=sum(line.startswith('0,') for line in result.stdout.splitlines())
                assert count==frame_count,('Plex file reader stopped at the old live edge',edge,count,frame_count)
                assert status()=='growing'
                print(f'Plex Transcoder decoded {count} frames on one file open; initial playable duration {edge:.2f}s',flush=True)
            elif mode=='restart':
                fixture.stop(host.p)
                before=preview.stat().st_size
                prefix=digest(preview,before)
                # Simulate death after flushing one TS packet, before the cursor commits.
                with closing(sqlite3.connect(host.db)) as db,db:
                    saved=db.execute('SELECT bytes,segment_offset FROM plex_growing_exports WHERE recording_id=?',(rid,)).fetchone()
                    assert saved[0]==before and saved[1]>=188
                    db.execute('UPDATE plex_growing_exports SET bytes=bytes-188,segment_offset=segment_offset-188 WHERE recording_id=?',(rid,))

                host.start()
                first_epoch=witness['epoch']
                wait_for('recorder did not seal the post-restart epoch',
                         lambda:any(s['epoch']!=first_epoch for s in sealed()),45)
                # New FFmpeg epochs may change codecs or reset timestamps. Until
                # the final export the library keeps only its known-playable prefix.
                time.sleep(4)
                initial_epoch_bytes=sum(r['byte_length'] for r in sealed() if r['epoch']==first_epoch)
                assert before<=preview.stat().st_size<=initial_epoch_bytes and digest(preview,before)==prefix
                cursor=host.rows('SELECT bytes FROM plex_growing_exports WHERE recording_id=?',(rid,))[0]
                assert cursor['bytes']==preview.stat().st_size
                assert len(current())==1
                verify_sealed_prefix(preview.stat().st_size)
                decode(preview,first_duration/2,decoder,decoder_env)
            elif mode in ('wrong-programme','known-provider-slate'):
                if mode=='wrong-programme':
                    host.request('POST',f'/recordings/{rid}/content-review/wrong-programme')
                else:
                    with closing(sqlite3.connect(host.db)) as db,db:
                        db.execute('INSERT OR REPLACE INTO recording_content_reviews(recording_id,reason) VALUES(?,?)',(rid,mode))
                wait_for('held copy remained in Plex library',lambda: not preview.exists(),25)
                assert original.is_file() and digest(original)==original_digest
                fixture.stop(host.p)
                host.start()
                wait_for('DVR capture did not resume after hold',lambda:len(sealed())>3,25)
                time.sleep(4)
                assert not current() and not list(library.rglob('*.mkv'))
            elif mode=='malformed':
                fixture.stop(host.p)
                sentinel=root/'outside (Recording).ts'
                preview.rename(sentinel)
                before=digest(sentinel)
                # Even the correct inode must never authorize escaping the Plex folder.
                with closing(sqlite3.connect(host.db)) as db,db:
                    db.execute('UPDATE plex_growing_exports SET filename=? WHERE recording_id=?',('../'+sentinel.name,rid))
                    db.execute('INSERT OR REPLACE INTO recording_content_reviews(recording_id,reason) VALUES(?,?)',(rid,'wrong-programme'))
                host.start()
                time.sleep(6)
                assert sentinel.is_file() and digest(sentinel)==before and not current()
                assert digest(original)==original_digest
            elif mode=='foreign':
                foreign=b'Plex user owns this file. Preserve it.'
                preview.rename(root/'detached-live.ts')
                preview.write_bytes(foreign)
                host.request('POST',f'/recordings/{rid}/content-review/wrong-programme')
                fixture.stop(host.p)
                host.start()
                time.sleep(8)
                assert preview.read_bytes()==foreign and current()==[preview]
                assert digest(original)==original_digest
            else:
                if mode=='remove':
                    preview.unlink()
                    # The normal export may still arrive when the capture finishes.
                    wait_for('recorder failed to seal further footage',lambda:len(sealed())>witness['ordinal']+3)
                    time.sleep(4)
                    assert not preview.exists()
                finished=wait_for('finished MKV not delivered',lambda:next(iter(library.rglob('*.mkv')),None),100)
                wait_for('owned preview not retired on completion',lambda:not current(),30)
                assert 'S02E09' in finished.stem and expected_title in finished.stem and 'Recording' not in finished.stem,finished.name
                row=host.rows('SELECT published_path FROM recordings WHERE id=?',(rid,))[0]
                owned_original=fixture.beneath(host.media/row['published_path'],host.media)
                assert owned_original.is_file() and finished.stat().st_size==owned_original.stat().st_size
                assert digest(finished)==digest(owned_original)
                decode(finished,2,decoder,decoder_env)
                finished.unlink()
                fixture.stop(host.p)
                host.start()
                time.sleep(4)
                assert not current() and not list(library.rglob('*.mkv')) and owned_original.is_file()
            print(f'PASS {mode}',flush=True)
        except Exception:
            if host.logs:
                host.logs[-1].flush()
                print((root/f'host-{len(host.logs)-1}.log').read_text(errors='replace')[-1400:])
            raise
        finally:
            fixture.stop(host.p)
            for log in host.logs:log.close()


if __name__=='__main__':
    candidate=Path(sys.argv[1]).resolve()
    assert (candidate/'Dvr.Host.dll').is_file()
    modes=sys.argv[2:] or ['finish','follow','restart','remove','foreign','malformed','wrong-programme','known-provider-slate']
    assert set(modes)<={'finish','follow','restart','remove','foreign','malformed','wrong-programme','known-provider-slate'}
    decoder, env=tuner.plex_decoder()
    with tempfile.TemporaryDirectory(prefix='plex-native-library-',dir=fixture.SCRATCH) as scratch:
        root=Path(scratch)
        # Packaged Windows releases carry the user's ports/integrations in appsettings.
        # Exercise the exact candidate assembly with only the fixture's local configuration.
        isolated=root/'host'
        isolated.mkdir()
        for item in candidate.iterdir():
            if item.is_file() and (item.suffix.lower()=='.dll' or item.name.endswith(('.deps.json','.runtimeconfig.json'))):
                shutil.copy2(item, isolated/item.name)
        sample=root/'source.ts'
        subprocess.run([fixture.FF,'-v','error','-f','lavfi','-i','testsrc2=size=320x180:rate=25','-f','lavfi',
                        '-i','sine=frequency=700:sample_rate=48000','-t','140','-c:v','libx264','-preset','ultrafast',
                        '-g','25','-threads','2','-c:a','aac','-muxrate','800000','-f','mpegts',sample],check=True,timeout=35)
        for mode in modes:
            work=root/mode
            work.mkdir()
            run(isolated,work,mode,sample,decoder,env)
