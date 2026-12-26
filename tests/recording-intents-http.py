"""Recording intent mutation tracer bullets; Windows Python 3.11 stdlib.
Run explicitly: python tests/recording-intents-http.py CANDIDATE
Owned synthetic metadata only; no stream probes, capture or production state.
"""
from __future__ import annotations

from contextlib import closing
from concurrent.futures import ThreadPoolExecutor
from threading import Barrier
import importlib.util
import os
from pathlib import Path
import re
import sqlite3
import urllib.request
from unittest.mock import patch
import sys
import time
import unittest
import uuid
from typing import Any, cast

SPEC = importlib.util.spec_from_file_location(
    'owned_intent_readiness', Path(__file__).with_name('recording-readiness-http.py'))
assert SPEC is not None and SPEC.loader is not None
readiness: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(readiness)
need = readiness.need


class RouteMissing(AssertionError):
    pass


class IntentTests(unittest.TestCase):
    def setUp(self) -> None:
        self.fixture_login: tuple[str, str] | None = None
        # Composition prevents discovery of the helper's independent test cases.
        self.base: Any = readiness.ReadinessTests(
            'test_exact_selection_preview_is_read_only_even_with_consents')
        self.addCleanup(self.checked_cleanup)
        # Retain only this disposable fixture's real login inputs in memory.
        # The wrapper delegates unchanged authentication; no user/session forgery.
        host_type = readiness.find.FindHost
        authenticate = host_type.authenticate
        def remember_login(host: Any, username: str, password: str) -> None:
            self.fixture_login = (username, password)
            authenticate(host, username, password)
        with patch.object(host_type, 'authenticate', remember_login):
            self.base.setUp()
        self.addCleanup(lambda: setattr(self, 'fixture_login', None))
        self.host: Any = self.base.host
        self.root = Path(self.base.root).resolve()
        scratch = readiness.find.SCRATCH.resolve()
        need(self.root != scratch and self.root.is_relative_to(scratch)
             and self.root.name.startswith('dvr-verify-'),
             'Intent fixture escaped owned scratch')
        need(self.host.db.resolve().is_relative_to(self.root)
             and self.base.media.resolve().is_relative_to(self.root),
             'Intent database or media escaped owned scratch')
        need(not self.base.media.exists(), 'Storage root exists before explicit approval')
        need(self.base.airing['startUtcMs'] > int(time.time() * 1000) + 5 * 3600000,
             'Intent fixture must remain safely six hours future')
        self.hits = self.base.find.fixture.counts()
        self.files = self.base.secret_files()
        self.addCleanup(self.no_provider_or_secret_changes)

    def checked_cleanup(self) -> None:
        need(self.base.doCleanups(), 'Owned readiness fixture cleanup failed')
        root = getattr(self.base, 'root', None)
        if root is not None:
            need(not Path(root).exists(), 'Owned intent fixture was not removed')

    def no_provider_or_secret_changes(self) -> None:
        need(self.base.find.fixture.counts() == self.hits,
             'Intent operations fetched provider metadata or streams')
        need(self.base.secret_files() == self.files,
             'Intent operations changed private secret files')
        need(not any(path.startswith('/stream/') for path in self.hits),
             'Intent metadata fixture opened a stream')
        with self.read_db() as db:
            need(db.execute('SELECT COUNT(*) FROM ingest_leases').fetchone() == (0,),
                 'Future intent fixture acquired ingest ownership')
            need(db.execute('SELECT COUNT(*) FROM jobs WHERE start_ms<=?',
                            (int(time.time() * 1000) + 4 * 3600000,)).fetchone() == (0,),
                 'Intent fixture contains a job outside its safe future window')
        need(not any(self.base.media.rglob('*')), 'Intent operation wrote media')

    def read_db(self) -> Any:
        path = self.host.db.resolve()
        need(path.is_file() and path.is_relative_to(self.root), 'Owned database missing or escaped')
        return closing(sqlite3.connect(path.as_uri() + '?mode=ro', uri=True, timeout=5))

    def rows(self, sql: str, args: tuple[Any, ...] = ()) -> list[dict[str, Any]]:
        with self.read_db() as db:
            db.row_factory = sqlite3.Row
            return [dict(row) for row in db.execute(sql, args)]

    def test_session_identity_is_authenticated_stable_and_business_read_only(self) -> None:
        users = self.rows('SELECT id FROM users')
        need(len(users) == 1, 'Prerequisite: exactly one isolated fixture user required')
        expected = users[0]['id']
        before = self.base.snapshot()

        def anonymous_read() -> None:
            status, body = self.host.send(urllib.request.build_opener(), 'GET', '/session')
            need(status == 401 and isinstance(body, dict)
                 and body.get('code') == 'authentication-required'
                 and 'userId' not in body,
                 'Anonymous session identity must return HTTP401 without userId')

        def identity_read() -> str:
            status, body = self.host.request('GET', '/session')
            need(status == 200 and isinstance(body, dict),
                 'session-identity-route-missing: authenticated GET /session must return HTTP200 JSON')
            # Exact allowlist prevents credentials, tokens, hashes, CSRF and
            # session identifiers from entering this public identity response.
            need(set(body) == {'userId'}, 'Session identity must expose only userId')
            value = body['userId']
            need(isinstance(value, str) and re.fullmatch(
                r'(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})', value),
                'Session userId must be a syntactically valid GUID')
            need(uuid.UUID(value).int != 0 and value == expected,
                 'Session userId must match the actual isolated database user')
            sessions = self.rows('SELECT id FROM sessions')
            need(all(value != row['id'] for row in sessions),
                 'Public userId must never be a session identifier')
            return value

        anonymous_read()
        original = identity_read()
        need(identity_read() == original, 'Repeated session reads changed user identity')
        need(self.base.snapshot() == before, 'Session GET changed business state')
        need(self.host.request('DELETE', '/session')[0] == 204,
             'Prerequisite: actual fixture logout failed')
        anonymous_read()
        status, body = self.host.request('GET', '/session')
        need(status == 401 and isinstance(body, dict) and 'userId' not in body,
             'Logged-out cookie jar retained authenticated identity')
        need(self.fixture_login is not None, 'Disposable fixture login unavailable')
        assert self.fixture_login is not None
        username, password = self.fixture_login
        self.host.authenticate(username, password)
        need(identity_read() == original, 'Same-account re-login changed stable userId')
        need(self.base.snapshot() == before,
             'Identity/logout/re-login changed state beyond session/login bookkeeping')

    def test_expected_actor_precondition_precedes_commit_and_receipt_read(self) -> None:
        review = self.approve_and_review()
        status, identity = self.host.request('GET', '/session')
        need(status == 200 and isinstance(identity, dict)
             and set(identity) == {'userId'}, 'Prerequisite: verified session identity unavailable')
        actor = identity['userId']
        need(isinstance(actor, str) and re.fullmatch(r'[0-9a-f]{32}', actor)
             and uuid.UUID(actor).int != 0,
             'Prerequisite: verified actor must be a literal native GUIDN')
        need(self.rows('SELECT id FROM users') == [{'id': actor}],
             'Verified actor differs from actual isolated user')
        wrong = uuid.uuid4().hex
        while wrong == actor:
            wrong = uuid.uuid4().hex
        body = self.body(review, str(uuid.uuid4()))
        path = '/recording-intents/' + body['clientIntentKey']

        def send(method: str, endpoint: str, expected: str) -> tuple[int, Any]:
            # FindHost.send accepts opener, method, path, data, headers.
            headers = {'Origin': self.host.origin, 'X-DVR-CSRF': self.host.token,
                       'Content-Type': 'application/json', 'X-DVR-Expected-User': expected}
            data = readiness.json.dumps(body).encode() if method == 'POST' else None
            return self.host.send(self.host.opener, method, endpoint, data, headers)

        def rejected(result: tuple[int, Any]) -> None:
            status, problem = result
            need(status == 409 and isinstance(problem, dict)
                 and problem.get('code') == 'recording-actor-changed',
                 'Expected actor mismatch must return HTTP409 recording-actor-changed')
            need(not ({'clientIntentKey', 'state', 'jobId', 'recordingId',
                       'programmeId', 'feedId', 'resultCode', 'savedPayload'} & problem.keys()),
                 'Actor mismatch disclosed receipt contents')

        before = self.base.snapshot()
        # Qualification of the current actor fence. urllib sends the multiple
        # values below as one comma-combined field, not two wire header fields.
        invalid = [('wrong actor', wrong), ('empty', ''),
                   ('comma-combined repeated actor', actor + ',' + actor),
                   ('comma-combined different actors', actor + ',' + wrong)]
        for label, expected in invalid:
            for method, endpoint in [('POST', '/recording-intents'), ('GET', path)]:
                with self.subTest(boundary=method, expectedHeader=label):
                    result = send(method, endpoint, expected)
                    need(self.base.snapshot() == before,
                         'Rejected actor header changed business rows or receipts')
                    rejected(result)
        with self.subTest(boundary='POST matching actor'):
            status, receipt = send('POST', '/recording-intents', actor)
            need(status == 201 and isinstance(receipt, dict),
                 'Matching actor must create with HTTP201 using the original key')
            self.committed(receipt, body)
        receipts = self.rows('SELECT user_id,client_key,job_id,programme_id,channel_id FROM recording_intents')
        need(len(receipts) == 1 and receipts[0]['user_id'] == actor
             and receipts[0]['client_key'] == body['clientIntentKey']
             and receipts[0]['channel_id'] == body['feedId'],
             'Receipt must persist the verified server actor and exact selection')
        persisted = receipts[0]
        need(self.rows('SELECT id,channel_id,programme_id FROM jobs') == [
            {'id': persisted['job_id'], 'channel_id': body['feedId'],
             'programme_id': persisted['programme_id']}], 'Persisted job identity changed')
        after = self.base.snapshot()
        status, readback = send('GET', path, actor)
        need(status == 200 and isinstance(readback, dict), 'Matching actor readback failed')
        self.committed(readback, body)
        need(readback['jobId'] == persisted['job_id']
             and readback['programmeId'] == persisted['programme_id'],
             'Readback differs from exact persisted identity')
        for label, expected in invalid:
            with self.subTest(boundary='GET saved receipt', expectedHeader=label):
                rejected(send('GET', path, expected))
        need(self.base.snapshot() == after, 'Actor read preconditions changed business rows')

    def approve_and_review(self) -> dict[str, Any]:
        settings = self.host.get('/settings')
        available = settings['availableFreeBytes']
        need(type(available) is int and available > 16777216,
             'Prerequisite: insufficient owned fixture disk space')
        reserve = min(67108864, available // 2)
        status, _ = self.host.request('PATCH', '/settings', {
            'freeSpaceReserveBytes': reserve, 'quotaBytes': reserve + 268435456,
            'expectedStorageRoot': settings['storageRoot'],
            'approveStorageRoot': True, 'approveStoragePolicy': True})
        need(status == 204 and self.base.media.is_dir(), 'Explicit owned storage approval failed')
        review = self.base.preview(activateFeed='true', acknowledgeUnverifiedCompatibility='true')
        need(review['confirmationAllowed'] is True and review['blockers'] == [],
             'Approved exact future selection must allow advisory confirmation')
        return cast(dict[str, Any], review)

    def body(self, review: dict[str, Any], key: str, feed: str | None = None) -> dict[str, Any]:
        need(str(uuid.UUID(key)) == key, 'Client key must be literal UUID D format')
        return {'clientIntentKey': key, 'airingId': self.base.airing['id'],
                'feedId': feed or self.base.feed['id'],
                'expectedCatalogueVersion': review['catalogueVersion'],
                'expectedSettingsVersion': review['settingsVersion'],
                'activateFeed': True, 'acknowledgeUnverifiedCompatibility': True,
                'acknowledgeLateStart': False, 'prePaddingSeconds': 60,
                'postPaddingSeconds': 120}

    def intent_request(self, method: str, path: str,
                       body: dict[str, Any] | None = None) -> tuple[int, dict[str, Any]]:
        status, result = self.host.request(method, path, body)
        if status == 404 or not isinstance(result, dict):
            raise RouteMissing('intent-route-missing: expected recording intent JSON, not fallback HTML/empty response')
        self.base.safe(result)
        return cast(int, status), cast(dict[str, Any], result)

    def committed(self, result: dict[str, Any], body: dict[str, Any]) -> None:
        need(result.get('clientIntentKey') == body['clientIntentKey']
             and result.get('state') == 'committed'
             and result.get('feedId') == body['feedId']
             and result.get('resultCode') == 'scheduled-with-unverified-compatibility',
             'Committed receipt changed selection, literal key or compatibility uncertainty')
        for field in ('jobId', 'recordingId', 'programmeId'):
            need(isinstance(result.get(field), str) and 0 < len(result[field]) <= 128,
                 'Committed receipt lacks bounded authoritative IDs')

    def first_commit(self, key: str) -> tuple[dict[str, Any], dict[str, Any]]:
        body = self.body(self.approve_and_review(), key)
        try:
            status, result = self.intent_request('POST', '/recording-intents', body)
        except RouteMissing as error:
            self.fail(str(error))
        need(status == 201, 'First recording intent must return actual HTTP 201')
        self.committed(result, body)
        return body, result

    def test_concurrent_same_key_creates_one_exact_job_and_replays(self) -> None:
        body = self.body(self.approve_and_review(), str(uuid.uuid4()))
        barrier = Barrier(2)

        def submit(_: int) -> tuple[int, dict[str, Any]]:
            barrier.wait(timeout=5)
            return self.intent_request('POST', '/recording-intents', body)

        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(submit, range(2)))
        need(sorted(status for status, _ in results) == [200, 201],
             'Concurrent same-key requests did not produce one creation and one replay')
        need(results[0][1] == results[1][1], 'Concurrent replay changed the committed receipt')
        self.committed(results[0][1], body)
        need(len(self.rows('SELECT id FROM jobs')) == 1
             and len(self.rows('SELECT id FROM recordings')) == 1
             and len(self.rows('SELECT client_key FROM recording_intents')) == 1,
             'Concurrent same-key requests created duplicates')

    def test_competing_keys_do_not_partially_activate_other_feed(self) -> None:
        review = self.approve_and_review()
        other = next(feed for feed in self.base.feeds if feed['id'] != self.base.feed['id'])
        bodies = [self.body(review, str(uuid.uuid4())),
                  self.body(review, str(uuid.uuid4()), other['id'])]
        barrier = Barrier(2)

        def submit(body: dict[str, Any]) -> tuple[int, dict[str, Any]]:
            barrier.wait(timeout=5)
            return self.intent_request('POST', '/recording-intents', body)

        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(submit, bodies))
        need(sorted(status for status, _ in results) == [201, 409],
             'Competing keys did not select exactly one authoritative winner')
        winner = next(index for index, (status, _) in enumerate(results) if status == 201)
        self.committed(results[winner][1], bodies[winner])
        need(self.rows('SELECT channel_id FROM jobs') == [{'channel_id': bodies[winner]['feedId']}],
             'Competing keys created an extra or mismatched job')
        need(self.rows('SELECT id FROM channels WHERE enabled=1') == [{'id': bodies[winner]['feedId']}],
             'Losing intent partially activated another feed')
        loser = results[1 - winner][1]
        need(loser.get('code') in {'recording-review-stale', 'one-ingest-conflict'},
             'Competing-key refusal was not a finite admission conflict')

    def test_receipt_insert_failure_rolls_back_and_same_key_can_retry(self) -> None:
        body = self.body(self.approve_and_review(), str(uuid.uuid4()))
        before = self.base.snapshot()
        need(self.host.db.resolve().is_relative_to(self.root), 'Failure injection escaped fixture')
        with closing(sqlite3.connect(self.host.db, timeout=5)) as db:
            db.execute("""CREATE TRIGGER owned_receipt_failure BEFORE INSERT ON recording_intents
                WHEN NEW.state='committed' BEGIN SELECT RAISE(ABORT,'owned-fixture-failure'); END""")
            db.commit()
        try:
            status, failure = self.intent_request('POST', '/recording-intents', body)
            need(status == 409 and failure.get('code') == 'recording-intent-unavailable',
                 'Receipt failure did not return its finite uncertainty code')
            need(self.base.snapshot() == before,
                 'Receipt failure left activation, projection, job, recording or receipt writes')
            status, missing = self.host.request('GET', '/recording-intents/' + body['clientIntentKey'])
            need(status == 404 and isinstance(missing, dict)
                 and missing.get('code') == 'recording-intent-not-found',
                 'Failed atomic receipt was falsely reported committed')
        finally:
            with closing(sqlite3.connect(self.host.db, timeout=5)) as db:
                db.execute('DROP TRIGGER owned_receipt_failure')
                db.commit()
        status, committed = self.intent_request('POST', '/recording-intents', body)
        need(status == 201, 'Original frozen key could not recover after rolled-back failure')
        self.committed(committed, body)
        need(len(self.rows('SELECT id FROM jobs')) == 1, 'Recovered intent created duplicate jobs')

    def test_exact_feed_success_is_atomic_and_has_no_captured_media(self) -> None:
        review = self.approve_and_review()
        body = self.body(review, '520cc476-d58c-40ee-afd9-b03485263511')
        before = self.base.snapshot(refusal=True)
        channels = self.rows('SELECT * FROM channels ORDER BY id')
        try:
            status, result = self.intent_request('POST', '/recording-intents', body)
        except RouteMissing as error:
            self.fail(str(error))
        need(status == 201, 'First recording intent must return actual HTTP 201')
        self.committed(result, body)
        job = self.rows('SELECT * FROM jobs')
        recording = self.rows('SELECT * FROM recordings')
        projection = self.rows('SELECT * FROM programmes WHERE airing_id=? AND channel_id=?',
                               (body['airingId'], body['feedId']))
        need(len(job) == len(recording) == len(projection) == 1,
             'Commit must create exactly one selected projection, job and recording')
        need(job[0]['id'] == result['jobId'] and job[0]['channel_id'] == body['feedId']
             and job[0]['programme_id'] == result['programmeId']
             and job[0]['recording_id'] == result['recordingId']
             and job[0]['state'] == 'scheduled', 'Job lost exact selected references or future state')
        need(projection[0]['id'] == result['programmeId']
             and projection[0]['channel_id'] == body['feedId']
             and projection[0]['airing_id'] == body['airingId'], 'Selected projection is incorrect')
        need(job[0]['start_ms'] == self.base.airing['startUtcMs'] - 60000
             and job[0]['end_ms'] == self.base.airing['endUtcMs'] + 120000,
             'Scheduled job does not preserve reviewed padded window')
        need(recording[0]['id'] == result['recordingId']
             and recording[0]['job_id'] == result['jobId']
             and recording[0]['has_media'] == 0 and recording[0]['started_ms'] is None,
             'Scheduled recording must not claim captured media')
        after_channels = self.rows('SELECT * FROM channels ORDER BY id')
        for old, new in zip(channels, after_channels, strict=True):
            if old['id'] == body['feedId']:
                need(old['enabled'] == 0 and new['enabled'] == 1
                     and new['version'] == old['version'] + 1, 'Selected feed activation/version incorrect')
                need({k: v for k, v in old.items() if k not in {'enabled', 'version'}}
                     == {k: v for k, v in new.items() if k not in {'enabled', 'version'}},
                     'Activation changed unrelated selected feed fields')
            else:
                need(old == new and new['enabled'] == 0, 'Another feed changed or activated')
        after = self.base.snapshot(refusal=True)
        mutable = {'channels', 'programmes', 'jobs', 'recordings'}
        need({k: v for k, v in before.items() if k not in mutable}
             == {k: v for k, v in after.items() if k not in mutable},
             'Intent changed source, alias, presentation, encrypted references or approved settings')
        # Query only actor IDs, never password hashes or client/session credentials.
        users = self.rows('SELECT id FROM users')
        sessions = self.rows('SELECT id,user_id FROM sessions')
        receipts = self.rows('SELECT user_id,client_key FROM recording_intents')
        need(len(users) == len(receipts) == 1
             and receipts[0] == {'user_id': users[0]['id'], 'client_key': body['clientIntentKey']}
             and all(receipts[0]['user_id'] != row['id'] for row in sessions)
             and all(row['user_id'] == users[0]['id'] for row in sessions),
             'Intent receipt must bind the actual server user, not a session/client ID')

    def test_stale_review_replay_readback_and_changed_body_do_not_mutate(self) -> None:
        body, result = self.first_commit('cd054eff-6254-4b61-92c3-d0f85894e356')
        # Activation changed the epoch. Use raw readiness, never the helper's
        # captured Find-version assertion after this first commit.
        status, fresh = self.host.request('GET', self.base.path(
            activateFeed='true', acknowledgeUnverifiedCompatibility='true'))
        need(status == 200 and isinstance(fresh, dict), 'Fresh raw readiness unavailable')
        self.base.safe(fresh)
        need(fresh['catalogueVersion'] != body['expectedCatalogueVersion'],
             'Activation must make the original reviewed catalogue version stale')
        before = self.base.snapshot()
        status, replay = self.intent_request('POST', '/recording-intents', body)
        need(status == 200 and replay == result, 'Matching receipt must replay before stale admission checks')
        # GET readback is the recovery primitive; no response loss is simulated.
        path = '/recording-intents/' + body['clientIntentKey']
        status, readback = self.intent_request('GET', path)
        need(status == 200 and readback == result, 'Authenticated readback changed committed result')
        need(self.base.snapshot() == before, 'Replay/readback mutated business state or receipt')
        for changes in ({'prePaddingSeconds': -1},
                        {'expectedCatalogueVersion': 'z' * 64}):
            with self.subTest(changedField=next(iter(changes))):
                status, conflict = self.intent_request(
                    'POST', '/recording-intents', {**body, **changes})
                need(status == 409 and conflict.get('code') == 'recording-intent-body-conflict',
                     'Existing actor/key digest conflict must precede mutable selection validation')
                need(self.base.snapshot() == before,
                     'Invalid changed body overwrote committed receipt or business rows')
        changed = {**body, 'postPaddingSeconds': body['postPaddingSeconds'] + 1}
        status, conflict = self.intent_request('POST', '/recording-intents', changed)
        need(status == 409 and conflict.get('code') == 'recording-intent-body-conflict',
             'Same literal key with changed body must return finite body conflict')
        need(self.base.snapshot() == before, 'Body conflict overwrote receipt or changed business state')
        status, original = self.intent_request('POST', '/recording-intents', body)
        need(status == 200 and original == result, 'Body conflict destroyed original replay binding')
        status, readback = self.intent_request('GET', path)
        need(status == 200 and readback == result and self.base.snapshot() == before,
             'Original receipt/readback no longer stable after body conflict')

    def owned_write(self, sql: str, args: tuple[Any, ...] = ()) -> None:
        need(self.host.db.resolve().is_relative_to(self.root), 'Mutation escaped owned fixture')
        with closing(sqlite3.connect(self.host.db, timeout=5)) as db:
            db.execute(sql, args)
            db.commit()

    def legacy_anchor(self) -> dict[str, Any]:
        rows = self.rows('SELECT p.* FROM programmes p JOIN source_guides g '
                         'ON g.anchor_channel_id=p.channel_id WHERE p.airing_id=?',
                         (self.base.airing['id'],))
        need(len(rows) == 1, 'Prerequisite: selected canonical airing needs one projected anchor')
        anchor = rows[0]
        need(anchor['start_ms'] > int(time.time() * 1000) + 5 * 3600000,
             'Legacy fixture must remain six hours future')
        need(self.host.request('PATCH', '/channels/' + anchor['channel_id'],
                               {'enabled': True})[0] == 200, 'Explicit anchor enable failed')
        # Owned valid identity, in both canonical and actionable metadata. This
        # ensures series refusal cannot pass solely for missing episode identity.
        self.owned_write("UPDATE guide_airings SET episode_key='dd_progid:EPFIX.1',identity='verified' WHERE id=?",
                         (self.base.airing['id'],))
        self.owned_write("UPDATE programmes SET episode_key='dd_progid:EPFIX.1',identity='verified' WHERE id=?",
                         (anchor['id'],))
        _, self.base.feed_page = self.base.find.pages(
            '/find/airings/' + self.base.airing['id'] + '/feeds', 20)
        return anchor

    def test_legacy_creation_gates_leave_business_rows_unchanged(self) -> None:
        anchor = self.legacy_anchor()
        source = self.rows('SELECT source_id FROM channels WHERE id=?',
                           (anchor['channel_id'],))[0]['source_id']
        for table in ('jobs', 'recordings', 'series_rules', 'series_episode_claims'):
            need(not self.rows('SELECT * FROM ' + table), 'Owned legacy fixture must begin empty')
        for variant in ('unapproved', 'disabled', 'stale', 'ownership'):
            for endpoint in ('/schedules', '/series-rules'):
                with self.subTest(variant=variant, endpoint=endpoint):
                    if variant != 'unapproved':
                        self.approve_and_review()
                    source_before = self.rows('SELECT enabled,last_import_ms FROM sources WHERE id=?', (source,))[0]
                    lease = 'owned-admission-' + uuid.uuid4().hex
                    try:
                        if variant == 'disabled':
                            self.owned_write('UPDATE sources SET enabled=0 WHERE id=?', (source,))
                        elif variant == 'stale':
                            self.owned_write('UPDATE sources SET last_import_ms=1 WHERE id=?', (source,))
                        elif variant == 'ownership':
                            self.owned_write("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,worker_state) VALUES(?, 'owned-no-job',1,'lost',?,'uncertain')",
                                             (lease, int(time.time() * 1000)))
                        before = self.base.snapshot()
                        status, result = self.host.request('POST', endpoint, {
                            'programmeId': anchor['id'], 'prePaddingSeconds': 0,
                            'postPaddingSeconds': 0})
                        need(status in (409, 422, 503) and isinstance(result, dict)
                             and re.fullmatch(r'[a-z][a-z0-9-]{0,79}', str(result.get('code', '')))
                             and result.get('code') != 'verified-episode-identity-required',
                             'Legacy creation bypassed admission or refused only missing identity')
                        need(self.base.snapshot() == before,
                             'Legacy refusal changed rules, claims, activation, projections or capture rows')
                    finally:
                        self.owned_write('DELETE FROM ingest_leases WHERE id=?', (lease,))
                        self.owned_write('UPDATE sources SET enabled=?,last_import_ms=? WHERE id=?',
                                         (source_before['enabled'], source_before['last_import_ms'], source))
                        # Remove only unsafe writes in this empty, owned synthetic
                        # fixture so every endpoint/policy subcase runs independently.
                        for table in ('series_episode_claims', 'series_rules', 'recordings', 'jobs'):
                            self.owned_write('DELETE FROM ' + table)

    def test_legacy_existing_job_replay_survives_unapproved_storage(self) -> None:
        anchor = self.legacy_anchor()
        job, recording = uuid.uuid4().hex, uuid.uuid4().hex
        # Trusted transaction fixture; no exposed creation route is assumed safe.
        self.owned_write("INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,?,?,?,?,?,'scheduled',?,?)",
                         (job, anchor['channel_id'], anchor['id'], anchor['title'],
                          anchor['start_ms'], anchor['end_ms'], recording, int(time.time() * 1000)))
        self.owned_write("INSERT INTO recordings(id,job_id,title,status) VALUES(?,?,?,'growing')",
                         (recording, job, anchor['title']))
        before = self.base.snapshot()
        status, result = self.host.request('POST', '/schedules', {
            'programmeId': anchor['id'], 'prePaddingSeconds': 0, 'postPaddingSeconds': 0})
        need(status == 200 and isinstance(result, dict) and result.get('id') == job
             and result.get('recordingId') == recording and result.get('idempotentReplay') is True,
             'Existing legacy job must remain a read-only replay after admission deteriorates')
        need(self.base.snapshot() == before, 'Legacy replay changed business rows')

    def test_other_feed_same_airing_refuses_without_activation_or_adoption(self) -> None:
        body, result = self.first_commit('0dd907b4-f41d-4553-87f8-bdbbb593ffb5')
        other = next(row for row in self.base.feeds if row['id'] != body['feedId'])
        status, review = self.host.request('GET', self.base.path(
            feedId=other['id'], activateFeed='true', acknowledgeUnverifiedCompatibility='true'))
        need(status == 200 and isinstance(review, dict), 'Fresh competing-feed readiness must return JSON')
        self.base.safe(review)
        need(review.get('airingId') == body['airingId'] and review.get('feedId') == other['id']
             and review.get('confirmationAllowed') is False
             and review.get('activationRequired') is True
             and review.get('compatibility') == 'unverified'
             and review.get('lateStart') is False
             and review.get('blockers') == ['airing-already-booked', 'one-ingest-conflict'],
             'Another feed of a booked airing must say it is already booked')
        need(review['catalogueVersion'] != body['expectedCatalogueVersion'],
             'Competing review reused stale pre-activation catalogue version')
        with self.read_db() as db:
            version = db.execute('SELECT version FROM settings WHERE id=1').fetchone()[0]
        need(type(review['settingsVersion']) is int and review['settingsVersion'] == version,
             'Competing review settings version is not authoritative')
        before = self.base.snapshot(refusal=True)
        competing = self.body(review, '5f47a159-a251-474e-b4d2-fc5130846496', other['id'])
        status, refusal = self.intent_request('POST', '/recording-intents', competing)
        need(status == 409 and refusal.get('code') == 'airing-already-booked',
             'Other feed must be refused, never adopt the first selected feed job')
        need(self.base.snapshot(refusal=True) == before,
             'Conflict refusal partially activated or materialized the competing selection')
        need(self.rows('SELECT enabled FROM channels WHERE id=?', (other['id'],)) == [{'enabled': 0}],
             'Refused competing feed became enabled')
        jobs = self.rows('SELECT id,channel_id,programme_id,recording_id FROM jobs')
        need(jobs == [{'id': result['jobId'], 'channel_id': body['feedId'],
                       'programme_id': result['programmeId'], 'recording_id': result['recordingId']}],
             'Conflict changed the original exact job binding')


def main() -> int:
    need(os.name == 'nt', 'Prerequisite: Windows real DPAPI required')
    need(len(sys.argv) == 2, 'Usage: recording-intents-http.py CANDIDATE')
    find: Any = readiness.find
    find.ARTIFACT = (find.REPO / sys.argv[1]).resolve()
    need((find.ARTIFACT / 'Dvr.Host.dll').is_file(), 'Prerequisite: candidate artifact missing')
    need(Path(os.environ.get('DVR_FIXTURE_DOTNET') or find.REPO / '.tools/dotnet/dotnet.exe').is_file(), 'Prerequisite: project-private dotnet missing')
    need(find.SCRATCH.is_dir(), 'Prerequisite: scratch folder missing')
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(IntentTests)
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == '__main__':
    sys.exit(main())
