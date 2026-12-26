"""Exercise first-response and mid-capture feed failures on an isolated DVR and local provider."""
import importlib.util
import json
import secrets
import os
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse
import urllib.request
import uuid
from contextlib import closing
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

spec = importlib.util.spec_from_file_location('fallback_fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = fixture
spec.loader.exec_module(fixture)
need = fixture.need


def run(artifact, root, transport, mode, verify_browser=False):
    root.mkdir()
    mid_capture = mode == 'mid'
    back_to_back = mode == 'back-to-back'
    adjacent = mode == 'adjacent' or back_to_back
    padded_redirect = mode == 'padded-redirect'
    padded_late = mode == 'padded-late'
    storage_missed = mode == 'storage-missed'
    many_backups = mode == 'four-backups'
    slate_recovers = mode == 'slate-recovers'
    manual_backup = mode == 'manual-backup'
    successful_feed = None
    bad_mapping = mode == 'shared-guide-different-channel'
    refresh_delivery = mode in ('refresh-delivery', 'refresh-after-drop')
    env = {**fixture.child_env(), 'Dvr__AutomaticFeedFallback': 'true'}
    if adjacent:
        env['Dvr__TestFinalizationDelayMs'] = '10000'
    host = fixture.Host(artifact, root, env)
    requests = dict.fromkeys(('primary', 'alternate', 'unrelated', 'redirect-hop', 'redirect-video', 'expired-video'), 0)
    extra_feeds = [('backup-' + str(i), 'shared', 'Example Channel ' + quality)
                   for i, quality in enumerate(('SD', '720P', '1080P', '4K'))] if many_backups else []
    if manual_backup:
        # A same-station copy whose provider label does not resemble the primary's.
        extra_feeds = [('manual', '', 'Backup Feed Totally Different')]
    requests.update(dict.fromkeys((route for route, _, _ in extra_feeds), 0))
    active = peak = 0
    primary_opened_ms = []
    first_write_ms = []
    lock = threading.Lock()
    slate_case = mode in ('known-slate', 'all-slate', 'slate-recovers')
    slate = Path(os.environ['DVR_FIXTURE_SLATE']).read_bytes() if slate_case else None
    alternate_transport = transport
    if mid_capture:
        # Reproduce the live recording's track change from video-only to video and audio.
        sample = root / 'alternate.ts'
        subprocess.run([str(fixture.FF), '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=426x240:rate=25',
                        '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000', '-t', '8',
                        '-c:v', 'libx264', '-preset', 'ultrafast', '-g', '25', '-c:a', 'aac',
                        '-f', 'mpegts', str(sample)], check=True, capture_output=True, timeout=20)
        alternate_transport = sample.read_bytes()
    prefix = 7 if padded_redirect else 3 if padded_late or mode == 'adjacent' else 0
    start = datetime.now(timezone.utc).replace(microsecond=0) + timedelta(seconds=24 + prefix)
    end = start + timedelta(seconds=20 if padded_late else 10 if adjacent or storage_missed else 120 if slate_recovers else 25)
    # Outlast the per-feed quick retries (about a minute) before the provider recovers.
    recover_at = start + timedelta(seconds=75)
    second_start = end + timedelta(seconds=0 if back_to_back else 4)
    second_end = second_start + timedelta(seconds=8)

    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def reply(self, status, body, location=None):
            self.send_response(status)
            self.send_header('Content-Length', str(len(body)))
            if location is not None:
                self.send_header('Location', location)
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            nonlocal active, peak
            if self.path == '/playlist':
                entries = [('primary', 'shared', 'Example Channel HD'),
                           ('alternate', 'shared', 'Example Channel FHD'),
                           ('unrelated', 'shared' if bad_mapping else 'different',
                            'Example Channel East' if bad_mapping else 'Other Channel')]
                entries.extend(extra_feeds)
                text = '#EXTM3U\n' + ''.join(
                    f'#EXTINF:-1 tvg-id="{key}",{label}\n{upstream}/{name}\n'
                    for name, key, label in entries)
                return self.reply(200, text.encode())
            if self.path == '/guide':
                xml_time = '%Y%m%d%H%M%S +0000'
                view = '<tv>' + ''.join(
                    f'<programme channel="{key}" start="{start.strftime(xml_time)}" stop="{end.strftime(xml_time)}">'
                    '<title>Fallback fixture</title></programme>' for key in ('shared', 'different'))
                if adjacent:
                    view += (f'<programme channel="shared" start="{second_start.strftime(xml_time)}" '
                             f'stop="{second_end.strftime(xml_time)}"><title>Adjacent fixture</title></programme>')
                if (mid_capture and verify_browser) or mode == 'precheck-history':
                    repeat_start, repeat_end = start + timedelta(hours=1), end + timedelta(hours=1)
                    view += (f'<programme channel="shared" start="{repeat_start.strftime(xml_time)}" '
                             f'stop="{repeat_end.strftime(xml_time)}"><title>Fallback fixture</title></programme>')
                return self.reply(200, (view + '</tv>').encode())
            name = self.path.removeprefix('/')
            if name not in requests:
                return self.reply(404, b'')
            with lock:
                requests[name] += 1
                if name == 'primary' and back_to_back:
                    primary_opened_ms.append(time.time_ns() // 1_000_000)
                hit = requests[name]
                active += 1
                peak = max(active, peak)
            try:
                if many_backups and (name in ('primary', 'alternate') or name.startswith('backup-')):
                    if name != successful_feed:
                        return self.reply(503, b'')
                if slate_recovers and name in ('primary', 'alternate'):
                    if datetime.now(timezone.utc) < recover_at:
                        return self.reply(200, slate)
                    self.send_response(200)
                    self.send_header('Content-Type', 'video/mp2t')
                    self.end_headers()
                    for _ in range(12):
                        self.wfile.write(transport)
                        self.wfile.flush()
                        time.sleep(2)
                    return
                if manual_backup and name in ('primary', 'alternate'):
                    return self.reply(503, b'')
                if slate_case and (name == 'primary' or mode == 'all-slate' and name == 'alternate'):
                    return self.reply(200, slate)
                if name == 'primary' and mode == 'precheck-history':
                    self.send_response(200)
                    self.send_header('Content-Type','video/mp2t')
                    self.end_headers()
                    # An active connection trickling bytes must not occupy the slot indefinitely.
                    for _ in range(120):
                        self.wfile.write(b'x')
                        self.wfile.flush()
                        time.sleep(.1)
                    return
                if name == 'primary' and bad_mapping:
                    return self.reply(404, b'')
                if name == 'primary' and not (mid_capture or adjacent or padded_late):
                    return self.reply(302, b'', location='/unrelated')
                if name == 'primary' and hit > 1 and not adjacent:
                    return self.reply(404, b'')
                if name == 'alternate' and refresh_delivery:
                    return self.reply(302, b'', location='/expired-video' if hit == 1 else '/redirect-video')
                if name == 'expired-video' and mode == 'refresh-delivery':
                    return self.reply(410, b'')
                if name == 'alternate' and (mode == 'both-redirect' or padded_redirect):
                    return self.reply(302, b'', location='/redirect-hop')
                if name == 'redirect-hop':
                    return self.reply(302, b'', location=f'{upstream}/redirect-video')
                if name == 'alternate' and mode == 'redirect-loop':
                    return self.reply(302, b'', location='/primary')
                if name == 'alternate' and mode == 'redirect-userinfo':
                    return self.reply(302, b'', location=f'http://blocked@127.0.0.1:{provider.server_port}/redirect-video')
                if padded_late:
                    # Delay media until well after the airing starts, past the few seconds of grace, even though acquisition began in pre-roll.
                    time.sleep(max(0, (start - datetime.now(timezone.utc)).total_seconds() + 7))
                self.send_response(200)
                self.send_header('Content-Type', 'video/mp2t')
                self.end_headers()
                iterations = 80 if adjacent else 20 if padded_redirect or padded_late else 1 if name in ('primary', 'expired-video') else 12
                for index in range(iterations):
                    if back_to_back and name == 'primary' and index == 0:
                        first_write_ms.append(time.time_ns() // 1_000_000)
                    self.wfile.write(alternate_transport if name == 'alternate' else transport)
                    self.wfile.flush()
                    if iterations > 1:
                        time.sleep(.25 if adjacent else 2)
            except OSError:
                pass
            finally:
                with lock:
                    active -= 1

    with ThreadingHTTPServer(('127.0.0.1', 0), Provider) as provider:
        upstream = f'http://127.0.0.1:{provider.server_port}'
        serve = threading.Thread(target=provider.serve_forever, daemon=True)
        serve.start()
        try:
            host.start()
            password = secrets.token_urlsafe(30)
            host.token = host.request('GET', '/csrf')['csrfToken']
            capability = (host.state / 'setup-capability.txt').read_text().strip()
            host.request('POST', '/setup', {'username': 'fallback-test', 'password': password, 'bootstrapCapability': capability})
            host.request('POST', '/session', {'username': 'fallback-test', 'password': password})
            actor = host.request('GET', '/session')['userId']
            source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': upstream + '/playlist', 'epgUrl': upstream + '/guide', 'enabled': True})
            host.request('POST', f"/sources/{source['id']}/imports")
            imported = host.request('GET', '/channels')['items']
            need(len(imported) == 3 + len(extra_feeds) and all(row['enabled'] for row in imported), 'imported-feeds-not-eligible')
            channels = {row['name']: row['id'] for row in imported}
            if manual_backup:
                manual = next(row for row in imported if row['name'] == 'Backup Feed Totally Different')
                host.request('PATCH', '/channels/' + manual['id'], {'enabled': True, 'guideKey': 'shared'})
            if many_backups:
                ordered_feeds = sorted([('alternate', 'shared', 'Example Channel FHD'), *extra_feeds],
                                       key=lambda entry: ({'4K': 0, 'FHD': 1, '1080P': 1, '720P': 2, 'SD': 3}[entry[2].split()[-1]], channels[entry[2]]))
                successful_feed = ordered_feeds[3][0]
            host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1024**3, 'quotaBytes': 3 * 1024**3,
                         'approveStorageRoot': True, 'approveStoragePolicy': True, 'expectedStorageRoot': str(host.media)})
            airings = host.rows(
                "SELECT a.id,a.start_ms FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id "
                "WHERE g.guide_key='shared' ORDER BY a.start_ms")

            def book(airing, pre_padding):
                selection = {'airingId': airing, 'feedId': channels['Example Channel HD'], 'prePaddingSeconds': pre_padding,
                             'postPaddingSeconds': 0, 'activateFeed': False, 'acknowledgeUnverifiedCompatibility': True,
                             'acknowledgeLateStart': True}
                readiness = host.request('GET', '/recording-readiness?' + urllib.parse.urlencode(selection))
                need(readiness['confirmationAllowed'], 'fallback-test-readiness-refused')
                intent = {**selection, 'clientIntentKey': str(uuid.uuid4()), 'expectedCatalogueVersion': readiness['catalogueVersion'],
                          'expectedSettingsVersion': readiness['settingsVersion']}
                request = urllib.request.Request(host.origin + '/api/v1/recording-intents', json.dumps(intent).encode(), headers={
                    'Content-Type': 'application/json', 'Origin': host.origin, 'X-DVR-CSRF': host.token, 'X-DVR-Expected-User': actor})
                with host.opener.open(request, timeout=10) as response:
                    return json.load(response)

            receipt = book(airings[0]['id'], prefix)
            recording = receipt['recordingId']
            if mode == 'split-before-start':
                host.request('PATCH', '/channels/'+channels['Example Channel HD'], {'enabled':True,'clearGuideKey':True})
                deadline = time.monotonic() + 40
                while time.monotonic() < deadline:
                    row = host.rows('SELECT status FROM recordings WHERE id=?',(recording,))[0]
                    if row['status']=='failed':
                        break
                    time.sleep(.25)
                need(row['status']=='failed' and sum(requests.values())==0,
                     'split scheduled source opened a provider stream')
                return {'mode':mode,'providerRequests':0}
            if storage_missed:
                need(not host.rows('SELECT recording_id FROM feed_capture_samples'),'unused feed had history')
                with closing(sqlite3.connect(host.db)) as db, db:
                    db.execute('UPDATE settings SET quota_bytes=1 WHERE id=1')
                until = time.monotonic() + 45
                while time.monotonic() < until and host.rows('SELECT state FROM jobs')[0]['state'] != 'missed':
                    time.sleep(.25)
                need(host.rows('SELECT state FROM jobs')[0]['state'] == 'missed' and peak == 0,
                     'storage-blocked-expired-job-still-scheduled')
                need(host.rows('SELECT status FROM recordings')[0]['status'] == 'failed',
                     'missed-recording-status-still-growing')
                return {'mode': mode, 'markedMissedUnderQuota': True}
            if adjacent:
                second = book(airings[1]['id'], 0 if back_to_back else 4)
                end_wait = time.monotonic() + 75
                deferred = False
                capture_start_ms = {}
                while time.monotonic() < end_wait:
                    if back_to_back:
                        workers = host.rows("SELECT job_id,child_started_ms FROM ingest_leases "
                                            "WHERE worker_phase='capture' AND child_started_ms IS NOT NULL")
                        capture_start_ms.update((w['job_id'], w['child_started_ms']) for w in workers)
                    rows = host.rows(
                        "SELECT j.id,j.state,j.reason,r.started_ms,r.published_path,r.coverage_uncertain "
                        "FROM jobs j JOIN recordings r ON r.id=j.recording_id ORDER BY j.start_ms")
                    if rows[0]['reason'] == 'adjacent-recording-segment-playback':
                        deferred = True
                    if len(rows) == 2 and all(r['published_path'] for r in rows):
                        break
                    time.sleep(.2)
                need(deferred, 'first-job-did-not-yield-assembly-to-next-capture')
                if back_to_back:
                    facts = host.rows(
                        "SELECT j.id,j.start_ms,j.end_ms,j.reason,r.status,r.coverage_uncertain,r.gap_count,"
                        "r.published_path,l.acquired_ms,l.local_closed_ms,l.released_ms,f.updated_ms,"
                        "(SELECT COUNT(*) FROM recording_segments s WHERE s.recording_id=r.id) AS segments "
                        "FROM jobs j JOIN recordings r ON r.id=j.recording_id "
                        "JOIN ingest_leases l ON l.job_id=j.id JOIN finalization_outputs f ON f.recording_id=r.id "
                        "WHERE l.acquired_ms=(SELECT MIN(acquired_ms) FROM ingest_leases WHERE job_id=j.id) "
                        "ORDER BY j.start_ms")
                    need(len(facts) == 2 and facts[1]['id'] == second['jobId']
                         and facts[0]['end_ms'] == facts[1]['start_ms'], 'touching-bookings-not-published')
                    first, following = facts
                    # With two ingest slots the next booking may open its own stream before the
                    # first lease is released; it still must start before deferred publication.
                    multi = json.loads((artifact / 'appsettings.json').read_text(encoding='utf-8-sig')).get('Dvr', {}).get('MaxConcurrentIngests', 1) > 1
                    need(first['local_closed_ms'] <= first['released_ms'] and following['acquired_ms'] < first['updated_ms']
                         and (multi or first['released_ms'] <= following['acquired_ms']),
                         'next-capture-did-not-begin-before-deferred-publication')
                    need(peak <= (2 if multi else 1) and requests['primary'] == 2 and sum(requests.values()) == 2,
                         'unexpected-provider-overlap-or-retry')
                    observations = []
                    for fact, opened_ms, first_send in zip(facts, primary_opened_ms, first_write_ms, strict=True):
                        media_file = fixture.beneath(host.media / fact['published_path'], host.media)
                        subprocess.run([str(fixture.FF), '-v', 'error', '-xerror', '-i', str(media_file),
                                        '-map', '0:v:0', '-frames:v', '5', '-f', 'null', '-'],
                                       check=True, capture_output=True, timeout=20)
                        need(fact['segments'] > 0 and fact['status'] in ('complete', 'partial'), 'missing-media')
                        # The recorder validates TS bytes after the provider sends them and before
                        # it starts FFmpeg. Both bounds use this host's UTC clock.
                        worker_start = capture_start_ms[fact['id']]
                        need(fact['acquired_ms'] <= opened_ms <= first_send <= worker_start, 'unexpected-clock-order')
                        observations.append({'leaseDelayMs': fact['acquired_ms'] - fact['start_ms'],
                                             'providerOpenDelayMs': opened_ms - fact['start_ms'],
                                             'firstMediaAfterOpenRangeMs': [first_send - opened_ms, worker_start - opened_ms],
                                             'firstMediaAfterLeaseRangeMs': [first_send - fact['acquired_ms'],
                                                                            worker_start - fact['acquired_ms']],
                                             'status': fact['status'], 'coverageUncertain': bool(fact['coverage_uncertain']),
                                             'gapCount': fact['gap_count'], 'sealedSegments': fact['segments']})
                    return {'mode': mode, 'peakUpstream': peak, 'providerOpens': requests['primary'],
                            'previousCloseToReleaseMs': first['released_ms'] - first['local_closed_ms'],
                            'releaseToNextAcquireMs': following['acquired_ms'] - first['released_ms'],
                            'nextAcquireToPreviousPublicationMs': first['updated_ms'] - following['acquired_ms'],
                            'recordings': observations}
                need(rows[1]['id'] == second['jobId'] and rows[1]['started_ms'] < airings[1]['start_ms'],
                     'second-job-missed-its-airing-start')
                need(all(r['published_path'] and r['state'] == 'complete' and not r['coverage_uncertain'] for r in rows)
                     and peak == 1 and requests['primary'] == 2,
                     f'adjacent-jobs-not-complete states={rows} peak={peak} primary={requests["primary"]}')
                first_file = fixture.beneath(host.media / rows[0]['published_path'], host.media)
                first_identity = (first_file.stat().st_ino, fixture.digest(first_file))
                # Model a crash after the final file's durable publication journal, before attachment.
                # Recover it with no free quota headroom and without rerunning the capture.
                fixture.stop(host.p)
                used = sum(p.stat().st_size for p in host.media.rglob('*') if p.is_file())
                with closing(sqlite3.connect(host.db)) as db, db:
                    db.execute("UPDATE jobs SET state='partial',reason='adjacent-recording-segment-playback' WHERE id=?", (receipt['jobId'],))
                    db.execute("UPDATE recordings SET status='partial',published_path=NULL,published_volume=NULL,published_file_id=NULL WHERE id=?", (recording,))
                    db.execute('UPDATE settings SET quota_bytes=? WHERE id=1', (used,))
                host.start()
                wait = time.monotonic() + 20
                while time.monotonic() < wait:
                    state = host.rows('SELECT status,published_path FROM recordings WHERE id=?', (recording,))[0]
                    if state['published_path']:
                        break
                    time.sleep(.25)
                need(state['status'] == 'complete' and state['published_path'] == rows[0]['published_path']
                     and (first_file.stat().st_ino, fixture.digest(first_file)) == first_identity,
                     'published-deferred-output-did-not-reattach-with-coverage-intact')
                return {'mode': mode, 'adjacentStartCovered': True, 'deferredAssemblyCompleted': True,
                        'publishedOutputReattachedAtQuota': True, 'peakUpstream': peak}
            for _ in range(330 if slate_recovers else 115):
                row = host.rows('SELECT status,has_media,published_path FROM recordings WHERE id=?', (recording,))[0]
                if row['status'] in {'partial', 'complete', 'failed'}:
                    break
                time.sleep(.5)
            if slate_recovers:
                causes = [x['cause'] for x in host.rows('SELECT cause FROM gaps')]
                later = host.rows('SELECT COUNT(*) n FROM recording_epochs e WHERE e.recording_id=? AND e.started_ms>=? '
                                  'AND EXISTS(SELECT 1 FROM recording_segments s WHERE s.recording_id=e.recording_id AND s.epoch=e.epoch)',
                                  (recording, int(recover_at.timestamp() * 1000)))[0]['n']
                opens = requests['primary'] + requests['alternate']
                need('known-provider-slate' in causes and requests['unrelated'] == 0 and peak == 1, 'slate not recognized safely')
                need(row['has_media'] and row['status'] == 'partial' and later >= 1,
                     f'recording abandoned before the provider recovered state={row} opens={opens}')
                need(opens <= 30, f'outage retries were not bounded opens={opens}')
                return {'mode': mode, 'savedAfterRecovery': True, 'providerOpens': opens, 'peakUpstream': peak}
            if slate_case:
                # A switch before the show starts loses nothing, so it leaves a feed result but no gap.
                causes = [x['source_error'] for x in host.rows('SELECT source_error FROM feed_capture_samples')]
                need('known-provider-slate' in causes and requests['unrelated'] == 0 and peak == 1, 'slate not recognized safely')
                need(requests['alternate'] >= 1, 'eligible alternate not tried')
                if mode == 'all-slate':
                    need(not row['has_media'] and row['status'] == 'failed', 'unavailable slate counted as programme')
                else:
                    need(row['has_media'] and row['status'] in ('partial', 'complete'), 'valid alternate not saved')
                return {'mode': mode, 'cardDetected': True, 'savedMedia': bool(row['has_media']), 'peakUpstream': peak}
            if padded_redirect:
                need(row['status'] == 'complete' and row['published_path'] and '(Partial)' not in row['published_path'],
                     f'redirect-within-pre-roll-marked-recording-partial state={row} '
                     f'gaps={host.rows("SELECT cause FROM gaps")} routes={requests}')
                need(requests['primary'] == requests['alternate'] == requests['redirect-hop'] == requests['redirect-video'] == 1
                     and host.rows('SELECT COUNT(*) AS n FROM gaps')[0]['n'] == 0,
                     'normal-pre-roll-redirect-recorded-as-programme-gap')
                return {'mode': mode, 'noFalsePartial': True}
            if padded_late:
                need(row['status'] == 'partial' and row['published_path'] and '(Partial)' in row['published_path']
                     and host.rows('SELECT coverage_uncertain FROM recordings')[0]['coverage_uncertain'] == 1,
                     'first-payload-after-start-claimed-complete')
                return {'mode': mode, 'genuinelyLatePayloadDetected': True}
            if mode == 'precheck-history':
                need(peak==1 and requests['primary']==requests['alternate']==1 and requests['unrelated']==0,
                     'precheck consumed additional provider connections or retried the failed source')
                samples = host.rows('SELECT channel_id,source_error,playable_seconds FROM feed_capture_samples')
                stalled = next(x for x in samples if x['channel_id']==channels['Example Channel HD'])
                good = next(x for x in samples if x['channel_id']==channels['Example Channel FHD'])
                need(stalled['source_error']=='source-precheck-timeout' and stalled['playable_seconds']==0
                     and good['source_error'] is None and good['playable_seconds']>0,'measured feed history missing')
                extra_feeds.append(('spare','shared','Example Channel SD'))
                # Next airing on this station; the new feed has no history.
                host.request('POST', f"/sources/{source['id']}/imports")
                spare = next(x for x in host.request('GET','/channels')['items'] if x['name']=='Example Channel SD')
                future_airing = host.rows("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id "
                                          "WHERE a.current=1 AND g.guide_key='shared' ORDER BY a.start_ms DESC LIMIT 1")[0]['id']
                route = '/find/airings/'+future_airing+'/feeds/'+spare['id']+'/backups'
                plan = host.request('GET',route)['items']
                need([x['id'] for x in plan]==[good['channel_id'],stalled['channel_id']] and
                     plan[0]['playableSeconds']==good['playable_seconds'] and plan[1]['sourceErrors']==1,
                     'backup order did not reflect real capture outcomes')
                failed_feed = host.request('GET','/channels/'+stalled['channel_id']+'/master')
                old = next(x for x in host.request('GET','/channels')['items'] if x['id']==stalled['channel_id'])
                host.request('PUT','/channels/'+old['id']+'/master/preference',{
                    'guideId':failed_feed['guideId'],'expectedChannelVersion':old['version'],
                    'expectedPreferenceVersion':failed_feed['preferenceVersion'],'preferred':True})
                need(host.request('GET',route)['items'][0]['id']==old['id'],'manual pin lost to history')
                need(peak==1 and sum(requests.values())==2,'viewing backup health opened an upstream')
            if many_backups:
                used = [requests[entry[0]] for entry in ordered_feeds]
                need(requests['primary'] == 2 and used == [2, 2, 2, 1, 0] and requests['unrelated'] == 0 and peak == 1,
                     'four-backups-did-not-run-in-order-with-one-ingest')
                need(row['has_media'] and host.rows("SELECT COUNT(*) n FROM recording_epochs WHERE reason='feed-fallback'")[0]['n'] == 4,
                     'fourth-backup-did-not-save-video')
                return {'mode': mode, 'backupAttempts': used, 'savedVideo': True, 'peakUpstream': peak}
            if bad_mapping:
                # The copy named after the same station is used; the other channel under that guide ID never is.
                need(requests['primary'] == 1 and requests['alternate'] > 0 and requests['unrelated'] == 0 and peak == 1,
                     f'fallback-with-a-shared-guide-id {requests}')
                need(row['has_media'], 'same-station-copy-was-not-saved')
                return {'mode': mode, 'wrongChannelSkipped': True}
            if refresh_delivery:
                need(requests['primary'] == 1 and requests['alternate'] == 2 and
                     requests['expired-video'] == requests['redirect-video'] == 1 and requests['unrelated'] == 0 and peak == 1,
                     'selected-feed-not-reopened-for-fresh-delivery')
                need(row['has_media'] and host.rows("SELECT COUNT(*) n FROM recording_epochs WHERE reason='refresh-delivery'")[0]['n'] == 1,
                     'fresh-delivery-did-not-save-video')
                if mode == 'refresh-after-drop':
                    need(host.rows('SELECT COUNT(DISTINCT epoch) n FROM recording_segments')[0]['n'] == 2,
                         'stream-drop-recovery-did-not-preserve-both-captures')
                return {'mode': mode, 'freshDeliverySavedVideo': True, 'peakUpstream': peak}
            need(requests['unrelated'] == 0 and (requests['alternate'] > 0 or manual_backup) and peak == 1, 'fallback-stream-scope-or-overlap')
            if manual_backup:
                need(requests['manual'] > 0, 'owner-assigned-backup-was-not-tried')
            need(host.rows('SELECT COUNT(*) n FROM jobs')[0]['n'] == 1, 'fallback-created-extra-job')
            if mode in {'redirect-loop', 'redirect-userinfo'}:
                need(row['status'] == 'failed' and not row['has_media'], 'rejected-redirect-saved-media')
                need(requests['primary'] == requests['alternate'] == 1 and requests['redirect-video'] == 0,
                     'rejected-redirect-was-requested')
                return {'mode': mode, 'redirectRejected': True, 'peakUpstream': peak}
            if mode == 'startup':
                observations = host.rows('SELECT channel_id,source_error,playable_seconds FROM feed_capture_samples')
                need(len(observations)==1 and observations[0]['channel_id']==channels['Example Channel FHD']
                     and observations[0]['source_error'] is None and observations[0]['playable_seconds']>0,
                     'redirect counted as a physical source failure')
            # A switch within the first seconds of the show leaves nothing worth calling partial.
            need(row['status'] in (('partial',) if mid_capture else ('partial', 'complete')) and row['has_media'], 'fallback-did-not-save-media')
            epochs = host.rows('SELECT e.reason,min(s.relative_path) AS path FROM recording_epochs e JOIN recording_segments s '
                               'ON s.recording_id=e.recording_id AND s.epoch=e.epoch WHERE e.recording_id=? GROUP BY e.epoch ORDER BY e.epoch', (recording,))
            recorded_reasons = {epoch['reason'] for epoch in epochs}
            expected_reasons = {'provider-redirect'} if mode == 'both-redirect' else {'feed-fallback'}
            if mid_capture:
                expected_reasons.add('producer-start')
            need(recorded_reasons == expected_reasons, 'unexpected-capture-epochs')
            library_entry = next(row for row in host.request('GET', '/recordings')['items'] if row['id'] == recording)
            need(library_entry['feed_fallback_used'] and library_entry['feed_fallback_saved'], 'fallback-library-status-not-confirmed')
            if mode == 'both-redirect':
                need(requests['primary'] == requests['alternate'] == requests['redirect-hop'] == requests['redirect-video'] == 1,
                     'redirect-chain-order-or-retry')
            for epoch in epochs:
                segment = fixture.beneath(host.media / epoch['path'], host.media)
                if mid_capture:
                    probe = subprocess.run([str(fixture.FP), '-v', 'error', '-show_entries', 'stream=codec_type,width',
                                            '-of', 'json', str(segment)], check=True, capture_output=True, timeout=10)
                    streams = json.loads(probe.stdout)['streams']
                    alternate = epoch['reason'] == 'feed-fallback'
                    need(any(s['codec_type'] == 'audio' for s in streams) == alternate and
                         any(s.get('width') == (426 if alternate else 320) for s in streams),
                         'fallback-playback-track-topology-mismatch')
                subprocess.run([str(fixture.FF), '-v', 'error', '-xerror', '-i', str(segment), '-map', '0:v:0', '-f', 'null', '-'],
                               check=True, timeout=20, capture_output=True)
            return {'mode': mode, 'decodedEpochs': len(epochs), 'peakUpstream': peak}
        finally:
            fixture.stop(host.p)
            for stream in host.logs:
                stream.close()
            provider.shutdown()
            serve.join(timeout=3)


if __name__ == '__main__':
    fixture.memory_guard()
    package = fixture.beneath(Path(sys.argv[1]), fixture.REPO / 'artifacts')
    with tempfile.TemporaryDirectory(prefix='dvr-fallback-', dir=fixture.SCRATCH) as directory:
        root = Path(directory)
        media = root / 'fixture.ts'
        subprocess.run([str(fixture.FF), '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=25', '-t', '8',
                        '-c:v', 'libx264', '-preset', 'ultrafast', '-g', '25', '-f', 'mpegts', str(media)], check=True, timeout=20, capture_output=True)
        payload = media.read_bytes()
        if 'DVR_FIXTURE_SLATE' not in os.environ:
            # Synthetic MPEG-TS carrying two signatures from one known provider-card keyframe.
            card = bytearray(payload[:64 * 1024])
            card[200:216] = bytes.fromhex('43BB2E91B79A04B6D07DAA3FA7781650')
            card[600:616] = bytes.fromhex('882CAA68BD6C1E3141A5B55E88A7FCC3')
            slate_file = root / 'slate.ts'
            slate_file.write_bytes(bytes(card))
            os.environ['DVR_FIXTURE_SLATE'] = str(slate_file)
        verify_browser = '--browser' in sys.argv[2:]
        modes = [mode for mode in sys.argv[2:] if mode != '--browser']
        for mode in modes or ('shared-guide-different-channel', 'both-redirect', 'redirect-loop', 'redirect-userinfo', 'startup', 'mid', 'refresh-delivery', 'refresh-after-drop', 'four-backups', 'padded-redirect',
                                'padded-late', 'adjacent', 'storage-missed'):
            print(json.dumps(run(package, root / mode, payload, mode, verify_browser)), flush=True)
