"""First recording-readiness HTTP tracer bullet; Windows Python 3.11 stdlib.
Run explicitly: python tests/recording-readiness-http.py CANDIDATE
Reuses the owned Find fixture and real login. No storage approval or streams.
Success, receipt readback, idempotency and concurrency are later test slices.
"""
from __future__ import annotations

from contextlib import closing
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import sqlite3
import sys
import unittest
import urllib.request
import uuid
from typing import Any

SPEC = importlib.util.spec_from_file_location(
    'owned_readiness_find', Path(__file__).with_name('core-find-http.py'))
assert SPEC is not None and SPEC.loader is not None
find: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(find)
need = find.need


class ReadinessTests(unittest.TestCase):
    def setUp(self) -> None:
        self.find = find.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
        # Register before setup so partial fixture startup also gets cleaned up.
        self.addCleanup(self.close_fixture)
        self.find.setUp()
        self.host = self.find.host
        self.root = Path(self.find.temp.name).resolve()
        need(self.root.is_relative_to(find.SCRATCH.resolve())
             and self.root.name.startswith('dvr-verify-'),
             'Prerequisite: fixture root is not an owned scratch folder')
        need(self.host.db.resolve().is_relative_to(self.root),
             'Prerequisite: database escaped owned root')
        self.media = self.root / 'media'
        need(not self.media.exists(), 'Prerequisite: unapproved fixture media root already exists')
        with self.read_db() as db:
            row = db.execute('SELECT storage_approved FROM settings WHERE id=1').fetchone()
            need(row == (0,), 'Prerequisite: fixture storage must remain unapproved')
        # These review and intent cases start from feeds explicitly disabled after import.
        with closing(sqlite3.connect(self.host.db)) as db, db:
            db.execute('UPDATE channels SET enabled=0, version=version+1 WHERE enabled=1')
        airings = self.find.airings()
        self.airing = next(row for row in airings
                           if row['sourceName'] == 'Source one'
                           and row['startUtcMs'] == self.find.from_ms + 360 * 60000
                           and row['feedCount'] > 3)
        self.feeds, self.feed_page = self.find.pages(
            '/find/airings/' + self.airing['id'] + '/feeds', 20)
        # Choose a non-anchor feed so accidental projection materialization is visible.
        with self.read_db() as db:
            projected = {row[0] for row in db.execute(
                'SELECT channel_id FROM programmes WHERE airing_id=?', (self.airing['id'],))}
        self.feed = next(row for row in self.feeds if row['id'] not in projected)
        need(self.feed['enabled'] is False, 'Prerequisite: selected feed must be disabled')
        need(self.airing['startUtcMs'] > self.find.from_ms + 5 * 3600000,
             'Prerequisite: selected synthetic airing must be safely future')

    def close_fixture(self) -> None:
        proc = getattr(getattr(self.find, 'host', None), 'proc', None)
        need(self.find.doCleanups(), 'Owned Find fixture cleanup failed')
        if proc is not None:
            need(proc.poll() is not None, 'Owned host did not stop')
        thread = getattr(self.find, 'thread', None)
        if thread is not None:
            need(not thread.is_alive(), 'Owned metadata thread did not stop')
        temp = getattr(self.find, 'temp', None)
        if temp is not None:
            need(not Path(temp.name).exists(), 'Owned temporary state was not removed')

    def read_db(self) -> Any:
        need(self.host.db.is_file(), 'Owned fixture database missing')
        return closing(sqlite3.connect(
            self.host.db.resolve().as_uri() + '?mode=ro', uri=True, timeout=5))

    def snapshot(self, *, refusal: bool = False) -> dict[str, Any]:
        excluded = {'sessions'}
        if refusal:
            excluded.add('recording_intents')
        # Hash complete rows to avoid credential-bearing assertion output. Include
        # schema and every column; no business-field projections are discarded.
        result: dict[str, Any] = {}
        with self.read_db() as db:
            db.execute('BEGIN')
            for name, ddl in db.execute(
                    "SELECT name,sql FROM sqlite_master WHERE type='table' ORDER BY name"):
                if name in excluded:
                    continue
                quoted = '"' + name.replace('"', '""') + '"'
                rows = sorted(db.execute('SELECT * FROM ' + quoted).fetchall(), key=repr)
                result[name] = hashlib.sha256(repr((ddl, rows)).encode()).hexdigest()
        return result

    def secret_files(self) -> dict[str, str]:
        directory = self.host.state / 'secrets'
        return {str(path.relative_to(directory)): hashlib.sha256(path.read_bytes()).hexdigest()
                for path in directory.rglob('*') if path.is_file()}

    def safe(self, value: Any) -> None:
        self.find.safe(value)
        if isinstance(value, dict):
            for key, item in value.items():
                normalized = key.replace('_', '').lower()
                need(not normalized.endswith('ref')
                     and normalized not in {'sourcekey', 'guidekey', 'identitykey', 'aliasidentity'},
                     'Readiness DTO exposes a private reference or identity')
                self.safe(item)
        elif isinstance(value, list):
            for item in value:
                self.safe(item)
        elif isinstance(value, str):
            need('://' not in value, 'Readiness DTO exposes a URL')

    def path(self, **changes: Any) -> str:
        values: dict[str, Any] = {
            'airingId': self.airing['id'], 'feedId': self.feed['id'],
            'prePaddingSeconds': 60, 'postPaddingSeconds': 120,
            'activateFeed': 'false', 'acknowledgeUnverifiedCompatibility': 'false',
            'acknowledgeLateStart': 'false'}
        values.update(changes)
        return self.find.query('/recording-readiness', **values)

    def preview(self, **changes: Any) -> dict[str, Any]:
        status, body = self.host.request('GET', self.path(**changes))
        need(isinstance(body, dict),
             'recording-readiness-route-missing: expected typed JSON; fallback HTML/empty response is not readiness')
        need(status == 200, 'Recording readiness must return HTTP 200')
        self.safe(body)
        required = {'airingId', 'feedId', 'confirmationAllowed', 'blockers',
                    'activationRequired', 'compatibility', 'lateStart',
                    'catalogueVersion', 'settingsVersion'}
        need(required <= body.keys(), 'Readiness DTO lacks frozen contract fields')
        need(body['airingId'] == self.airing['id'] and body['feedId'] == self.feed['id'],
             'Readiness changed the exact Find selection')
        for field in ('confirmationAllowed', 'activationRequired', 'lateStart'):
            need(type(body[field]) is bool, 'Readiness boolean field has wrong type')
        need(body['compatibility'] == 'unverified' and body['lateStart'] is False,
             'Future unprobed fixture must retain compatibility uncertainty without late start')
        need(isinstance(body['blockers'], list)
             and all(isinstance(code, str) and re.fullmatch(r'[a-z][a-z0-9-]{0,79}', code)
                     for code in body['blockers']), 'Readiness blockers must be finite codes')
        need(isinstance(body['catalogueVersion'], str)
             and body['catalogueVersion'] == self.feed_page['catalogueVersion'],
             'Readiness catalogue version does not match exact Find catalogue')
        with self.read_db() as db:
            version = db.execute('SELECT version FROM settings WHERE id=1').fetchone()[0]
        need(type(body['settingsVersion']) is int and body['settingsVersion'] == version,
             'Readiness settings version is not authoritative')
        return body

    def unchanged(self, before: dict[str, Any], hits: Any, files: Any,
                  *, refusal: bool = False) -> None:
        need(self.snapshot(refusal=refusal) == before,
             'Readiness operation changed business rows or schema')
        need(self.find.fixture.counts() == hits, 'Readiness fetched provider metadata or streams')
        need(self.secret_files() == files, 'Readiness created or changed private secret files')
        need(not self.media.exists(), 'Readiness created the unapproved media root')

    def test_exact_selection_preview_is_read_only_even_with_consents(self) -> None:
        before, hits, files = self.snapshot(), self.find.fixture.counts(), self.secret_files()
        try:
            initial = self.preview()
            need(initial['confirmationAllowed'] is False and initial['activationRequired'] is True,
                 'Disabled feed and unapproved storage must block confirmation')
            need({'storage-policy-not-configured', 'recording-activation-required',
                  'recording-compatibility-ack-required'} <= set(initial['blockers']),
                 'Initial review omitted required blockers')
            consented = self.preview(activateFeed='true', acknowledgeUnverifiedCompatibility='true')
            need(consented['confirmationAllowed'] is False
                 and 'storage-policy-not-configured' in consented['blockers'],
                 'Review consents must not approve storage')
            need(not {'recording-activation-required', 'recording-compatibility-ack-required'}
                 & set(consented['blockers']), 'Explicit consents did not remove their blockers')
        finally:
            self.unchanged(before, hits, files)

    def test_explicit_storage_setup_allows_advisory_confirmation_without_writes(self) -> None:
        settings = self.host.get('/settings')
        available = settings['availableFreeBytes']
        need(isinstance(available, int) and available > 16777216, 'Prerequisite: insufficient owned-fixture disk space')
        reserve = min(67108864, available // 2)
        status, _ = self.host.request('PATCH', '/settings', {
            'freeSpaceReserveBytes': reserve, 'quotaBytes': reserve + 268435456,
            'expectedStorageRoot': settings['storageRoot'],
            'approveStorageRoot': True, 'approveStoragePolicy': True})
        need(status == 204 and self.media.is_dir(), 'Prerequisite: explicit owned storage approval failed')
        before, hits, files = self.snapshot(), self.find.fixture.counts(), self.secret_files()
        review = self.preview(activateFeed='true', acknowledgeUnverifiedCompatibility='true')
        need(review['confirmationAllowed'] is True and review['blockers'] == [], 'Reviewed future choice should allow advisory confirmation after explicit setup/consents')
        need(review['activationRequired'] is True and review['compatibility'] == 'unverified', 'Review must retain actual disabled state and unprobed compatibility')
        need(self.snapshot() == before and self.find.fixture.counts() == hits and self.secret_files() == files, 'Approved review changed business/provider/secret state')
        need(not any(self.media.rglob('*')), 'Readiness wrote to the owned media root')

    def test_approved_root_with_zero_quota_headroom_blocks_review(self) -> None:
        quota = 1048577
        settings = self.host.get('/settings')
        status, _ = self.host.request('PATCH', '/settings', {
            'freeSpaceReserveBytes': 1, 'quotaBytes': quota,
            'expectedStorageRoot': settings['storageRoot'],
            'approveStorageRoot': True, 'approveStoragePolicy': True})
        need(status == 204, 'Prerequisite: explicit owned storage approval failed')
        media = self.media / 'owned-quota-fixture.bin'
        with media.open('wb') as stream:
            stream.truncate(quota)
        before, hits, files = self.snapshot(), self.find.fixture.counts(), self.secret_files()
        media_before = hashlib.sha256(media.read_bytes()).hexdigest()
        review = self.preview(activateFeed='true', acknowledgeUnverifiedCompatibility='true')
        need(review['confirmationAllowed'] is False and 'dvr-quota-exceeded' in review['blockers'], 'Known zero quota headroom must not allow recording confirmation')
        need(self.snapshot() == before and self.find.fixture.counts() == hits and self.secret_files() == files, 'Quota review changed business/provider/secret state')
        need(hashlib.sha256(media.read_bytes()).hexdigest() == media_before, 'Quota review modified owned media')

    def test_authoritative_post_refuses_unapproved_storage_without_partial_writes(self) -> None:
        review = self.preview(activateFeed='true', acknowledgeUnverifiedCompatibility='true')
        body = {'clientIntentKey': str(uuid.uuid4()), 'airingId': self.airing['id'],
                'feedId': self.feed['id'], 'expectedCatalogueVersion': review['catalogueVersion'],
                'expectedSettingsVersion': review['settingsVersion'], 'activateFeed': True,
                'acknowledgeUnverifiedCompatibility': True, 'acknowledgeLateStart': False,
                'prePaddingSeconds': 60, 'postPaddingSeconds': 120}
        before = self.snapshot(refusal=True)
        hits, files = self.find.fixture.counts(), self.secret_files()
        try:
            status, result = self.host.request('POST', '/recording-intents', body)
            need(isinstance(result, dict),
                 'recording-intents-route-missing: expected typed JSON refusal, not fallback HTML/empty response')
            self.safe(result)
            need(status == 409 and result.get('code') == 'storage-policy-not-configured',
                 'Authoritative admission must refuse unapproved storage with HTTP 409 finite code')
        finally:
            # Only a refusal receipt may be persisted; its DDL/readback is a later slice.
            self.unchanged(before, hits, files, refusal=True)

    def test_small_invalid_selection_bounds_and_auth_matrix_is_read_only(self) -> None:
        self.preview()  # Precise route-missing RED before auth/bounds assertions.
        other = next(row for row in self.find.airings() if row['sourceName'] == 'Source two')
        cross_feed = self.find.pages('/find/airings/' + other['id'] + '/feeds', 3)[0][0]
        channels = self.host.get('/channels')['items']
        unguided = next(row for row in channels if row['name'] == 'Garden Hour')
        mismatch = next(row for row in channels if row['name'] == 'Cedar West')
        before, hits, files = self.snapshot(), self.find.fixture.counts(), self.secret_files()
        try:
            anonymous = urllib.request.build_opener()
            status, result = self.host.send(anonymous, 'GET', self.path())
            need(status == 401 and isinstance(result, dict)
                 and result.get('code') == 'authentication-required', 'Readiness requires actual login')
            cases = [({'airingId': uuid.uuid4().hex}, {404}),
                     ({'feedId': uuid.uuid4().hex}, {404}),
                     ({'feedId': cross_feed['id']}, {404, 422}),
                     ({'feedId': unguided['id']}, {404, 422}),
                     ({'feedId': mismatch['id']}, {404, 422}),
                     ({'prePaddingSeconds': -1}, {422}),
                     ({'postPaddingSeconds': 3601}, {422})]
            for changes, statuses in cases:
                status, result = self.host.request('GET', self.path(**changes))
                need(status in statuses and isinstance(result, dict),
                     'Invalid exact selection/bounds must return finite JSON 404/422')
                need(re.fullmatch(r'[a-z][a-z0-9-]{0,79}', str(result.get('code', ''))) is not None,
                     'Readiness rejection lacks finite code')
                self.safe(result)
            payload = json.dumps({'clientIntentKey': str(uuid.uuid4()),
                                  'airingId': self.airing['id'], 'feedId': self.feed['id']}).encode()
            for headers, code in [
                ({'Origin': 'https://rejected.invalid', 'X-DVR-CSRF': self.host.token}, 'origin-rejected'),
                ({'Origin': self.host.origin}, 'csrf-rejected')]:
                status, result = self.host.send(self.host.opener, 'POST', '/recording-intents',
                                                payload, {**headers, 'Content-Type': 'application/json'})
                need(status == 403 and isinstance(result, dict) and result.get('code') == code,
                     'Recording intent must inherit existing Origin/CSRF protection')
                self.safe(result)
        finally:
            self.unchanged(before, hits, files)


def main() -> int:
    need(os.name == 'nt', 'Prerequisite: Windows real DPAPI required')
    need(len(sys.argv) == 2, 'Usage: recording-readiness-http.py CANDIDATE')
    find.ARTIFACT = (find.REPO / sys.argv[1]).resolve()
    need((find.ARTIFACT / 'Dvr.Host.dll').is_file(), 'Prerequisite: candidate artifact missing')
    need((find.REPO / '.tools/dotnet/dotnet.exe').is_file(), 'Prerequisite: project-private dotnet missing')
    need(find.SCRATCH.is_dir(), 'Prerequisite: scratch folder missing')
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(ReadinessTests)
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == '__main__':
    sys.exit(main())
