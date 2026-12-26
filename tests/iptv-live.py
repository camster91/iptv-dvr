"""Common IPTV trouble on throwaway DVRs with a deliberately bad local provider. Every case runs on its own DVR, all at the
same time, in about a minute. Usage: python tests/iptv-live.py <folder holding Dvr.Host.dll> [case ...]"""
import importlib.util
import contextlib
import json
import secrets
import socket
import sqlite3
import struct
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

spec = importlib.util.spec_from_file_location('iptv_fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = fixture
spec.loader.exec_module(fixture)
need = fixture.need
CLIP = 60


class Provider:
    """Plays clips in real time. answer(route, hit) returns a clip name, or (status, headers) to refuse."""
    def __init__(self, clips, playlist, answer, start, minutes_long, repeat=None):
        self.hits, self.active, self.peak, self.lock = {}, 0, 0, threading.Lock()
        self.epoch = time.monotonic()
        self.listing = None  # changes the guide
        self.trickle = 0  # seconds the guide takes to come in
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def reply(self, status, body=b'', headers=()):
                self.send_response(status)
                self.send_header('Content-Length', str(len(body)))
                for pair in headers:
                    self.send_header(*pair)
                self.end_headers()
                self.wfile.write(body)

            def do_GET(self):
                route = urllib.parse.urlsplit(self.path).path.strip('/')
                if route.endswith('playlist'):
                    rows = playlist['spare' if route.startswith('spare') else 'main']
                    text = '#EXTM3U\n' + ''.join(f'#EXTINF:-1 tvg-id="{key}",{name}\n{outer.url}/{r}\n' for r, key, name in rows)
                    return self.reply(200, text.encode())
                if route == 'guide':
                    fmt = '%Y%m%d%H%M%S +0000'
                    keys = sorted({key for _, key, _ in playlist['main']})
                    shows = ''.join(f'<programme channel="{key}" start="{start.strftime(fmt)}" stop="{(start + timedelta(seconds=minutes_long)).strftime(fmt)}">'
                                    f'<title>Show {key}</title></programme>' for key in keys)
                    if repeat:  # numbered episodes: this one now, another one next, then this one again
                        shows = ''.join(f'<programme channel="{keys[0]}" start="{(start + timedelta(seconds=at)).strftime(fmt)}" stop="{(start + timedelta(seconds=at + minutes_long)).strftime(fmt)}">'
                                        f'<title>Show</title><episode-num system="xmltv_ns">0.{number}.</episode-num></programme>' for at, number in ((0, 1), (1200, 2), (repeat, 1)))
                    if outer.listing:
                        shows = outer.listing(shows)
                    if outer.trickle:
                        self.send_response(200)
                        self.end_headers()
                        self.wfile.write(b'<tv>')
                        for _ in range(outer.trickle):
                            self.wfile.write(b' ' * 100)
                            self.wfile.flush()
                            time.sleep(1)
                        self.wfile.write(f'{shows}</tv>'.encode())
                        return
                    return self.reply(200, f'<tv>{shows}</tv>'.encode())
                with outer.lock:
                    outer.hits[route] = hit = outer.hits.get(route, 0) + 1
                said = answer(route, hit)
                if isinstance(said, tuple):
                    return self.reply(said[0], headers=said[1:])
                cut = said.endswith('!')  # the connection breaks off instead of ending
                media = clips[said.rstrip('!')]
                with outer.lock:
                    outer.active += 1
                    outer.peak = max(outer.peak, outer.active)
                try:
                    self.send_response(200)
                    self.send_header('Content-Type', 'video/mp2t')
                    self.end_headers()
                    rate, sent = len(media if said == 'frozen' else clips['good']) / CLIP, 0
                    opened = time.monotonic()
                    while sent < len(media):
                        due = min(len(media), int((time.monotonic() - opened + 2) * rate) // 188 * 188)
                        self.wfile.write(media[sent:due])
                        self.wfile.flush()
                        sent = due
                        time.sleep(.1)
                    if cut:
                        self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack('hh' if sys.platform == 'win32' else 'ii', 1, 0))
                        self.connection.close()
                except OSError:
                    pass
                finally:
                    with outer.lock:
                        outer.active -= 1

        self.server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        self.server.daemon_threads = True
        self.url = f'http://127.0.0.1:{self.server.server_port}'
        threading.Thread(target=self.server.serve_forever, daemon=True).start()


def make(path, picture='testsrc2=size=640x360:rate=25', sound='sine=frequency=880:sample_rate=48000', seconds=CLIP, extra=()):
    subprocess.run([str(fixture.FF), '-v', 'error', '-f', 'lavfi', '-i', picture, '-f', 'lavfi', '-i', sound, '-t', str(seconds), '-c:v', 'libx264',
                    '-preset', 'ultrafast', '-pix_fmt', 'yuv420p', '-g', '25', '-c:a', 'aac', *extra, '-muxrate', '1500k', '-f', 'mpegts', str(path)], check=True, timeout=60)
    return path.read_bytes()


def seconds_of(path):
    return float(subprocess.run([str(fixture.FP), '-v', 'error', '-show_entries', 'format=duration', '-of', 'csv=p=0', str(path)], capture_output=True, text=True, timeout=20).stdout)


class Dvr:
    """A signed-in throwaway DVR."""
    def __init__(self, artifact, root, provider, settings):
        env = {**fixture.child_env(), 'Dvr__MaxConcurrentIngests': '4', 'Dvr__AutomaticFeedFallback': 'true', 'Dvr__PreRollFeedCheck': 'false',
               'Dvr__PictureCheckSeconds': '4', 'Dvr__ProviderWaitSeconds': '2', 'Dvr__WeeklyFeedScan': 'false', 'Dvr__JoinCheckSeconds': '2', **settings}
        self.host = host = fixture.Host(artifact, root, env)
        host.start()
        password = secrets.token_urlsafe(30)
        host.token = host.request('GET', '/csrf')['csrfToken']
        capability = (host.state / 'setup-capability.txt').read_text().strip()
        host.request('POST', '/setup', {'username': 'iptv', 'password': password, 'bootstrapCapability': capability})
        host.request('POST', '/session', {'username': 'iptv', 'password': password})
        self.actor = host.request('GET', '/session')['userId']
        source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': provider.url + '/playlist', 'epgUrl': provider.url + '/guide', 'enabled': True})
        self.source = source['id']
        self.update_guide()
        host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1024**3, 'quotaBytes': 3 * 1024**3, 'approveStorageRoot': True,
                                            'approveStoragePolicy': True, 'expectedStorageRoot': str(host.media)})

    def update_guide(self):
        self.host.request('POST', f'/sources/{self.source}/imports')

    def book(self, name):
        host = self.host
        row = host.rows("SELECT a.id,c.id AS feed FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN channels c ON c.guide_key=g.guide_key WHERE c.name=?", (name,))[0]
        selection = {'airingId': row['id'], 'feedId': row['feed'], 'prePaddingSeconds': 0, 'postPaddingSeconds': 0, 'activateFeed': False,
                     'acknowledgeUnverifiedCompatibility': True, 'acknowledgeLateStart': True}
        ready = host.request('GET', '/recording-readiness?' + urllib.parse.urlencode(selection))
        need(ready['confirmationAllowed'], f'booking refused {ready}')
        intent = {**selection, 'clientIntentKey': str(uuid.uuid4()), 'expectedCatalogueVersion': ready['catalogueVersion'], 'expectedSettingsVersion': ready['settingsVersion']}
        request = urllib.request.Request(host.origin + '/api/v1/recording-intents', json.dumps(intent).encode(), headers={
            'Content-Type': 'application/json', 'Origin': host.origin, 'X-DVR-CSRF': host.token, 'X-DVR-Expected-User': self.actor})
        with host.opener.open(request, timeout=10) as response:
            return json.load(response)['recordingId']

    def wait(self, sql, args, done, seconds, label):
        until = time.monotonic() + seconds
        while True:
            rows = self.host.rows(sql, args)
            if rows and done(rows):
                return rows
            need(time.monotonic() < until, f'{label}: {rows}')
            time.sleep(.3)

    def finished(self, recording, seconds=100):
        row = self.wait('SELECT j.state,j.reason,r.published_path FROM recordings r JOIN jobs j ON j.id=r.job_id WHERE r.id=?', (recording,),
                        lambda r: r[0]['state'] not in ('scheduled', 'recording', 'finalizing'), seconds, 'recording never finished')[0]
        epochs = self.host.rows('SELECT e.epoch,e.reason,c.name,e.capture_channel_id,(SELECT COALESCE(SUM(duration_seconds),0) FROM recording_segments s WHERE s.recording_id=e.recording_id AND s.epoch=e.epoch) AS seconds '
                                'FROM recording_epochs e LEFT JOIN channels c ON c.id=e.capture_channel_id WHERE e.recording_id=? ORDER BY e.epoch', (recording,))
        return row, epochs


TSN = {'main': [('one', 'tsn', 'TSN HD'), ('two', 'tsn', 'TSN')], 'spare': [('spare', '', 'CA: TSN FHD'), ('wrong', '', 'TSN 2')]}


def frozen(clips, kind):
    """The feed stays up but its picture (or sound) is gone: the backup copy takes over."""
    return lambda route, hit: kind if route == 'one' else 'good'


def joined(dvr, recording, total, how):
    """The pieces end up as one file that plays right through."""
    row = dvr.wait('SELECT r.published_path,x.state FROM recordings r JOIN recording_joins x ON x.recording_id=r.id WHERE r.id=? AND x.pieces>0', (recording,), lambda r: True, 60, 'never joined')[0]
    need(row['published_path'] and row['state'] in (how, None if how else row['state']), f'join: {row}')
    path = dvr.host.media / row['published_path']
    need(abs(seconds_of(path) - total) < 5, f'joined file is {seconds_of(path)} s, pieces {total} s')
    checked = subprocess.run([str(fixture.FF), '-v', 'error', '-i', str(path), '-f', 'null', '-'], capture_output=True, text=True, timeout=60)
    need(checked.returncode == 0, checked.stderr[-500:])


def stop_listener(origin):
    """The restarted DVR isn't this script's child: find the one listening on this run's own port."""
    port = origin.rsplit(':', 1)[1]
    for line in subprocess.run(['netstat', '-ano', '-p', 'TCP'], capture_output=True, text=True).stdout.splitlines():
        parts = line.split()
        if len(parts) == 5 and parts[1] == '127.0.0.1:' + port and parts[3] == 'LISTENING':
            subprocess.run(['taskkill', '/PID', parts[4], '/T', '/F'], capture_output=True)
    time.sleep(1)


def run(artifact, root, case):
    clips = {'good': make(root / 'good.ts')}
    settings, length, playlist, lead = {}, 45, TSN, 22
    if case == 'frozen':
        clips['frozen'] = make(root / 'frozen.ts', picture='color=c=gray:size=640x360:rate=25')
        answer = frozen(clips, 'frozen')
    elif case.startswith('frozen-'):  # the provider has only this one copy
        playlist = {'main': [('one', 'tsn', 'TSN HD')], 'spare': TSN['spare']}
        clips['frozen'] = make(root / 'frozen.ts', picture='color=c=gray:size=640x360:rate=25')
        # alone: opening the feed again helps. still: nothing helps. spare: the backup provider has a good copy.
        answer = lambda route, hit: 'good' if route == 'spare' or case == 'frozen-alone' and hit > 1 else 'frozen'
        length = 50
    elif case == 'scrambled':  # data keeps coming, but there is no video in it
        clips['scrambled'] = (b'\x47\x1f\xff\x10' + b'\xff' * 184) * (len(clips['good']) // 188)
        answer = frozen(clips, 'scrambled')
        settings = {'Dvr__NoVideoSeconds': '6'}
    elif case == 'silent':
        clips['silent'] = make(root / 'silent.ts', picture='testsrc2=size=480x270:rate=30', sound='anullsrc=r=48000:cl=stereo')
        answer = frozen(clips, 'silent')
    elif case == 'full':  # too many connections at first, for every copy
        answer = lambda route, hit: (429,) if sum(provider.hits.values()) <= 3 else 'good'
    elif case == 'spare':  # the account is refused for good, so the backup provider records
        answer = lambda route, hit: 'good' if route == 'spare' else (403,)
        length = 35
    elif case == 'spare-dies':  # the backup drops out as well, and the main provider has recovered by then
        clips['short'] = clips['good'][:len(clips['good']) // CLIP // 188 * 188 * 14]
        answer = lambda route, hit: ('short' if hit == 1 else (404,)) if route == 'spare' else 'good' if provider.hits.get('spare', 0) >= 2 else (404,)
    elif case == 'fresh-links':  # every opening gets a link that works once, and the feed drops twice
        playlist = {'main': [('one', 'tsn', 'TSN HD')]}
        clips['short'] = clips['good'][:len(clips['good']) // CLIP // 188 * 188 * 12]
        answer = lambda route, hit: (302, ('Location', f"/link-{hit}")) if route == 'one' else (404,) if hit > 1 else 'good' if route == 'link-3' else 'short'
    elif case == 'cut-off':  # the connection keeps breaking off, so the other copy takes over
        clips['short'] = clips['good'][:len(clips['good']) // CLIP // 188 * 188 * 8]
        answer = lambda route, hit: 'short!' if route == 'one' else 'good'
    elif case == 'gone-a-while':  # the only copy is missing for a bit in the middle of the show
        playlist = {'main': [('one', 'tsn', 'TSN HD')]}
        clips['short'] = clips['good'][:len(clips['good']) // CLIP // 188 * 188 * 8]
        answer = lambda route, hit: 'short' if hit == 1 else 'good' if datetime.now(timezone.utc) > start + timedelta(seconds=22) else (404,)
    elif case == 'redo':  # nothing comes in at all, so the next showing of the same episode is booked
        answer = lambda route, hit: (404,)
        settings = {'Dvr__AfterRecordingSeconds': '2'}
        length = 15
    elif case == 'plex':  # a finished recording is in the Plex folder within seconds, and Plex is told to look
        answer = lambda route, hit: 'good'
        (root / 'plex').mkdir()
        settings = {'Dvr__PlexExportRoot': str(root / 'plex'), 'Dvr__PlexServerUrl': 'http://127.0.0.1:9'}
        length = 25
    elif case == 'freeze':  # the DVR locks up in the middle of a recording, restarts itself and carries on
        answer = lambda route, hit: 'good'
        settings = {'Dvr__FrozenSeconds': '5', 'Dvr__TestFreezeAfterSeconds': '36'}  # 14 seconds into the show
        length = 60
    elif case in ('crash', 'broken-worker'):  # the DVR dies in the middle of a recording, is started again and carries on
        answer = lambda route, hit: 'good'
        settings = {'Dvr__TestCrashAfterSeconds' if case == 'crash' else 'Dvr__TestBreakAfterSeconds': '36'}  # 14 seconds into the show
        length = 60
    elif case == 'slow-guide':  # the provider takes ages over its guide just when a show starts
        playlist = {'main': [('one', 'tsn', 'TSN HD')]}
        answer = lambda route, hit: 'good'
        length = 30
    elif case == 'wrong-listing':  # just before the show the guide says something else is on, and is put right later
        playlist = {'main': [('one', 'tsn', 'TSN HD'), ('other', 'cbc', 'CBC')]}
        answer = lambda route, hit: 'good'
    elif case == 'disk-full':  # the recording space is used up for a while in the middle of a show
        playlist = {'main': [('one', 'tsn', 'TSN HD')]}
        answer = lambda route, hit: 'good'
    elif case == 'outage':  # the whole provider is down: don't go through every copy of the channel first
        playlist = {'main': [('one', 'tsn', 'TSN HD'), ('two', 'tsn', 'TSN'), ('three', 'tsn', 'TSN FHD'), ('four', 'tsn', 'TSN SD')], 'spare': TSN['spare']}
        answer = lambda route, hit: 'good' if route == 'spare' else (503,)
    elif case == 'ranking':  # the booked copy kept dropping lately: the steady one is on top on the Channels page and gets recorded
        playlist = {'main': [('one', 'tsn', 'TSN HD'), ('two', 'tsn', 'TSN')]}
        answer = lambda route, hit: 'good'
        length, lead = 20, 75  # the check before a show comes round every half minute, and not in the last one
        settings = {'Dvr__PreRollFeedCheck': 'true'}
    elif case == 'port-taken':  # another program has the port meant for the Plex channels
        playlist = {'main': [('one', 'tsn', 'TSN HD')]}
        answer = lambda route, hit: 'good'
        length = 20
        squatter = socket.create_server(('127.0.0.1', 0))
        settings = {'Dvr__PlexTunerPort': str(squatter.getsockname()[1])}
    elif case == 'breakdown':  # the recorder itself runs into an error in the middle of a show
        playlist = {'main': [('one', 'tsn', 'TSN HD')]}
        clips['short'] = clips['good'][:len(clips['good']) // CLIP // 188 * 188 * 10]
        answer = lambda route, hit: 'short' if hit == 1 else 'good'
    elif case == 'stopped':  # the owner makes the recording longer, then stops it after all
        playlist = {'main': [('one', 'tsn', 'TSN HD')]}
        answer = lambda route, hit: 'good'
        length = 12
    elif case == 'guide-gap':  # the next guide has nothing at all for the station, though the show is still on
        playlist = {'main': [('one', 'tsn', 'TSN HD'), ('other', 'cbc', 'CBC')]}
        answer = lambda route, hit: 'good'
        length = 25
    else:
        raise SystemExit(f'unknown case {case}')
    start = datetime.now(timezone.utc).replace(microsecond=0) + timedelta(seconds=lead)  # after the clips; several DVRs starting at once take a while
    provider = Provider(clips, playlist, answer, start, length, repeat=2400 if case == 'redo' else None)
    dvr = None
    try:
        dvr = Dvr(artifact, root, provider, settings)
        host = dvr.host
        if 'spare' in case or case == 'outage':
            host.request('PUT', '/backup-provider', {'name': 'Spare', 'playlistUrl': provider.url + '/spare/playlist', 'streams': 1})
            dvr.wait('SELECT channels FROM backup_provider', (), lambda r: r[0]['channels'] == 2, 12, 'backup list not read')
        if case == 'ranking':
            feeds = lambda: [f['name'] for f in host.request('GET', '/stations?search=tsn')['items'][0]['feeds']]
            need(feeds() == ['TSN HD', 'TSN'], f'without a history: {feeds()}')
            with contextlib.closing(sqlite3.connect(host.db, timeout=10, isolation_level=None)) as db:
                for name, drops in (('TSN HD', 12), ('TSN', 0)):
                    for evening in range(3):
                        for piece in range(drops + 1):
                            db.execute('INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) SELECT ?,?,id,?,?,? FROM channels WHERE name=?',
                                       (f'{name}{evening}', piece, int(time.time() * 1000), 3600 / (drops + 1), 'source-closed' if piece < drops else None, name))
            need(feeds() == ['TSN', 'TSN HD'], f'the copy that keeps dropping is still on top: {feeds()}')
        recording = dvr.book('TSN HD')
        if case == 'slow-guide':
            provider.trickle = int((start - datetime.now(timezone.utc)).total_seconds()) + 25
            host.request('POST', '/guide/refresh')
        elif case == 'wrong-listing':
            provider.listing = lambda shows: shows.replace('Show tsn', 'Curling')
            dvr.update_guide()
            dvr.wait('SELECT state,reason FROM jobs', (), lambda r: r[0]['reason'] == 'programme-channel-unavailable', 60, 'not refused')
            provider.listing = None
            dvr.update_guide()
        elif case == 'disk-full':
            dvr.wait('SELECT COUNT(*) n FROM recording_segments', (), lambda r: r[0]['n'] > 0, 60, 'never started')
            filler = host.media / 'filler.bin'
            with filler.open('wb') as file:
                file.truncate(3 * 1024**3)
            try:
                dvr.wait("SELECT COUNT(*) n FROM gaps WHERE cause='storage-limit-reached'", (), lambda r: r[0]['n'] > 0, 20, 'kept recording')
                time.sleep(4)
            finally:
                filler.unlink()
        elif case == 'stopped':
            job = host.rows('SELECT id FROM jobs')[0]['id']
            dvr.wait('SELECT COUNT(*) n FROM recording_segments', (), lambda r: r[0]['n'] > 0, 60, 'never started')
            host.request('PUT', f'/jobs/{job}/times', {'minutesAfter': 30})
            time.sleep(max(0, start.timestamp() + length + 4 - time.time()))
            need(host.rows('SELECT state FROM jobs')[0]['state'] == 'recording', 'it did not go on')
            host.request('POST', f'/jobs/{job}/stop')
            stopped = time.monotonic()
        elif case == 'breakdown':
            dvr.wait('SELECT COUNT(*) n FROM recording_segments', (), lambda r: r[0]['n'] > 0, 60, 'never started')
            with contextlib.closing(sqlite3.connect(host.db, timeout=10, isolation_level=None)) as db:
                db.execute('ALTER TABLE recording_epochs RENAME TO recording_epochs_away')
                try:
                    dvr.wait('SELECT state,reason FROM jobs', (), lambda r: r[0]['state'] not in ('recording',), 30, 'no breakdown')
                finally:
                    db.execute('ALTER TABLE recording_epochs_away RENAME TO recording_epochs')
        elif case == 'guide-gap':
            provider.listing = lambda shows: ''.join(part + '</programme>' for part in shows.split('</programme>') if 'channel="cbc"' in part)
            dvr.update_guide()
            need(host.rows("SELECT COUNT(*) n FROM guide_airings WHERE current=1")[0]['n'] == 1, 'the guide still lists the show')
        row, epochs = dvr.finished(recording)
        used = [(e['reason'], e['name'] or e['capture_channel_id'], round(e['seconds'], 1)) for e in epochs]
        # ranking: the check before the show closes one copy and then opens the other; this provider notices the closing a moment late.
        need(provider.peak == 1 or case == 'redo' or case in ('freeze', 'crash', 'broken-worker', 'ranking') and provider.peak == 2, f'{provider.peak} streams at once')
        total = sum(e['seconds'] for e in epochs)
        if case in ('frozen', 'silent'):
            need(len(epochs) == 2 and epochs[0]['name'] == 'TSN HD' and epochs[1]['name'] == 'TSN', f'no switch: {used}')
            need(epochs[1]['seconds'] >= 12, f'switched too late: {used}')
            joined(dvr, recording, total, 'converted' if case == 'silent' else None)
            need(host.rows('SELECT source_error FROM feed_capture_samples WHERE epoch=0')[0]['source_error'] == 'source-' + case, 'feed not marked down')
        elif case == 'scrambled':
            need(epochs[-1]['name'] == 'TSN' and epochs[-1]['seconds'] >= 25 and len(epochs) == 2, f'no switch: {used}')
            need(host.rows('SELECT source_error FROM feed_capture_samples WHERE epoch=0')[0]['source_error'] == 'source-unplayable', 'feed not marked down')
        elif case.startswith('frozen-'):
            gaps = host.rows('SELECT cause,end_ms-start_ms AS ms FROM gaps ORDER BY start_ms')
            still = sum(g['ms'] for g in gaps if g['cause'] == 'source-frozen') / 1000
            need(row['state'] == 'partial' and still >= 8, f'a still picture was saved as {row} with {gaps}: {used}')
            if case == 'frozen-still':  # worth a few tries, but what there is still gets saved
                need(2 <= len(epochs) <= 4 and total >= 38 and still >= 38 and len(gaps) == 1, f'{gaps} {used}')
            else:
                need(epochs[-1]['seconds'] >= 15 and len(epochs) == 2, f'stayed on the still picture: {used}')
                need((epochs[-1]['capture_channel_id'] == 'backup-provider') == (case == 'frozen-spare'), f'{used}')
        elif case == 'full':
            need(total >= 28 and any(e['reason'] == 'provider-wait' for e in epochs), f'gave up: {used}')
            warnings = host.request('GET', '/health/warnings')['warnings']
            need(any('refusing extra streams' in w['text'] for w in warnings), f'owner not told: {warnings}')
        elif case == 'spare':
            need(epochs[-1]['capture_channel_id'] == 'backup-provider' and epochs[-1]['seconds'] >= 20 and 'wrong' not in provider.hits, f'backup not used: {used} {provider.hits}')
            need(host.request('GET', '/backup-provider')['uses'] == 1, 'use not counted')
            need(host.rows('SELECT COUNT(*) n FROM sources')[0]['n'] == 1, 'the backup shows up as a provider')
        elif case == 'fresh-links':
            need(total >= 36 and [route for route in provider.hits if route.startswith('link')] == ['link-1', 'link-2', 'link-3'], f'links reused: {used} {provider.hits}')
            gaps = host.rows('SELECT cause,end_ms-start_ms AS ms FROM gaps')
            need(len(gaps) == 2, f'two drops, but {gaps}')
        elif case == 'slow-guide':
            # The update must have been under way all along, or this shows nothing.
            update = host.request('GET', '/guide/refresh')
            need(update['state'] == 'complete' and update['finishedMs'] / 1000 > start.timestamp() + 15, f'the guide update was not still running: {update}')
            began = host.rows('SELECT started_ms FROM recordings WHERE id=?', (recording,))[0]['started_ms']
            need(began and began / 1000 - start.timestamp() < 6 and total >= 20, f'the guide held up the recording: started {began and began / 1000 - start.timestamp()} s late, {row} {used}')
        elif case == 'wrong-listing':
            need(total >= 25, f'not recorded once the guide was right again: {row} {used}')
        elif case == 'disk-full':
            gaps = host.rows('SELECT cause,end_ms-start_ms AS ms FROM gaps')
            need(len(gaps) == 1 and 3000 < gaps[0]['ms'] < 14000 and total >= 25 and row['published_path'], f'did not go on once there was room: {row} {gaps} {used}')
        elif case == 'outage':
            need(epochs[-1]['capture_channel_id'] == 'backup-provider' and epochs[-1]['seconds'] >= 30, f'backup not used: {used}')
            need(sum(provider.hits.get(copy, 0) > 0 for copy in ('one', 'two', 'three', 'four')) == 2, f'tried every copy first: {provider.hits}')
        elif case == 'ranking':
            need(len(epochs) == 1 and epochs[0]['name'] == 'TSN' and total >= 15, f'recorded from the copy that keeps dropping: {used}')
        elif case == 'port-taken':
            need(row['state'] == 'complete' and total >= 15, f'{row} {used}')
            warnings = host.request('GET', '/health/warnings')['warnings']
            need(any('port' in w['text'] and 'Plex' in w['text'] for w in warnings), f'owner not told: {warnings}')
        elif case == 'breakdown':
            gaps = host.rows('SELECT cause,end_ms-start_ms AS ms FROM gaps')
            need(total >= 28 and row['state'] == 'partial' and row['published_path'], f'gave up: {row} {used}')
            need([g['cause'] for g in gaps] == ['recorder-error'] and 0 < gaps[0]['ms'] < 15000, f'gap: {gaps}')
        elif case == 'stopped':
            need(row['state'] == 'complete' and row['published_path'] and length <= total <= length + 9 and time.monotonic() - stopped < 25, f'{row} {used}')
        elif case == 'guide-gap':
            need(total >= 18, f'not recorded: {row} {used}')
        elif case == 'cut-off':
            need(epochs[-1]['name'] == 'TSN' and epochs[-1]['seconds'] >= 15 and provider.hits['one'] == 2, f'no switch: {used} {provider.hits}')
        elif case == 'gone-a-while':
            need(epochs[-1]['seconds'] >= 15, f'gave up: {used} {row}')
        elif case == 'redo':
            need(row['state'] == 'failed', f'{row}')
            booked = dvr.wait('SELECT j.state,j.start_ms,b.recording_id FROM redo_bookings b JOIN jobs j ON j.id=b.job_id', (), lambda r: True, 30, 'nothing booked again')
            need(len(booked) == 1 and booked[0]['recording_id'] == recording and booked[0]['state'] == 'scheduled', f'{booked}')
            need(booked[0]['start_ms'] == int((start + timedelta(seconds=2400)).timestamp() * 1000), 'booked another episode')
        elif case == 'plex':
            ended = time.monotonic()
            dvr.wait("SELECT filename,bytes FROM plex_exports WHERE state='delivered'", (), lambda r: True, 40, 'not in Plex')
            # The file made while recording goes only once the finished one is there, so for a moment there are two.
            waited = time.monotonic() + 10
            while len(files := [f for f in (root / 'plex').rglob('*') if f.is_file()]) > 1 and time.monotonic() < waited:
                time.sleep(0.2)
            need(len(files) == 1 and files[0].suffix == '.mkv' and seconds_of(files[0]) > 20, f'{files}')
            print(f'in Plex after {time.monotonic() - ended:.0f} s', file=sys.stderr)
        elif case in ('freeze', 'crash', 'broken-worker'):
            need(total >= 25 and len(epochs) == 2, f'did not carry on: {used}')
            need(len(json.loads((host.state / 'self-restarts.json').read_text())) == 1, 'restarted more than once')
            warnings = host.request('GET', '/health/warnings')['warnings']
            need(any('restarted itself' in w['text'] for w in warnings), f'owner not told: {warnings}')
        elif case == 'spare-dies':
            where = [e['capture_channel_id'] == 'backup-provider' for e in epochs if e['seconds'] >= 5]
            need(where[0] and not where[-1] and total >= 25, f'did not return to the main provider: {used}')
        text = ''.join(log.read_text(errors='replace') for log in root.glob('host-*.log'))
        need(provider.url not in text, 'the log shows a provider address')
        return {'case': case, 'state': row['state'], 'pieces': used}
    except Exception:
        print(case, json.dumps(provider.hits), file=sys.stderr)
        for log in sorted(root.glob('host-*.log')):
            print(log.read_text(errors='replace')[-3500:], file=sys.stderr)
        raise
    finally:
        if dvr is not None:
            fixture.stop(dvr.host.p)
            if case in ('freeze', 'crash', 'broken-worker'):
                stop_listener(dvr.host.origin)
            for stream in dvr.host.logs:
                stream.close()
        provider.server.shutdown()


CASES = ('fresh-links', 'cut-off', 'gone-a-while', 'frozen', 'frozen-alone', 'frozen-still', 'frozen-spare', 'scrambled', 'silent', 'full', 'spare', 'spare-dies', 'freeze', 'crash', 'broken-worker', 'redo', 'plex', 'slow-guide', 'guide-gap', 'wrong-listing', 'breakdown', 'disk-full', 'outage', 'port-taken', 'ranking', 'stopped')

if __name__ == '__main__':
    fixture.memory_guard()
    package, names = Path(sys.argv[1]).resolve(), sys.argv[2:]
    if len(names) == 1:
        fixture.SCRATCH.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix='dvr-iptv-', dir=fixture.SCRATCH, ignore_cleanup_errors=True) as folder:
            print(json.dumps(run(package, Path(folder), names[0])))
    else:
        jobs = [(name, subprocess.Popen([sys.executable, __file__, str(package), name], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)) for name in names or CASES]
        failed = 0
        for name, job in jobs:
            out, err = job.communicate(timeout=240)
            print(out.strip() if job.returncode == 0 else f'FAIL {name}\n{err[-5000:]}')
            failed += job.returncode != 0
        sys.exit(1 if failed else 0)
