"""Booking through the MCP tool (call.py, as an assistant uses it) on one throwaway DVR, in about a minute.
Usage: python tests/mcp-booking-live.py <folder holding Dvr.Host.dll>
DVR_TEST_MCP names the installation that holds tools/dvr-mcp and .tools/dvr-mcp-runtime."""
import importlib.util
import json
import os
import secrets
import subprocess
import sys
import tempfile
import threading
import uuid
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

spec = importlib.util.spec_from_file_location('mcp_booking_fixture', Path(__file__).with_name('core-flow-live.py'))
fixture = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = fixture
spec.loader.exec_module(fixture)
need = fixture.need
INSTALLED = Path(os.environ.get('DVR_TEST_MCP') or sys.exit('Set DVR_TEST_MCP first; the top of this file says to what.'))
# (channel, guide key), and what the guide lists: (guide key, title, hours from now, episode number).
CHANNELS = [('Law One HD', 'one'), ('Law One FHD', 'one'), ('Law Two', 'two'), ('Law Three', 'three')]
SHOWS = [('one', 'Case Files', 3, 5), ('two', 'Case Files', 3, 5), ('three', 'Case Files', 3, 6), ('one', 'Late News', 8, 1)]


class Provider(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        hour = datetime.now(timezone.utc).replace(minute=0, second=0, microsecond=0)
        at = lambda h: (hour + timedelta(hours=h)).strftime('%Y%m%d%H%M%S +0000')
        body = {
            '/list.m3u': '#EXTM3U\n' + ''.join(f'#EXTINF:-1 tvg-id="{key}",{name}\nhttp://127.0.0.1:{self.server.server_port}/{n}.ts\n' for n, (name, key) in enumerate(CHANNELS)),
            '/guide.xml': '<tv>' + ''.join(f'<channel id="{key}"><display-name>{key}</display-name></channel>' for key in ('one', 'two', 'three')) + ''.join(
                f'<programme channel="{key}" start="{at(h)}" stop="{at(h + 1)}"><title>{title}</title><episode-num system="xmltv_ns">0.{number - 1}.</episode-num></programme>' for key, title, h, number in SHOWS) + '</tv>',
        }.get(self.path)
        self.send_response(200 if body else 404)
        self.end_headers()
        self.wfile.write((body or '').encode())


def run(package, root):
    with ThreadingHTTPServer(('127.0.0.1', 0), Provider) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        url = f'http://127.0.0.1:{server.server_port}'
        host = fixture.Host(package, root, {**fixture.child_env(), 'Dvr__MaxConcurrentIngests': '4', 'Dvr__LocalMcpEnabled': 'true', 'Dvr__SonarrConfigPath': str(root / 'none.xml')})
        scratch = {**os.environ, 'TEMP': str(root), 'TMP': str(root), 'TMPDIR': str(root)}

        def mcp(tool, **arguments):
            done = subprocess.run([str(INSTALLED / '.tools/dvr-mcp-runtime/Scripts/python.exe'), '-B', str(INSTALLED / 'tools/dvr-mcp/call.py'), '--scope', 'full',
                                   '--base-url', host.origin, '--state-root', str(host.state)], input=json.dumps({'tool': tool, 'arguments': arguments}).encode(), env=scratch, capture_output=True, timeout=60)
            answer = json.loads(done.stdout)
            print(tool, json.dumps(answer.get('structuredContent', answer)), file=sys.stderr)
            need('structuredContent' in answer, f'{tool}: {answer}')
            return answer['structuredContent']
        try:
            host.start()
            password = secrets.token_urlsafe(30)
            host.token = host.request('GET', '/csrf')['csrfToken']
            host.request('POST', '/setup', {'username': 'mcp', 'password': password, 'bootstrapCapability': (host.state / 'setup-capability.txt').read_text().strip()})
            host.request('POST', '/session', {'username': 'mcp', 'password': password})
            source = host.request('POST', '/sources', {'name': 'Fixture', 'playlistUrl': url + '/list.m3u', 'epgUrl': url + '/guide.xml', 'enabled': True})['id']
            host.request('POST', f'/sources/{source}/imports')
            host.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1024**3, 'quotaBytes': 3 * 1024**3, 'approveStorageRoot': True, 'approveStoragePolicy': True, 'expectedStorageRoot': str(host.media)})
            # The MCP acts for one account, named in the DVR's own settings.
            user = host.rows('SELECT id,auth_version FROM users')[0]
            fixture.stop(host.p)
            host.env.update(Dvr__LocalMcpScope='full', Dvr__LocalMcpActorUserId=user['id'], Dvr__LocalMcpActorAuthVersion=str(user['auth_version']))
            host.start()
            actor = mcp('control_capabilities')['actorUserId']

            def selection(channel, title='Case Files'):
                row = host.rows('SELECT c.id feed,a.id airing FROM channels c JOIN source_guides g ON g.guide_key=c.guide_key JOIN guide_airings a ON a.guide_id=g.id AND a.current=1 WHERE c.name=? AND a.title=?', (channel, title))
                need(len(row) == 1, f'{channel}: {row}')
                return dict(expected_actor_user_id=actor, airing_id=row[0]['airing'], feed_id=row[0]['feed'], pre_padding_seconds=60, post_padding_seconds=120,
                            activate_feed=True, acknowledge_unverified_compatibility=True, acknowledge_late_start=False)

            def commit(chosen, versions, key=None):
                return mcp('commit_recording_intent', **chosen, client_intent_key=key or str(uuid.uuid4()),
                           expected_catalogue_version=versions['catalogueVersion'], expected_settings_version=versions['settingsVersion'])

            jobs = lambda: host.rows("SELECT id FROM jobs WHERE state='scheduled'")
            first = selection('Law One HD')
            review = mcp('recording_readiness', **first)
            need(review.get('confirmationAllowed') is True, f'first booking not allowed: {review}')
            key = str(uuid.uuid4())
            booked = commit(first, review, key)
            need(booked.get('state') == 'committed' and commit(first, review, key) == booked, f'first booking: {booked}')

            # Asking again about a booked show, or booking it again, gets the reason instead of an unreadable answer.
            for channel in ('Law One HD', 'Law One FHD', 'Law Two'):
                again = selection(channel)
                review = mcp('recording_readiness', **again)
                need(review.get('confirmationAllowed') is False and review.get('blockers'), f'{channel}: {review}')
                fresh = commit(again, review if 'catalogueVersion' in review else mcp('recording_readiness', **selection('Law One HD', 'Late News')))
                need(fresh.get('state') == 'refused', f'{channel}: {fresh}')
            need(len(jobs()) == 1, 'the same episode was booked twice')

            # Another episode at the same time is a show of its own.
            other = selection('Law Three')
            need(commit(other, mcp('recording_readiness', **other)).get('state') == 'committed' and len(jobs()) == 2, 'another episode was refused')
            return {'passed': True}
        finally:
            fixture.stop(host.p)
            for log in host.logs:
                log.close()
            server.shutdown()


if __name__ == '__main__':
    fixture.memory_guard()
    with tempfile.TemporaryDirectory(prefix='dvr-mcp-booking-', dir=fixture.SCRATCH, ignore_cleanup_errors=True) as folder:
        print(json.dumps(run(Path(sys.argv[1]).resolve(), Path(folder))))
