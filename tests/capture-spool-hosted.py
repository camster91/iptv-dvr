"""Actual HLS capture, failover between volumes, leases and decoding using owned test roots."""
import hashlib
import importlib.util
import json
import secrets
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.parse
import urllib.error
import urllib.request
import uuid
from pathlib import Path
from contextlib import closing

repo = Path(sys.argv[1]).resolve()
source_tree = Path(__file__).resolve().parents[1]
artifact = Path(sys.argv[2]).resolve() if len(sys.argv) > 2 else source_tree / 'test-host'
spec = importlib.util.spec_from_file_location('owned_host', repo / 'tests/core-flow-live.py')
f = importlib.util.module_from_spec(spec)
spec.loader.exec_module(f)


def until(test, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if test():
            return
        time.sleep(.2)
    raise AssertionError('timed out: ' + str(test.__name__))


with tempfile.TemporaryDirectory(prefix='dvr-spool-c-', dir=f.SCRATCH) as temp, tempfile.TemporaryDirectory(
        prefix='dvr-spool-d-', dir=repo / 'artifacts') as dest:
    root, volume = Path(temp), Path(dest) / 'volume'
    volume.mkdir()
    archive = volume / 'library'
    segment_archive = volume / 'Archive'
    segment_archive.mkdir()
    spool = root / 'capture'
    spool.mkdir()
    assert root.drive.lower() != archive.drive.lower()
    host = f.Host(artifact, root, {**f.child_env(), 'Dvr__PlaybackLeaseSeconds': '180',
                                  'Dvr__PlaybackRenewSeconds': '40'})
    host.media = archive
    host.state = volume / 'legacy-state'
    host.db = host.state / 'dvr.sqlite3'
    media = root / 'fixture.ts'
    subprocess.run([str(f.FF), '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=25',
                    '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000', '-t', '8', '-c:v', 'libx264',
                    '-preset', 'ultrafast', '-g', '25', '-c:a', 'aac', '-f', 'mpegts', str(media)],
                   check=True, capture_output=True, timeout=30)
    port = f.port()
    origin = f'http://127.0.0.1:{port}'
    provider = subprocess.Popen([str(f.DOT), str(f.HARNESS), str(port), str(media), '23'], env=f.child_env(),
                                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        f.ready(origin + '/playlist.m3u', provider)
        host.start()
        account = {'username': 'fixture-archive', 'password': secrets.token_urlsafe(20)}
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/setup', {**account, 'bootstrapCapability': (host.state / 'setup-capability.txt').read_text().strip()})
        host.request('POST', '/session', account)
        actor = host.request('GET', '/session')['userId']
        source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': origin + '/playlist.m3u',
                                                   'epgUrl': origin + '/guide.xml', 'enabled': True})
        host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1024**3, 'quotaBytes': 512 * 1024**3,
                                            'approveStorageRoot': True, 'approveStoragePolicy': True,
                                            'expectedStorageRoot': str(host.media)})
        def book(blocker=None):
            host.request('POST', '/sources/' + source['id'] + '/imports')
            selection = {'airingId': host.rows('SELECT id FROM guide_airings WHERE current=1 ORDER BY start_ms DESC')[0]['id'],
                         'feedId': host.request('GET', '/channels')['items'][0]['id'], 'prePaddingSeconds': 0,
                         'postPaddingSeconds': 0, 'activateFeed': False, 'acknowledgeUnverifiedCompatibility': True,
                         'acknowledgeLateStart': True}
            readiness = host.request('GET', '/recording-readiness?' + urllib.parse.urlencode(selection))
            if blocker:
                assert not readiness['confirmationAllowed'] and blocker in readiness['blockers'],readiness
                return
            assert readiness['confirmationAllowed'], readiness['blockers']
            intent = {**selection, 'clientIntentKey': str(uuid.uuid4()), 'expectedCatalogueVersion': readiness['catalogueVersion'],
                      'expectedSettingsVersion': readiness['settingsVersion']}
            request = urllib.request.Request(host.origin + '/api/v1/recording-intents', json.dumps(intent).encode(),
                                             headers={'Content-Type': 'application/json', 'Origin': host.origin,
                                                      'X-DVR-CSRF': host.token, 'X-DVR-Expected-User': actor})
            with host.opener.open(request, timeout=10) as response:
                return json.load(response)['recordingId']
        def is_final(rid):
            return bool(host.rows("SELECT * FROM recordings WHERE id=? AND status IN ('partial','complete') AND published_path IS NOT NULL", (rid,)))
        def open_session(rid):
            return host.request('POST', f'/recordings/{rid}/playback-sessions')
        def release(lease):
            host.request('DELETE','/playback-sessions/'+lease['id'])
        def play(lease):
            with host.opener.open(host.origin+lease['manifestPath']) as resp:
                urls = [line for line in resp.read().decode().splitlines() if '/segments/' in line]
            assert urls
            with host.opener.open(host.origin+urls[0]) as resp:
                video=resp.read()
            subprocess.run([str(f.FF),'-v','error','-xerror','-i','pipe:0','-map','0:v:0','-f','null','-'],
                           input=video,check=True,capture_output=True,timeout=12)
            return hashlib.sha256(video).hexdigest()
        legacy = book()
        until(lambda: is_final(legacy),65)
        until(lambda: not host.rows("SELECT id FROM ingest_leases WHERE state<>'released'"),8)
        old_view = open_session(legacy)
        old_digest = play(old_view)
        assert not host.rows('SELECT * FROM capture_spools')
        assert not spool.exists() or not list(spool.iterdir())
        copier = str(Path(__file__).resolve().parents[1]/'ops/copy-closed-dvr-state.py')
        new_state = root/'relocated-state'
        command = [sys.executable,copier,'--source',str(host.state),'--destination',str(new_state)]
        live_copy = subprocess.run(command,capture_output=True,timeout=10)
        assert live_copy.returncode and b'Stop the source DVR' in live_copy.stderr and not new_state.exists()
        f.stop(host.p)
        report = json.loads(subprocess.check_output(command,text=True,timeout=35))
        assert report['filesVerified'] > 2 and report['counts']['recordings']==1 and report['databaseIntegrity']=='ok'
        original_state = host.state
        host.state = new_state
        host.db = new_state/'dvr.sqlite3'
        host.env.update({'Dvr__CaptureSpoolRoot':str(spool), 'Dvr__CaptureSpoolQuotaBytes':'1',
                         'Dvr__SegmentArchiveQuotaBytes':str(512*1024**3), 'Dvr__SegmentArchiveRoot':str(segment_archive),
                         'Dvr__ComskipPath':str(repo/'tests/Dvr.Tests/bin/Release/net10.0/Dvr.Tests.exe')})
        host.start()
        publish_spec = importlib.util.spec_from_file_location('publish_checked',source_tree/'ops/publish-user-dvr.py')
        publish = importlib.util.module_from_spec(publish_spec)
        publish_spec.loader.exec_module(publish)
        assert publish.active_state_root(publish.psutil.Process(host.p.pid)) == new_state
        assert play(old_view) == old_digest
        book('dvr-quota-exceeded')
        assert not host.rows('SELECT recording_id FROM capture_spools'), 'quota check booked a recording'
        f.stop(host.p)
        host.env['Dvr__CaptureSpoolQuotaBytes'] = str(100*1024**3)
        host.start()
        rid = book()
        assert host.rows('SELECT recording_id FROM capture_spools') == [{'recording_id':rid}]
        seg = lambda: host.rows('SELECT id,relative_path FROM recording_segments WHERE recording_id=? ORDER BY epoch,ordinal',(rid,))
        until(lambda: len(seg())>0,30)
        path=seg()[0]['relative_path']
        assert (spool/path).is_file() and not (archive/path).is_file()
        new_view = open_session(rid)
        new_digest = play(new_view)
        offline = volume.with_name('offline')
        volume.rename(offline)
        try:
            assert play(new_view) == new_digest
            until(lambda: host.rows("SELECT id FROM jobs WHERE recording_id=? AND reason='archive-finalization-pending'",(rid,)),60)
            rows=seg()
            assert all((spool/r['relative_path']).is_file() for r in rows)
            assert play(new_view)==new_digest
        finally:
            offline.rename(volume)
        until(lambda: is_final(rid),65)
        mkv = archive / host.rows('SELECT published_path FROM recordings WHERE id=?',(rid,))[0]['published_path']
        assert mkv.is_file()
        def probe(path):
            streams = json.loads(subprocess.check_output([str(f.FP),'-v','error','-show_entries','stream=codec_type',
                                                          '-of','json',str(path)]))['streams']
            assert {'video','audio'} <= {s['codec_type'] for s in streams}
            subprocess.run([str(f.FF),'-v','error','-xerror','-i',str(path),'-frames:v','3','-f','null','-'],
                           capture_output=True,check=True,timeout=12)
        probe(mkv)
        until(lambda: len(host.rows("SELECT segment_id FROM segment_archives WHERE recording_id=? AND state='durable'",(rid,))) == len(rows),38)
        assert all((spool/r['relative_path']).is_file() for r in rows)
        assert play(new_view)==new_digest and play(old_view)==old_digest
        release(new_view)
        until(lambda: len(host.rows("SELECT segment_id FROM segment_archives WHERE recording_id=? AND state='released'",(rid,))) == len(rows),36)
        assert not any((spool/r['relative_path']).exists() for r in rows)
        def cut_state():
            return host.rows("SELECT state,relative_path FROM commercial_exports WHERE recording_id=?", (rid,))
        until(lambda: cut_state() and cut_state()[0]['state'] in ('published','failed','no-cuts'),75)
        assert cut_state()[0]['state'] == 'published',cut_state()
        cut = archive / cut_state()[0]['relative_path']
        assert cut.is_file() and mkv.is_file()
        probe(cut)
        assert all((segment_archive/(r['id']+'.ts')).is_file() for r in rows)
        with closing(sqlite3.connect((original_state/'dvr.sqlite3').as_uri()+'?mode=ro',uri=True)) as db:
            assert db.execute('SELECT COUNT(*) FROM recordings').fetchone()[0]==1, 'old D state received new writes'
        f.stop(host.p)
        host.start()
        view=open_session(rid)
        assert play(old_view)==old_digest and play(view)==new_digest
        release(old_view);release(view)
        print(json.dumps({'closedStateCopyVerified':True,'liveStateCopyRefused':True,'externalArchive':True,'legacyStayedPlayable':True,'newCaptureOnC':True,'spoolQuotaRefusedBeforeBooking':True,'archiveUnavailableRetried':True,
                          'originalMkvDecodedOnD':True,'commercialFreeMkvDecodedOnD':True,'verifiedAndReleasedSegments':len(rows)}))
    finally:
        f.stop(host.p)
        f.stop(provider)
        for log in host.logs:
            log.close()
