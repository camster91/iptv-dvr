"""Synthetic authenticated Find contract tests; stdlib, real Windows DPAPI.
Run explicitly: python tests/core-find-http.py CANDIDATE
No production state, provider accounts, stream probes or UI changes.
"""
from __future__ import annotations

from contextlib import closing
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import sqlite3
import sys
import tempfile
import threading
import unittest
import urllib.error
import urllib.parse
import urllib.request
from typing import Any, cast
from xml.sax.saxutils import escape

SPEC = importlib.util.spec_from_file_location('find_identity_fixture', Path(__file__).with_name('feed-identity-http.py'))
assert SPEC is not None and SPEC.loader is not None
identity: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(identity)
REPO = Path(__file__).resolve().parents[1]
SCRATCH = Path(os.environ.get('DVR_TEST_SCRATCH') or tempfile.gettempdir()).resolve()
DAY = 86400000
ARTIFACT: Path


def need(value: Any, message: str) -> None:
    if not value:
        raise AssertionError(message)


class FindHost(identity.Host):
    # Narrow local override: legacy fixture remains untouched. In particular a
    # missing route's HTML/empty response must produce an assertion, not JSON failure.
    def request(self, method: str, path: str, payload: Any = None) -> tuple[int, Any]:
        headers = {'Origin': self.origin, 'X-DVR-CSRF': self.token, 'Content-Type': 'application/json'}
        data = None if method == 'GET' else (b'' if payload is None else json.dumps(payload).encode())
        return self.send(self.opener, method, path, data, headers)

    def send(self, opener: Any, method: str, path: str, data: bytes | None = None,
             headers: dict[str, str] | None = None) -> tuple[int, Any]:
        request = urllib.request.Request(self.origin + '/api/v1' + path, method=method, data=data, headers=headers or {})
        try:
            response = opener.open(request, timeout=15)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            raw = response.read(1048577)
            need(len(raw) <= 1048576, 'HTTP response exceeds fixture bound')
            try:
                body: Any = json.loads(raw) if raw else None
            except (ValueError, UnicodeDecodeError):
                body = None
            return cast(int, response.status), body


class Fixture:
    def __init__(self) -> None:
        self.now = datetime.now(timezone.utc).replace(microsecond=0)
        self.base = ''
        self.renamed = False
        self.ongoing_end: datetime | None = None
        self.hits: dict[str, int] = {}
        self.lock = threading.Lock()
        # (guide, physical URL token, display name). Aliases are declarations,
        # not separate physical choices. All URLs are synthetic and never opened.
        self.feeds = [('shared', f'variant-{i:02}', f'Cedar East {i:02}') for i in range(60)]
        self.feeds += [('shared', 'variant-00', 'Cedar East Alias'),
                       ('regional', 'regional', 'Cedar West'),
                       ('shifted', 'shifted', 'Cedar +1'),
                       ('garden', 'garden', 'Garden Television'),
                       ('missing', 'unguided', 'Garden Hour'),
                       ('past', 'past', 'Past Television')]
        # source, guide, title, start offset minutes, duration minutes
        self.airings = [('one', 'shared', 'Cedar News', -10, 30),
                        ('one', 'shared', 'Cedar News', 360, 30),
                        ('one', 'shared', 'Cedar News', 420, 30),
                        ('one', 'regional', ' cedar news ', 360, 30),
                        ('one', 'shifted', 'CEDAR NEWS', 420, 30),
                        ('one', 'garden', 'Garden Hour', 360, 30),
                        ('one', 'past', 'Past Only', -120, 30),
                        ('two', 'shared', 'Cedar News', 360, 30)]

    def stamp(self, minutes: int) -> str:
        return (self.now + timedelta(minutes=minutes)).strftime('%Y%m%d%H%M%S +0000')

    def playlist(self, source: str) -> bytes:
        rows = self.feeds if source == 'one' else [('shared', 'source-two', 'Cedar Other Source')]
        text = '#EXTM3U\n'
        for guide, token, name in rows:
            if self.renamed:
                name = 'Updated ' + name
            text += (f'#EXTINF:-1 tvg-id="{guide}" group-title="News, East" tvg-language="en-CA" tvg-quality="FHD",{name}\n'
                     f'{self.base}/stream/{token}.ts?auth=fixture-secret-marker\n')
        return text.encode()

    def xml(self, source: str) -> bytes:
        parts = ['<tv>']
        for owner, guide, title, start, duration in self.airings:
            if owner == source:
                stop = (self.ongoing_end.strftime('%Y%m%d%H%M%S +0000')
                        if self.ongoing_end is not None and owner == 'one' and guide == 'shared' and start == -10
                        else self.stamp(start + duration))
                parts.append(f'<programme channel="{guide}" start="{self.stamp(start)}" stop="{stop}"><title>{escape(title)}</title><category>Series</category></programme>')
        return (''.join(parts) + '</tv>').encode()

    def counts(self) -> dict[str, int]:
        with self.lock:
            return dict(self.hits)


def handler(fixture: Fixture) -> type[BaseHTTPRequestHandler]:
    class Metadata(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: Any) -> None:
            pass

        def do_GET(self) -> None:
            path = self.path.split('?')[0]
            with fixture.lock:
                fixture.hits[path] = fixture.hits.get(path, 0) + 1
            body = None
            for source in ('one', 'two'):
                if path == f'/{source}.m3u':
                    body = fixture.playlist(source)
                elif path == f'/{source}.xml':
                    body = fixture.xml(source)
            self.send_response(200 if body is not None else 410)
            self.send_header('Content-Length', str(len(body or b'')))
            self.end_headers()
            if body is not None:
                try:
                    self.wfile.write(body)
                except (BrokenPipeError, ConnectionResetError):
                    pass
    return Metadata


class FindTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(prefix='dvr-verify-core-find-', dir=SCRATCH)
        self.addCleanup(self.temp.cleanup)
        self.fixture = Fixture()
        self.server = ThreadingHTTPServer(('127.0.0.1', 0), handler(self.fixture))
        self.server.daemon_threads = True
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.addCleanup(self.close_server)
        self.fixture.base = f'http://127.0.0.1:{self.server.server_port}'
        self.host: Any = FindHost(ARTIFACT, Path(self.temp.name))
        self.addCleanup(self.host.stop)
        self.host.start()
        self.host.authenticate('fixture-admin', secrets.token_urlsafe(24))
        self.sources = {name: self.source(name) for name in ('one', 'two')}
        self.from_ms = int(self.fixture.now.timestamp() * 1000)

    def close_server(self) -> None:
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)
        need(not any(path.startswith('/stream/') for path in self.fixture.counts()), 'Find fixture fetched a stream route')

    def source(self, name: str) -> str:
        status, body = self.host.request('POST', '/sources', {
            'name': 'Source ' + name, 'playlistUrl': self.fixture.base + '/' + name + '.m3u',
            'epgUrl': self.fixture.base + '/' + name + '.xml', 'enabled': True})
        need(status == 201 and isinstance(body, dict), 'Prerequisite: actual source POST failed')
        source = body['id']
        need(self.host.import_source(source)[0] == 200, 'Prerequisite: actual metadata import failed')
        return source

    def query(self, path: str = '/find', /, **values: Any) -> str:
        return path + ('?' + urllib.parse.urlencode(values) if values else '')

    def safe(self, value: Any) -> None:
        if isinstance(value, dict):
            for key, item in value.items():
                normalized = key.replace('_', '').lower()
                need(not any(word in normalized for word in ('url', 'streamref', 'digest', 'hmac', 'secret', 'fingerprint', 'episodekey', 'identityalias')), 'Find DTO exposes private identity or transport metadata')
                self.safe(item)
        elif isinstance(value, list):
            for item in value:
                self.safe(item)
        elif isinstance(value, str):
            need(self.fixture.base not in value and 'fixture-secret-marker' not in value and 'db:' not in value, 'Find DTO contains a private value')

    def get(self, path: str) -> dict[str, Any]:
        status, body = self.host.request('GET', path)
        need(status != 404, 'find-route-missing: authenticated Find route returned HTTP 404')
        need(status == 200 and isinstance(body, dict), 'Find GET must return HTTP 200 JSON object')
        self.safe(body)
        for key in ('items', 'nextCursor', 'catalogueVersion'):
            need(key in body, 'Find page missing required envelope field')
        need(isinstance(body['items'], list), 'Find items must be an array')
        need(body['nextCursor'] is None or isinstance(body['nextCursor'], str) and 0 < len(body['nextCursor']) <= 8192, 'Invalid cursor envelope')
        return body

    def pages(self, path: str, limit: int, **values: Any) -> tuple[list[dict[str, Any]], dict[str, Any]]:
        all_items: list[dict[str, Any]] = []
        seen: set[str] = set()
        first: dict[str, Any] = {}
        for _ in range(100):
            page = self.get(self.query(path, limit=limit, **values))
            if not first:
                first = page
            need(len(page['items']) <= limit, 'Server page exceeds requested bound')
            need(page['catalogueVersion'] == first['catalogueVersion'], 'Pagination changed catalogue version')
            if 'window' in first:
                need(page.get('window') == first['window'], 'Cursor failed to freeze window')
            all_items.extend(page['items'])
            cursor = page['nextCursor']
            if cursor is None:
                need(len({item['id'] for item in all_items}) == len(all_items), 'Pagination repeats public IDs')
                return all_items, first
            need(cursor not in seen, 'Pagination repeats cursor')
            seen.add(cursor)
            values['cursor'] = cursor
        raise AssertionError('Pagination did not terminate within fixture bound')

    def groups(self) -> list[dict[str, Any]]:
        return self.pages('/find', 1)[0]

    def cedar(self) -> dict[str, Any]:
        return next(item for item in self.groups() if item['title'].strip().lower() == 'cedar news')

    def airings(self) -> list[dict[str, Any]]:
        return self.pages('/find/groups/' + self.cedar()['id'] + '/airings', 1)[0]

    def error(self, path: str, status: int = 422, code: str | None = None) -> None:
        actual, body = self.host.request('GET', path)
        need(actual == status and isinstance(body, dict), 'Find rejection must have expected status and JSON body')
        need(re.fullmatch(r'[a-z][a-z0-9-]{0,79}', str(body.get('code', ''))) is not None, 'Find rejection needs finite safe code')
        if code:
            need(body['code'] == code, 'Find rejection has incorrect code')
        self.safe(body)

    def snapshot(self) -> dict[str, Any]:
        # Authentication intentionally renews sessions on GET. Exclude only the
        # sessions table; compare every other owned table, including settings,
        # projections, sources, secrets, jobs, rules and future intent tables.
        with closing(sqlite3.connect(self.host.db.resolve().as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
            db.execute('BEGIN')
            tables = [row[0] for row in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name<>'sessions' ORDER BY name")]
            return {name: sorted(db.execute('SELECT * FROM "' + name.replace('"', '""') + '"').fetchall(), key=repr) for name in tables}

    def test_group_before_paging_current_window_and_no_guide_exclusion(self) -> None:
        groups = self.groups()
        need([row['title'].strip().lower() for row in groups] == ['cedar news', 'garden hour'], 'Group-before-pagination must return Cedar then Garden exactly once')
        expected = [row for row in self.fixture.airings if row[2].strip().lower() == 'cedar news' and row[3] + row[4] > 0]
        cedar = groups[0]
        need(cedar['airingCount'] == len(expected), 'Display group must count canonical airings, not physical variants')
        need(cedar['nextStartUtcMs'] == min(self.from_ms + row[3] * 60000 for row in expected), 'Ongoing airing must remain discoverable')
        need(all({'id', 'title', 'category', 'nextStartUtcMs', 'airingCount'} <= row.keys() for row in groups), 'Group DTO incomplete')
        searched = self.get(self.query(search='  gArDeN hOuR  '))
        need(len(searched['items']) == 1, 'Normalized known-title search must return one programme group')
        detail = self.pages('/find/groups/' + searched['items'][0]['id'] + '/airings', 10)[0]
        feeds = self.pages('/find/airings/' + detail[0]['id'] + '/feeds', 3)[0]
        need(len(feeds) == len({token for guide, token, _ in self.fixture.feeds if guide == 'garden'}), 'Unguided same-name feed leaked into known-title choices')
        need(not self.get(self.query(search="' OR 1=1 --"))['items'], 'Search must remain literal')
        window = self.get(self.query(fromUtcMs=self.from_ms, toUtcMs=self.from_ms + 7 * DAY))['window']
        need(window == {'fromUtcMs': self.from_ms, 'toUtcMs': self.from_ms + 7 * DAY}, 'Exact seven-day window must be accepted')

    def test_distinct_airings_source_scope_and_complete_physical_feed_paging(self) -> None:
        airings = self.airings()
        expected = [row for row in self.fixture.airings if row[2].strip().lower() == 'cedar news' and row[3] + row[4] > 0]
        need(len(airings) == len(expected), 'Regional/+1/different-time/cross-source airings were collapsed')
        actual_windows = sorted((row['sourceName'], row['startUtcMs'], row['endUtcMs']) for row in airings)
        need(actual_windows == sorted(('Source ' + source, self.from_ms + start * 60000, self.from_ms + (start + duration) * 60000) for source, _, _, start, duration in expected), 'Airing contexts or exact windows changed')
        physical = len({token for guide, token, _ in self.fixture.feeds if guide == 'shared'})
        for airing in airings:
            need({'id', 'title', 'startUtcMs', 'endUtcMs', 'episodeIdentityVerified', 'feedCount', 'sourceName'} <= airing.keys(), 'Airing DTO incomplete')
            need(airing['episodeIdentityVerified'] is False, 'Unverified cross-guide/source title must not become verified episode identity')
            path = '/find/airings/' + airing['id'] + '/feeds'
            first = self.get(path)
            count = physical if airing['sourceName'] == 'Source one' and airing['feedCount'] == physical else 1
            need(airing['feedCount'] == count and first['totalCount'] == count, 'Feed count must count exact physical source-guide choices')
            need(len(first['items']) == min(3, count), 'Feed default must lazily return three choices')
            feeds, page = self.pages(path, 20)
            need(len(feeds) == count and page['totalCount'] == count, 'Feed pagination dropped physical variants or repeated aliases')
            need(all(row['sourceName'] == airing['sourceName'] for row in feeds), 'Same guide key leaked feeds across source namespace')
            need(all({'id', 'name', 'sourceName', 'groupTitle', 'language', 'advertisedQuality', 'enabled'} <= row.keys() for row in feeds), 'Feed DTO incomplete')
            need(all(row['enabled'] is True and row['language'] == 'en-CA' and row['advertisedQuality'] == 'FHD' and row['groupTitle'] == 'News, East' for row in feeds), 'Raw advertised metadata or default enabled state lost')
            need(self.pages(path, 20)[0] == feeds, 'Feed order is not deterministic')

    def test_exact_airing_and_feed_reads_survive_paging(self) -> None:
        before = self.snapshot()
        hits = self.fixture.counts()
        airings_path = '/find/groups/' + self.cedar()['id'] + '/airings'
        airings, first = self.pages(airings_path, 1)
        airing = next(item for item in airings if item['feedCount'] > 3 and item['id'] != first['items'][0]['id'])
        window = first['window']
        exact_path = airings_path + '/' + airing['id']
        exact = self.get(self.query(exact_path, **window))
        need(exact['items'] == [airing] and exact['nextCursor'] is None and exact['window'] == window,
             'Exact lookup did not return the selected airing outside the first page')

        feeds_path = '/find/airings/' + airing['id'] + '/feeds'
        feeds, first_feeds = self.pages(feeds_path, 3, **window)
        feed = feeds[3]
        selected = self.get(self.query(feeds_path + '/' + feed['id'], **window))
        need(selected['items'] == [feed] and selected['nextCursor'] is None and
             selected['totalCount'] == first_feeds['totalCount'], 'Exact feed lookup lost a later-page selection')

        garden = next(item for item in self.groups() if item['title'] == 'Garden Hour')
        self.error('/find/groups/' + garden['id'] + '/airings/' + airing['id'], 404, 'find-airing-not-found')
        garden_airing = self.get('/find/groups/' + garden['id'] + '/airings')['items'][0]
        self.error('/find/airings/' + garden_airing['id'] + '/feeds/' + feed['id'], 404, 'find-feed-not-found')
        end = airing['endUtcMs']
        self.error(self.query(exact_path, fromUtcMs=end, toUtcMs=end + DAY), 404, 'find-airing-not-found')
        self.error(self.query(exact_path, limit=1, cursor=first['nextCursor']), 422, 'find-cursor-invalid')
        need(self.host.send(urllib.request.build_opener(), 'GET', exact_path)[0] == 401,
             'Exact lookup must require authentication')
        need(self.snapshot() == before and self.fixture.counts() == hits,
             'Exact lookup modified the catalogue or contacted the provider')

    def test_recording_library_search_spans_pages_and_preserves_scope(self) -> None:
        with closing(sqlite3.connect(self.host.db, timeout=5)) as db, db:
            programme_id, airing_id, channel_id, channel_name = db.execute("""
                SELECT p.id,p.airing_id,p.channel_id,c.name FROM programmes p
                JOIN channels c ON c.id=p.channel_id WHERE p.airing_id IS NOT NULL ORDER BY p.id LIMIT 1
                """).fetchone()
            db.execute("UPDATE guide_airings SET subtitle='Quilt Edition' WHERE id=?", (airing_id,))
            db.executemany("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media) VALUES(?,?,?,'complete',?,1)",
                           ((f'noise-{i:04}', f'job-noise-{i:04}', 'Unrelated broadcast', self.from_ms) for i in range(1002)))
            for rec in ('match-a', 'match-b'):
                db.execute("""
                    INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,recording_id,created_ms)
                    VALUES(?,?,?,'Harbour',?,?,'complete',?,?)
                    """, (f'job-{rec}', channel_id, programme_id if rec == 'match-a' else None,
                          self.from_ms - 120000, self.from_ms - 60000, rec, self.from_ms - 120000))
                db.execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media) VALUES(?,?,?,'partial',?,1)",
                           (rec, f'job-{rec}', r'Harbour 100%_News\Live', self.from_ms - 60000))
            db.execute("INSERT INTO commercial_exports(recording_id,state) VALUES('match-a','published')")

        def recordings(**values: Any) -> dict[str, Any]:
            status, body = self.host.request('GET', self.query('/recordings', **values))
            self.assertEqual(status, 200)
            return body

        first = recordings(search=' harbour ', limit=1)
        self.assertEqual([row['id'] for row in first['items']], ['match-a'])
        cursor = first['nextCursor']
        self.assertIsInstance(cursor, str)
        second = recordings(search='harbour', limit=1, cursor=cursor)
        self.assertEqual([row['id'] for row in second['items']], ['match-b'])
        self.assertIsNone(second['nextCursor'])
        self.assertEqual([row['id'] for row in recordings(search=r'%_News\Live')['items']], ['match-a', 'match-b'])
        self.assertEqual([row['id'] for row in recordings(search='%other')['items']], [])
        self.assertEqual([row['id'] for row in recordings(search='Quilt Edition')['items']], ['match-a'])
        self.assertEqual([row['id'] for row in recordings(search=channel_name)['items']], ['match-a', 'match-b'])
        self.assertEqual([row['id'] for row in recordings(search=channel_name, filter='commercials-removed')['items']], ['match-a'])
        for params in ({'search': 'another', 'cursor': cursor},
                       {'search': 'harbour', 'filter': 'partial', 'cursor': cursor},
                       {'search': 'x' * 121}, {'search': 'quilt\n'}):
            self.error(self.query('/recordings', **params), 400, 'recording-list-query-invalid')
        status, _ = self.host.send(urllib.request.build_opener(), 'GET', '/recordings?search=harbour')
        self.assertEqual(status, 401)

    def test_long_imported_title_cursor_fits_transport_and_round_trips(self) -> None:
        title = '&' * 4096
        self.fixture.airings.extend([('one', 'shared', title, 720, 30),
                                    ('one', 'shared', 'Later Display Group', 780, 30)])
        need(self.host.import_source(self.sources['one'])[0] == 200, 'Prerequisite: valid long-title XML import failed')
        groups, _ = self.pages('/find', 1)
        need(any(row['title'] == title for row in groups), 'Long imported title was silently truncated or omitted')
        need(any(row['title'] == 'Later Display Group' for row in groups), 'Continuation after long title was unreachable')

    def test_title_search_accepts_possessive_variants_without_merging_titles(self) -> None:
        self.fixture.airings.extend([('one', 'shared', "Anna's Inn", 720, 30),
                                    ('one', 'shared', "Annas Inn", 780, 30)])
        self.assertEqual(self.host.import_source(self.sources['one'])[0], 200)
        for term in ("annas inn", "Anna's Inn", "Anna’s Inn", "Annas's Inn"):
            groups = self.get(self.query(search=term))['items']
            self.assertEqual({item['title'] for item in groups}, {"Anna's Inn", "Annas Inn"})
            self.assertEqual([item['airingCount'] for item in groups], [1, 1])
        self.assertEqual(len(self.get(self.query(search="'"))['items']), 1)

    def test_unicode_casefold_groups_search_and_cursor_round_trip(self) -> None:
        self.fixture.airings.extend([('one', 'shared', 'ÉCOLE', 720, 30),
                                    ('one', 'shared', 'école', 780, 30),
                                    ('one', 'shared', 'ΩMEGA', 840, 30)])
        need(self.host.import_source(self.sources['one'])[0] == 200, 'Prerequisite: Unicode metadata import failed')
        found = self.get(self.query(search='  ÉcOlE  '))
        need(len(found['items']) == 1 and found['items'][0]['airingCount'] == 2, 'Unicode title variants must form one case-insensitive display group')
        groups, _ = self.pages('/find', 1)
        need(sum(row['title'].strip().lower() == 'école' for row in groups) == 1, 'Unicode display key did not round-trip through its cursor')
        detail = self.pages('/find/groups/' + found['items'][0]['id'] + '/airings', 1)[0]
        need(len(detail) == 2, 'Unicode group detail lost a distinct canonical airing')

    def test_paging_snapshot_survives_an_ongoing_airing_ending(self) -> None:
        end = (datetime.now(timezone.utc) + timedelta(seconds=8)).replace(microsecond=0)
        self.fixture.ongoing_end = end
        need(self.host.import_source(self.sources['one'])[0] == 200, 'Prerequisite: shortened synthetic airing import failed')
        first = self.get(self.query(limit=1))
        need(len(first['items']) == 1 and first['items'][0]['title'].strip().lower() == 'cedar news' and first['nextCursor'], 'Prerequisite: ongoing group not first')
        details = self.get(self.query('/find/groups/' + first['items'][0]['id'] + '/airings', limit=1))
        airing = details['items'][0]
        need(airing['endUtcMs'] == int(end.timestamp() * 1000), 'Prerequisite: real importer did not publish the shortened end')
        feed_path = '/find/airings/' + airing['id'] + '/feeds'
        feeds = self.get(self.query(feed_path, limit=3))
        need(feeds['nextCursor'] and datetime.now(timezone.utc) < end, 'Prerequisite: synthetic expiry budget exceeded')
        threading.Event().wait(max(0, (end - datetime.now(timezone.utc)).total_seconds()) + 0.15)
        second = self.get(self.query(limit=1, cursor=first['nextCursor']))
        need(len(second['items']) == 1 and second['items'][0]['title'] == 'Garden Hour', 'Moving wall clock duplicated the previous display group during pagination')
        next_feeds = self.get(self.query(feed_path, limit=3, cursor=feeds['nextCursor']))
        need(len(next_feeds['items']) == 3 and not ({x['id'] for x in feeds['items']} & {x['id'] for x in next_feeds['items']}), 'Moving wall clock invalidated a frozen feed page')

    def test_complete_get_flow_is_catalogue_and_provider_read_only(self) -> None:
        before = self.snapshot()
        hits = self.fixture.counts()
        for group in self.groups():
            for airing in self.pages('/find/groups/' + group['id'] + '/airings', 1)[0]:
                self.pages('/find/airings/' + airing['id'] + '/feeds', 3)
        self.error('/find?cursor=not-a-valid-cursor')
        need(self.snapshot() == before, 'GET flow mutated private owned catalogue, projections, storage or recording state')
        need(self.fixture.counts() == hits, 'GET flow fetched provider metadata or stream routes')

    def test_bounds_authentication_and_existing_write_protections(self) -> None:
        # Route existence first gives a precise RED on RC12 instead of masking
        # the missing implementation as an authentication/binding assertion.
        self.get('/find')
        airing = self.airings()[0]
        paths = [('/find', 50), ('/find/groups/' + self.cedar()['id'] + '/airings', 25), ('/find/airings/' + airing['id'] + '/feeds', 20)]
        anonymous = urllib.request.build_opener()
        for path, maximum in paths:
            need(self.host.send(anonymous, 'GET', path)[0] == 401, 'Anonymous Find GET must return 401')
            for value in ('0', '-1', str(maximum + 1), 'abc', '1.5', '9' * 1000):
                self.error(self.query(path, limit=value))
            self.error(path + '?limit=1&limit=2')
            self.error(self.query(path, cursor='invalid'))
            self.get(self.query(path, limit=maximum))
        for field in ('fromUtcMs', 'toUtcMs'):
            for value in ('abc', '1.5', '9' * 1000):
                self.error(self.query(**{field: value}))
            self.error('/find?' + field + '=1&' + field + '=2')
        for values in ({'fromUtcMs': self.from_ms, 'toUtcMs': self.from_ms},
                       {'fromUtcMs': self.from_ms, 'toUtcMs': self.from_ms - 1},
                       {'fromUtcMs': self.from_ms, 'toUtcMs': self.from_ms + 7 * DAY + 1},
                       {'fromUtcMs': 9223372036854775807}, {'search': 'x' * 121}):
            self.error(self.query(**values))
        # Observed on the unchanged host: Kestrel rejects a >8KiB request line
        # before routing with HTTP414, not an application JSON422. Keep that bound.
        need(self.host.request('GET', self.query(search='x' * 10000))[0] == 414,
             'Transport must retain its oversized request-line rejection')
        self.error('/find?search=a&search=b')
        self.get(self.query(search='x' * 120))
        data = json.dumps({'name': 'Unapproved fixture mutation', 'enabled': False}).encode()
        status, body = self.host.send(self.host.opener, 'POST', '/sources', data, {'Origin': 'https://rejected.invalid', 'X-DVR-CSRF': self.host.token, 'Content-Type': 'application/json'})
        need(status == 403 and body['code'] == 'origin-rejected', 'Existing origin protection changed')
        status, body = self.host.send(self.host.opener, 'POST', '/sources', data, {'Origin': self.host.origin, 'Content-Type': 'application/json'})
        need(status == 403 and body['code'] == 'csrf-rejected', 'Existing CSRF protection changed')

    def test_cursor_query_binding_frozen_window_and_generation_refresh(self) -> None:
        page = self.get('/find?limit=1')
        cursor = page['nextCursor']
        need(isinstance(cursor, str), 'Fixture must produce a continuation cursor')
        continuation = self.get(self.query(limit=1, cursor=cursor))
        need(continuation['window'] == page['window'], 'Omitted window was recomputed on continuation')
        for extra in ({'search': 'Garden'}, {'limit': 2}, {'fromUtcMs': page['window']['fromUtcMs'] + 1}, {'toUtcMs': page['window']['toUtcMs'] - 1}):
            values: dict[str, Any] = {'limit': 1, 'cursor': cursor}
            values.update(extra)
            self.error(self.query(**values))
        normalized = self.get('/find?search=%20CEDAR%20&limit=1')
        # Source generation change must invalidate every continuation family.
        airings = self.get('/find/groups/' + self.cedar()['id'] + '/airings?limit=1')
        shared = next(row for row in self.airings() if row['feedCount'] > 3)
        feed_path = '/find/airings/' + shared['id'] + '/feeds'
        feeds = self.get(feed_path)
        self.fixture.renamed = True
        need(self.host.import_source(self.sources['one'])[0] == 200, 'Prerequisite: actual generation refresh import failed')
        self.error(self.query(limit=1, cursor=cursor), 409, 'find-refresh-required')
        self.error(self.query('/find/groups/' + self.cedar()['id'] + '/airings', limit=1, cursor=airings['nextCursor']), 409, 'find-refresh-required')
        self.error(self.query(feed_path, cursor=feeds['nextCursor']), 409, 'find-refresh-required')
        fresh = self.get(feed_path)
        need(fresh['catalogueVersion'] != feeds['catalogueVersion'], 'Import did not change catalogue version')
        need(all(row['name'].startswith('Updated ') for row in fresh['items']), 'Feed display metadata is from an old generation')
        need(normalized['items'][0]['title'].strip().lower() == 'cedar news', 'Normalized search failed')

    def test_manual_cleared_mapping_and_disabled_source(self) -> None:
        self.get('/find')
        channels = self.host.get('/channels')['items']
        manual = next(row for row in channels if row['name'] == 'Cedar West')
        cleared = next(row for row in channels if row['name'] == 'Cedar +1')
        for row, patch in ((manual, {'enabled': False, 'guideKey': 'shared'}), (cleared, {'enabled': False, 'clearGuideKey': True})):
            need(self.host.request('PATCH', '/channels/' + row['id'], patch)[0] == 200, 'Prerequisite: protected mapping PATCH failed')
        need(self.host.import_source(self.sources['one'])[0] == 200, 'Prerequisite: mapping reimport failed')
        expected_shared = len({token for guide, token, _ in self.fixture.feeds if guide == 'shared'}) + 1
        airings = self.airings()
        need(len(airings) == len([row for row in self.fixture.airings if row[2].strip().lower() == 'cedar news' and row[3] + row[4] > 0 and row[1] not in ('regional', 'shifted')]), 'Unmapped canonical rows remained offered')
        for airing in airings:
            feeds = self.pages('/find/airings/' + airing['id'] + '/feeds', 20)[0]
            if airing['sourceName'] == 'Source one':
                need(len(feeds) == expected_shared and manual['id'] in {row['id'] for row in feeds}, 'Manual exact-source guide override was ignored')
            need(cleared['id'] not in {row['id'] for row in feeds}, 'Cleared guide mapping was offered')
        old_source_two = next(row for row in airings if row['sourceName'] == 'Source two')
        need(self.host.request('POST', '/sources', {'id': self.sources['two'], 'name': 'Source two', 'enabled': False})[0] == 201, 'Prerequisite: protected source disable failed')
        need(all(row['sourceName'] != 'Source two' for row in self.airings()), 'Disabled source airing remains discoverable')
        status, body = self.host.request('GET', '/find/airings/' + old_source_two['id'] + '/feeds')
        need(status in (200, 404, 409) and isinstance(body, dict), 'Disabled-source detail must return a bounded public response')
        if status == 200:
            need(body.get('items') == [], 'Disabled source still offers actionable feed choices')
        else:
            need(re.fullmatch(r'[a-z][a-z0-9-]{0,79}', str(body.get('code', ''))) is not None, 'Disabled source rejection lacks finite code')


def main() -> int:
    global ARTIFACT
    need(os.name == 'nt', 'Prerequisite: Windows real DPAPI required')
    need(len(sys.argv) == 2, 'Usage: core-find-http.py CANDIDATE')
    ARTIFACT = (REPO / sys.argv[1]).resolve()
    need((ARTIFACT / 'Dvr.Host.dll').is_file(), 'Prerequisite: candidate artifact missing')
    need(Path(os.environ.get('DVR_FIXTURE_DOTNET') or REPO / '.tools/dotnet/dotnet.exe').is_file(), 'Prerequisite: project-private dotnet missing')
    need(SCRATCH.is_dir(), 'Prerequisite: scratch folder missing')
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(FindTests)
    result = unittest.TextTestRunner(verbosity=2).run(suite)
    return 0 if result.wasSuccessful() else 1


if __name__ == '__main__':
    sys.exit(main())
