"""Explicit storage-root consent HTTP regression; real Windows DPAPI/ACL.
Run: python tests/storage-root-approval-http.py CANDIDATE
Owned scratch, real login, loopback metadata only; no streams or production state.
"""
from __future__ import annotations

import ctypes
import importlib.util
import os
from pathlib import Path
import sys
import time
import unittest
from typing import Any

SPEC = importlib.util.spec_from_file_location(
    'owned_storage_intents', Path(__file__).with_name('recording-intents-http.py'))
assert SPEC is not None and SPEC.loader is not None
intents: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(intents)
find = intents.readiness.find
need = intents.need


def memory_guard() -> None:
    class Memory(ctypes.Structure):
        _fields_ = [('length', ctypes.c_ulong), ('load', ctypes.c_ulong)] + [
            (name, ctypes.c_ulonglong) for name in (
                'total_phys', 'avail_phys', 'total_page', 'avail_page',
                'total_virtual', 'avail_virtual', 'avail_extended')]
    value = Memory()
    value.length = ctypes.sizeof(value)
    need(ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(value)),
         'Prerequisite: memory observation unavailable')
    need(value.avail_phys > 3 * 1024 * 1024 * 1024 and value.load < 95,
         'Prerequisite: insufficient memory for isolated host')


class StorageRootTests(unittest.TestCase):
    def setUp(self) -> None:
        memory_guard()
        # Composition loads only this suite, never the helper test methods.
        self.fixture = intents.IntentTests(
            'test_session_identity_is_authenticated_stable_and_business_read_only')
        self.addCleanup(self.cleanup_fixture)
        self.fixture.setUp()
        self.host = self.fixture.host
        self.base = self.fixture.base
        self.original_root = self.host.root
        self.media_roots = [self.base.media]
        self.addCleanup(self.verify_idle)

    def cleanup_fixture(self) -> None:
        host = getattr(self.fixture, 'host', None)
        if host is not None:
            # Stop while root still describes the restarted runtime. Restore
            # references only after stopping; existing fixture owns all cleanup.
            host.stop()
            host.root = getattr(self, 'original_root', host.root)
        need(self.fixture.doCleanups(), 'Owned storage fixture cleanup failed')

    def verify_idle(self) -> None:
        with self.base.read_db() as db:
            need(db.execute('PRAGMA integrity_check').fetchall() == [('ok',)],
                 'Owned SQLite integrity check failed')
            for table in ('jobs', 'recordings', 'ingest_leases', 'recording_intents'):
                need(db.execute('SELECT COUNT(*) FROM ' + table).fetchone() == (0,),
                     'Storage fixture created recording or ingest business rows')
            need(db.execute('SELECT COUNT(*) FROM channels WHERE enabled<>0').fetchone() == (0,),
                 'Storage approval enabled a feed')
        need(self.host.get('/health')['activeLocalIngests'] == 0,
             'Storage fixture acquired local ingest')
        for root in self.media_roots:
            need(not any(root.rglob('*')), 'Storage fixture wrote media')
        need(not any(path.startswith('/stream/')
                     for path in self.base.find.fixture.counts()),
             'Storage fixture fetched a stream route')

    def policy(self) -> dict[str, Any]:
        value = self.host.get('/settings')
        need(isinstance(value.get('storageRoot'), str) and value['storageRoot'],
             'Prerequisite: actual settings root unavailable')
        need(value['storageRootApproved'] is False
             and value['storagePolicyApproved'] is False,
             'Prerequisite: fixture must begin unapproved')
        return value

    def payload(self, settings: dict[str, Any]) -> dict[str, Any]:
        available = settings['availableFreeBytes']
        need(type(available) is int and available > 16777216,
             'Prerequisite: insufficient fixture disk space')
        reserve = min(67108864, available // 2)
        return {'freeSpaceReserveBytes': reserve,
                'quotaBytes': reserve + 268435456,
                'approveStorageRoot': True, 'approveStoragePolicy': True}

    def refused_without_changes(self, payload: dict[str, Any]) -> bool:
        before = self.base.snapshot()
        files = self.base.secret_files()
        hits = self.base.find.fixture.counts()
        presence = [root.exists() for root in self.media_roots]
        status, body = self.host.request('PATCH', '/settings', payload)
        # Independent assertions retain side-effect evidence even when status
        # fails on the old candidate. No state repair conceals a bad approval.
        with self.subTest(assertion='finite refusal'):
            need(status == 409 and isinstance(body, dict)
                 and body.get('code') == 'storage-root-changed',
                 'Expected HTTP409 storage-root-changed before storage consent')
        with self.subTest(assertion='no business or root identity writes'):
            need(self.base.snapshot() == before,
                 'Refused storage consent changed settings/version/root identity or business rows')
        with self.subTest(assertion='no directory creation'):
            need([root.exists() for root in self.media_roots] == presence,
                 'Refused storage consent created a media root')
        with self.subTest(assertion='private/provider state unchanged'):
            need(self.base.secret_files() == files
                 and self.base.find.fixture.counts() == hits,
                 'Storage refusal changed secrets or fetched provider data')
        with self.subTest(assertion='no path disclosure'):
            if isinstance(body, dict):
                allowed = {'type', 'title', 'status', 'code', 'requestId'}
                need(set(body) <= allowed, 'Root refusal exposes unexpected fields')
                encoded = intents.readiness.json.dumps(body)
                need(all(str(root) not in encoded and str(root).replace('\\', '/') not in encoded
                         for root in self.media_roots), 'Root refusal echoes a private path')
        return status == 409 and isinstance(body, dict) and body.get('code') == 'storage-root-changed'

    def test_missing_expected_root_refuses_before_writes(self) -> None:
        self.refused_without_changes(self.payload(self.policy()))

    def test_empty_expected_root_refuses_before_writes(self) -> None:
        self.refused_without_changes({**self.payload(self.policy()), 'expectedStorageRoot': ''})

    def test_restart_same_state_requires_fresh_literal_root_review(self) -> None:
        self.restart_root_review(True)

    def test_restart_old_client_missing_root_refuses_before_writes(self) -> None:
        self.restart_root_review(False)

    def test_approved_root_does_not_transfer_on_idle_restart(self) -> None:
        reviewed_a = self.policy()
        root_a = Path(reviewed_a['storageRoot'])
        approved = {**self.payload(reviewed_a),
                    'expectedStorageRoot': reviewed_a['storageRoot']}
        status, _ = self.host.request('PATCH', '/settings', approved)
        need(status == 204 and root_a.is_dir(),
             'Prerequisite: explicit actual root A approval failed')
        actual_a = self.host.get('/settings')
        need(actual_a['storageRootApproved'] is True
             and actual_a['storagePolicyApproved'] is True
             and actual_a['version'] == reviewed_a['version'] + 1,
             'Prerequisite: root A approval readback failed')
        with self.base.read_db() as db:
            policy_a = db.execute(
                'SELECT version,storage_approved,root_volume,root_file_id '
                'FROM settings WHERE id=1').fetchone()
        need(policy_a is not None and policy_a[1] == 1
             and bool(policy_a[2]) and bool(policy_a[3]),
             'Prerequisite: root A approval identity was not persisted')
        assert policy_a is not None
        need(not any(root_a.iterdir()), 'Prerequisite: root A must be empty')
        stat_a = root_a.stat()
        identity_a = (stat_a.st_dev, stat_a.st_ino)
        need(stat_a.st_ino != 0, 'Prerequisite: root A directory identity unavailable')
        before, files = self.base.snapshot(), self.base.secret_files()
        hits = self.base.find.fixture.counts()
        state, database = self.host.state, self.host.db
        self.host.stop()  # Existing helper stops only this fixture's owned process.
        runtime_b = self.fixture.root / 'runtime-approved-restart-b'
        need(runtime_b.is_relative_to(self.fixture.root) and not runtime_b.exists(),
             'Prerequisite: runtime B must be fresh owned scratch')
        runtime_b.mkdir()
        root_b = runtime_b / 'media'
        self.media_roots.append(root_b)
        self.host.root = runtime_b
        memory_guard()
        self.host.start()
        need(self.host.state == state and self.host.db == database,
             'Restart changed the encrypted state/database')
        need(self.fixture.fixture_login is not None, 'Owned login inputs unavailable')
        self.host.authenticate(*self.fixture.fixture_login)
        # Observe natural idle dispatch before any settings GET or new consent.
        created_without_consent = root_b.exists()
        deadline = time.monotonic() + 2.0
        while time.monotonic() < deadline:
            time.sleep(min(.05, max(0, deadline - time.monotonic())))
            created_without_consent |= root_b.exists()
        actual_b = self.host.get('/settings')
        health = self.host.get('/health')
        with self.subTest(assertion='idle restart creates no unconsented root'):
            need(not created_without_consent and not root_b.exists(),
                 'Idle recorder created root B using prior root A consent')
        with self.subTest(assertion='settings discloses actual root B'):
            need(actual_b.get('storageRoot') != reviewed_a['storageRoot']
                 and Path(actual_b['storageRoot']) == root_b,
                 'Restart settings did not disclose configured root B')
        with self.subTest(assertion='root consent does not transfer'):
            need(actual_b.get('storageRootApproved') is False,
                 'Settings transferred root A approval to root B')
        with self.subTest(assertion='policy consent does not transfer'):
            need(actual_b.get('storagePolicyApproved') is False,
                 'Settings claims approved storage policy for unreviewed root B')
        with self.subTest(assertion='health blocks unreviewed root'):
            need(health.get('storagePolicyConfigured') is False
                 and health.get('status') == 'notReady',
                 'Health claims configured storage after unconsented root change')
        with self.subTest(assertion='persisted A consent and version unchanged'):
            with self.base.read_db() as db:
                current = db.execute(
                    'SELECT version,storage_approved,root_volume,root_file_id '
                    'FROM settings WHERE id=1').fetchone()
            need(current == policy_a and actual_b.get('version') == policy_a[0]
                 and self.base.snapshot() == before,
                 'Idle restart silently rewrote approval identity/version or business state')
        with self.subTest(assertion='old empty directory identity retained'):
            need(root_a.is_dir(), 'Restart removed approved root A')
            current_a = root_a.stat()
            need((current_a.st_dev, current_a.st_ino) == identity_a
                 and not any(root_a.iterdir()),
                 'Restart replaced or wrote to approved root A')
        with self.subTest(assertion='encrypted and provider state unchanged'):
            need(self.base.secret_files() == files
                 and self.base.find.fixture.counts() == hits,
                 'Idle restart changed encrypted state or fetched provider data')
        # No B approval follows: preserve every regression failure for parent RED.

    def restart_root_review(self, bind_expected: bool) -> None:
        reviewed_a = self.policy()
        root_a = reviewed_a['storageRoot']
        frozen = self.payload(reviewed_a)
        if bind_expected:
            frozen['expectedStorageRoot'] = root_a
        before_restart = self.base.snapshot()
        files = self.base.secret_files()
        state, database = self.host.state, self.host.db
        self.host.stop()  # Only the process owned by this disposable fixture.
        runtime_b = self.fixture.root / 'runtime-b'
        need(runtime_b.is_relative_to(self.fixture.root) and not runtime_b.exists(),
             'Prerequisite: runtime B must be fresh owned scratch')
        runtime_b.mkdir()
        self.host.root = runtime_b
        self.media_roots.append(runtime_b / 'media')
        memory_guard()
        self.host.start()
        need(self.host.state == state and self.host.db == database,
             'Restart changed the encrypted state/database')
        need(self.fixture.fixture_login is not None, 'Owned login inputs unavailable')
        self.host.authenticate(*self.fixture.fixture_login)
        need(self.base.snapshot() == before_restart and self.base.secret_files() == files,
             'Restart/re-login changed business state or encrypted identity')
        # Submit the actual root A disclosure captured before restart, before
        # performing the fresh root B settings review.
        refused = self.refused_without_changes(frozen)
        if not refused:
            return  # Bad candidate already approved B; never repair or reapprove it.
        reviewed_b = self.policy()
        root_b = reviewed_b['storageRoot']
        need(root_b != root_a and Path(root_b) == runtime_b / 'media'
             and not Path(root_b).exists(),
             'Restart did not select the fresh, absent owned media root B')
        approved = {**self.payload(reviewed_b), 'expectedStorageRoot': root_b}
        status, _ = self.host.request('PATCH', '/settings', approved)
        need(status == 204, 'Fresh literal root B review must permit explicit approval')
        actual = self.host.get('/settings')
        need(actual['storageRoot'] == root_b
             and actual['storageRootApproved'] is True
             and actual['storagePolicyApproved'] is True
             and actual['retentionExecutionEnabled'] is reviewed_b['retentionExecutionEnabled']
             and actual['freeSpaceReserveBytes'] == approved['freeSpaceReserveBytes']
             and actual['quotaBytes'] == approved['quotaBytes']
             and actual['version'] == reviewed_b['version'] + 1,
             'Approved root B readback differs from explicit policy')
        with self.base.read_db() as db:
            row = db.execute('SELECT storage_approved,root_volume,root_file_id FROM settings WHERE id=1').fetchone()
            need(row[0] == 1 and bool(row[1]) and bool(row[2]),
                 'Explicit B approval did not persist root identity')
        need(Path(root_b).is_dir() and not Path(root_a).exists(),
             'Explicit B approval created an unexpected root')


def main() -> int:
    need(os.name == 'nt', 'Prerequisite: Windows real DPAPI required')
    need(len(sys.argv) == 2, 'Usage: storage-root-approval-http.py CANDIDATE')
    find.ARTIFACT = (find.REPO / sys.argv[1]).resolve()
    need((find.ARTIFACT / 'Dvr.Host.dll').is_file(), 'Prerequisite: candidate artifact missing')
    need((find.REPO / '.tools/dotnet/dotnet.exe').is_file(), 'Prerequisite: private SDK missing')
    need(find.SCRATCH.is_dir(), 'Prerequisite: explicit scratch missing')
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(StorageRootTests)
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == '__main__':
    sys.exit(main())
