"""A bad evening on one throwaway DVR (about two minutes): six shows at once on six stations while feeds die, stutter and freeze.
Four are recorded and the others refused, never more than four streams run, someone watching never costs a recording and nothing is deleted.
Then its settings are backed up, changed and put back with one restore through a real restart.
Usage: python tests/busy-live.py <folder holding Dvr.Host.dll>"""
import importlib.util
import json
import sys
import tempfile
import time
import urllib.error
import urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path

spec = importlib.util.spec_from_file_location('iptv_live', Path(__file__).with_name('iptv-live.py'))
iptv = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = iptv
spec.loader.exec_module(iptv)
fixture, need = iptv.fixture, iptv.need
STATIONS = {'a': 'CBC', 'b': 'CTV', 'c': 'Treehouse', 'd': 'Much', 'e': 'Global', 'f': 'TSN'}  # known stations, so that Plex gets them too


def files(folder):
    # .working is the DVR's own scratch space.
    return {str(p.relative_to(folder)): p.stat().st_size for p in folder.rglob('*') if p.is_file() and '.working' not in p.parts}


def run(package, root):
    clips = {'good': iptv.make(root / 'good.ts'), 'frozen': iptv.make(root / 'frozen.ts', picture='color=c=gray:size=640x360:rate=25')}
    clips['short'] = clips['good'][:len(clips['good']) // iptv.CLIP // 188 * 188 * 8]
    playlist = {'main': [(f'{key}{n}', key, name + (' HD' if n == 1 else '')) for key, name in STATIONS.items() for n in (1, 2)], 'spare': []}
    # CTV keeps breaking off, Treehouse is dead and Much's picture freezes. Their second copies are fine.
    bad = {'b1': 'short!', 'c1': (404,), 'd1': 'frozen'}
    start = datetime.now(timezone.utc).replace(microsecond=0) + timedelta(seconds=25)
    provider = iptv.Provider(clips, playlist, lambda route, hit: bad.get(route, 'good'), start, 50)
    tuner = fixture.port()
    dvr = None
    try:
        dvr = iptv.Dvr(package, root, provider, {'Dvr__PlexChannels': 'true', 'Dvr__PlexTunerPort': str(tuner), 'Dvr__PlexServerUrl': 'http://127.0.0.1:9'})
        host = dvr.host
        mine = host.media / 'Other' / 'holiday.mkv'
        mine.parent.mkdir(parents=True, exist_ok=True)
        mine.write_bytes(b'mine' * 1000)
        booked, refused = {}, []
        for key, name in STATIONS.items():
            try:
                booked[key] = dvr.book(name + ' HD')
            except AssertionError as error:
                need('booking refused' in str(error), str(error))
                refused.append(name)
        need(len(booked) == 4 and refused == ['Global', 'TSN'], f'booked {list(booked)}, refused {refused}')
        dvr.wait("SELECT COUNT(*) n FROM jobs WHERE state='recording'", (), lambda r: r[0]['n'] == 4, 60, 'not all four started')
        time.sleep(12)
        lineup = {row['GuideName']: row['URL'] for row in json.load(urllib.request.urlopen(f'http://127.0.0.1:{tuner}/lineup.json', timeout=10))}
        watched = next((url for name, url in lineup.items() if name.startswith('Global')), None)
        need(watched, f'Global is not in the Plex lineup {list(lineup)}')
        try:
            with urllib.request.urlopen(watched, timeout=20) as answer:
                raise AssertionError(f'a fifth stream was handed out: {answer.status}')
        except urllib.error.HTTPError as error:
            need(error.code == 503, f'the tuner answered {error.code}')
        seen = {}
        for key, recording in booked.items():
            row, epochs = dvr.finished(recording)
            seen[STATIONS[key]] = (row['state'], [(e['reason'], e['name'], round(e['seconds'])) for e in epochs])
            need(sum(e['seconds'] for e in epochs) >= 28, f'{STATIONS[key]} lost too much: {seen}')
            need(key not in 'bcd' or epochs[-1]['name'] == STATIONS[key], f'no switch to the good copy: {seen}')
        need(provider.peak <= 4, f'{provider.peak} streams at once')
        dvr.wait("SELECT COUNT(*) n FROM ingest_leases WHERE state IN ('active','draining')", (), lambda r: r[0]['n'] == 0, 20, 'streams left open')
        before = files(host.media)
        need(before[str(mine.relative_to(host.media))] == 4000, 'a file of the owner changed')
        lines = {line['id']: line for line in host.request('GET', '/health/everything')['lines']}
        need(lines['recent']['state'] == 'ok' and lines['recorder']['state'] == 'ok', f'{lines}')

        # Back up, change things, put it back.
        host.request('PUT', '/app-settings', {'BackupFolder': str(root / 'copies'), 'TimeZone': 'America/Toronto'})
        copy = host.request('POST', '/own-backups')['items'][0]['name']
        host.request('PUT', '/helpers/redo', {'enabled': False})
        host.request('PUT', '/app-settings', {'TimeZone': 'America/Vancouver'})
        host.request('POST', '/own-backups/restore', {'name': copy})
        time.sleep(3)
        until = time.monotonic() + 50
        while True:
            try:
                if host.request('GET', '/own-backups')['restoredMs']:
                    break
            except OSError:
                pass
            need(time.monotonic() < until, 'the DVR did not come back from the restore')
            time.sleep(.5)
        need(host.request('GET', '/helpers')['redo'] is True, 'the change is still there after the restore')
        settings = json.loads((host.state / 'config.json').read_text(encoding='utf-8-sig'))
        need('America/Toronto' in json.dumps(settings), f'settings not restored: {settings}')
        need(host.rows("SELECT COUNT(*) n FROM recordings WHERE has_media=1 AND deletion_state='none'")[0]['n'] == 4, 'recordings went missing')
        # The copy may have been made while recordings were still being put together. They must all end up as one good file.
        done = dvr.wait('SELECT published_path AS path FROM recordings WHERE has_media=1', (), lambda rows: len(rows) == 4 and all(r['path'] and (host.media / r['path']).is_file() for r in rows), 60, 'not every recording became a file')
        need(all(iptv.seconds_of(host.media / r['path']) >= 28 for r in done), 'a finished file is too short')
        after = files(host.media)
        need(all(after.get(name) == size for name, size in before.items()), f'files changed: {set(before.items()) - set(after.items())}')
        need(len(host.request('GET', '/own-backups')['items']) == 2, 'no copy was made of what was there before the restore')
        return {'passed': True, 'refused': refused, 'peak': provider.peak, 'recorded': seen, 'filesKept': len(before)}
    except Exception:
        print(json.dumps(provider.hits), file=sys.stderr)
        if dvr is not None:
            for table, columns in (('jobs', 'title,state,reason'), ('recordings', 'title,status,capture_phase,published_path'), ('ingest_leases', '*'), ('finalization_outputs', '*'), ('recording_joins', '*'), ('own_backups', '*')):
                print(table, json.dumps(dvr.host.rows(f'SELECT {columns} FROM {table}')), file=sys.stderr)
            print('files', json.dumps([(str(f.relative_to(root)), f.stat().st_size, f.stat().st_ino, f.stat().st_mtime) for f in host.media.rglob('*.mkv')]), file=sys.stderr)
        for log in sorted(root.glob('host-*.log')):
            print(log.read_text(errors='replace')[-2500:], file=sys.stderr)
        raise
    finally:
        if dvr is not None:
            fixture.stop(dvr.host.p)
            iptv.stop_listener(dvr.host.origin)
            for stream in dvr.host.logs:
                stream.close()
        provider.server.shutdown()


if __name__ == '__main__':
    fixture.memory_guard()
    fixture.SCRATCH.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='dvr-busy-', dir=fixture.SCRATCH, ignore_cleanup_errors=True) as folder:
        print(json.dumps(run(Path(sys.argv[1]).resolve(), Path(folder)), indent=1))
