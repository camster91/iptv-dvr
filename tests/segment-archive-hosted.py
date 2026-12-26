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
artifact = Path(__file__).resolve().parents[1] / 'test-host'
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


with tempfile.TemporaryDirectory(prefix='dvr-archive-c-', dir=f.SCRATCH) as temp, tempfile.TemporaryDirectory(
        prefix='dvr-archive-d-', dir=repo / 'artifacts') as dest:
    root, archive = Path(temp), Path(dest) / 'hls'
    assert root.drive.lower() != archive.drive.lower()
    host = f.Host(artifact, root, {**f.child_env(), 'Dvr__PlaybackLeaseSeconds': '180',
                                  'Dvr__PlaybackRenewSeconds': '40', 'Dvr__SegmentArchiveRoot': str(archive),
                                  'Dvr__SegmentArchiveQuotaBytes': '1'})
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
        host.request('POST', '/sources/' + source['id'] + '/imports')
        host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1024**3, 'quotaBytes': 100 * 1024**3,
                                            'approveStorageRoot': True, 'approveStoragePolicy': True,
                                            'expectedStorageRoot': str(host.media)})
        selection = {'airingId': host.rows('SELECT id FROM guide_airings WHERE current=1')[0]['id'],
                     'feedId': host.request('GET', '/channels')['items'][0]['id'], 'prePaddingSeconds': 0,
                     'postPaddingSeconds': 0, 'activateFeed': False, 'acknowledgeUnverifiedCompatibility': True,
                     'acknowledgeLateStart': True}
        readiness = host.request('GET', '/recording-readiness?' + urllib.parse.urlencode(selection))
        assert readiness['confirmationAllowed']
        intent = {**selection, 'clientIntentKey': str(uuid.uuid4()), 'expectedCatalogueVersion': readiness['catalogueVersion'],
                  'expectedSettingsVersion': readiness['settingsVersion']}
        request = urllib.request.Request(host.origin + '/api/v1/recording-intents', json.dumps(intent).encode(),
                                         headers={'Content-Type': 'application/json', 'Origin': host.origin,
                                                  'X-DVR-CSRF': host.token, 'X-DVR-Expected-User': actor})
        with host.opener.open(request, timeout=10) as response:
            rid = json.load(response)['recordingId']
        def finalized():
            return bool(host.rows("SELECT * FROM recordings WHERE id=? AND status IN ('partial','complete') AND published_path IS NOT NULL", (rid,)))
        until(finalized, 70)
        rows = host.rows('SELECT id,relative_path FROM recording_segments WHERE recording_id=? ORDER BY epoch,ordinal', (rid,))
        expected = {r['id']: f.digest(host.media / r['relative_path']) for r in rows}
        assert expected
        archive.mkdir()
        def restart():
            f.stop(host.p)
            host.start()
        def session():
            return host.request('POST', f'/recordings/{rid}/playback-sessions')
        def release(lease):
            host.request('DELETE', '/playback-sessions/' + lease['id'])
        def fetch(lease):
            with host.opener.open(host.origin + lease['manifestPath']) as response:
                urls = [line for line in response.read().decode().splitlines() if '/segments/' in line]
            assert len(urls) == len(expected)
            for url in urls:
                with host.opener.open(host.origin + url) as response:
                    data = response.read()
                assert hashlib.sha256(data).hexdigest() == expected[url.rsplit('/', 1)[-1]]
            subprocess.run([str(f.FF), '-v', 'error', '-xerror', '-i', 'pipe:0', '-map', '0:v:0', '-f', 'null', '-'],
                           input=data, check=True, capture_output=True, timeout=10)
        restart()
        until(lambda: host.rows('SELECT path FROM segment_archive_root'),10)
        assert not host.rows('SELECT * FROM segment_archives'), 'archive quota ignored'
        playback = session()
        fetch(playback)
        host.env['Dvr__SegmentArchiveQuotaBytes'] = str(512 * 1024**3)
        restart()
        until(lambda: len(host.rows("SELECT segment_id FROM segment_archives WHERE state='durable'")) == len(rows),25)
        assert all((host.media / r['relative_path']).is_file() for r in rows), 'active lease lost local copy'
        fetch(playback)
        # Recreate crash points on these owned files with the host stopped. Keep the same lease.
        f.stop(host.p)
        journals = host.rows("SELECT segment_id,stage FROM segment_archives ORDER BY segment_id LIMIT 3")
        assert len(journals) == 3
        with closing(sqlite3.connect(host.db)) as db, db:
            for index, record in enumerate(journals):
                segment = archive / (record['segment_id'] + '.ts')
                stage = archive / record['stage']
                if index != 1:
                    segment.rename(stage)
                if index == 2:
                    stage.write_bytes(b'interrupted')
                db.execute('UPDATE segment_archives SET state=? WHERE segment_id=?',
                           ('copying' if index == 2 else 'staged', record['segment_id']))
        host.start()
        until(lambda: len(host.rows("SELECT segment_id FROM segment_archives WHERE state='durable'")) == len(rows),45)
        fetch(playback)
        offline = archive.with_name('offline')
        archive.rename(offline)
        try:
            fetch(playback)
        finally:
            offline.rename(archive)
        release(playback)
        restart()
        until(lambda: len(host.rows("SELECT segment_id FROM segment_archives WHERE state='released'")) == len(rows),25)
        assert not any((host.media / r['relative_path']).exists() for r in rows), 'original segment not reclaimed'
        playback = session()
        fetch(playback)
        archive.rename(offline)
        try:
            url = host.origin + '/api/v1/playback-sessions/' + playback['id'] + '/segments/' + rows[0]['id']
            try:
                host.opener.open(url)
            except urllib.error.HTTPError as failure:
                assert failure.code == 503 and json.load(failure)['code'] == 'recording-archive-unavailable'
            else:
                raise AssertionError('unmounted archive reported playable after local release')
        finally:
            offline.rename(archive)
        fetch(playback)
        release(playback)
        print(json.dumps({'recordingId': rid, 'segments': len(rows), 'actualMpegTsDecoded': True,
                          'quotaPreventedCopy': True, 'unpluggedBeforeReleasePlayed': True,
                          'leasedSourcePreserved': True, 'archivePlaybackAfterRelease':True,
                          'interruptedCopyAndRenameRecovered': True}))
    finally:
        f.stop(host.p)
        f.stop(provider)
        for log in host.logs:
            log.close()
