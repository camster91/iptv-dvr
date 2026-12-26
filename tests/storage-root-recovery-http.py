"""Root-consent restart regression with owned failure-phase fixture injection.
Run: python tests/storage-root-recovery-http.py CANDIDATE
Real Windows HTTP/login/DPAPI/ACL; future API job, no provider streams.
"""
from __future__ import annotations

from contextlib import closing
import importlib.util
import os
from pathlib import Path
import sqlite3
import sys
import time
import unittest
import uuid
from typing import Any


def load(name: str, filename: str) -> Any:
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


roots = load('owned_recovery_root_approval', 'storage-root-approval-http.py')
intents = roots.intents
find = roots.find
need = roots.need


class PositiveRecoveryIntentFixture(intents.IntentTests):
    """Only this zero-media recovery fixture permits one historical lease."""
    recovery_job_id: str | None = None

    def no_provider_or_secret_changes(self) -> None:
        need(self.base.find.fixture.counts() == self.hits,
             'Recovery fetched provider metadata or streams')
        need(self.base.secret_files() == self.files,
             'Recovery changed private secret files')
        need(not any(path.startswith('/stream/') for path in self.hits),
             'Recovery fixture opened a stream')
        with self.read_db() as db:
            db.row_factory = sqlite3.Row
            leases = [dict(row) for row in db.execute('SELECT * FROM ingest_leases')]
            need(len(leases) == 1 and self.recovery_job_id is not None,
                 'Positive recovery requires exactly one historical lease')
            lease = leases[0]
            need(lease['job_id'] == self.recovery_job_id
                 and lease['state'] == 'released'
                 and lease['worker_phase'] == 'finalizing'
                 and lease['worker_state'] == 'none'
                 and lease['worker_generation'] == 0
                 and lease['child_pid'] is None
                 and lease['child_started_ms'] is None
                 and lease['local_closed_ms'] is not None
                 and lease['released_ms'] is not None
                 and lease['acquired_ms'] <= lease['local_closed_ms'] <= lease['released_ms'],
                 'Recovery lease lacks verified natural zero-worker release')
            need(db.execute("SELECT COUNT(*) FROM ingest_leases WHERE state IN "
                            "('active','draining','quarantine','lost') OR worker_state IN "
                            "('starting','running','uncertain')").fetchone()[0] == 0,
                 'Recovery retained an active fence or uncertain worker')
            need(db.execute('SELECT COUNT(*) FROM jobs WHERE start_ms<=?',
                            (int(time.time() * 1000) + 4 * 3600000,)).fetchone()[0] == 0,
                 'Recovery job escaped its safe future window')
        media = self.base.media
        need(media.is_dir() and sorted(path.name for path in media.iterdir()) == ['Other']
             and (media / 'Other').is_dir()
             and not any((media / 'Other').iterdir()),
             'Recovery wrote unexpected directories or actual media')


class StorageRootRecoveryTests(unittest.TestCase):
    def setUp(self) -> None:
        roots.memory_guard()
        fixture_type = (PositiveRecoveryIntentFixture
                        if self._testMethodName == 'test_original_root_restart_resumes_finalization'
                        else intents.IntentTests)
        self.fixture = fixture_type(
            'test_session_identity_is_authenticated_stable_and_business_read_only')
        self.addCleanup(self.cleanup_fixture)
        self.fixture.setUp()
        self.host = self.fixture.host
        self.base = self.fixture.base
        self.original_root = self.host.root

    def cleanup_fixture(self) -> None:
        host = getattr(self.fixture, 'host', None)
        try:
            if host is not None:
                host.stop()
                host.root = getattr(self, 'original_root', host.root)
        finally:
            need(self.fixture.doCleanups(), 'Owned recovery fixture cleanup failed')

    def rows(self, table: str) -> list[dict[str, Any]]:
        # Callers supply only fixed table names below, never external input.
        return self.fixture.rows('SELECT * FROM ' + table + ' ORDER BY 1')

    def test_finalizing_restart_cannot_transfer_root_consent(self) -> None:
        need(self.fixture.rows('SELECT enabled FROM channels WHERE id=?',
                               (self.base.feed['id'],)) == [{'enabled': 0}],
             'Prerequisite: selected fixture feed must begin disabled')
        review = self.fixture.approve_and_review()
        payload = self.fixture.body(review, str(uuid.uuid4()))
        status, receipt = self.fixture.intent_request('POST', '/recording-intents', payload)
        need(status == 201, 'Prerequisite: actual future intent creation failed')
        self.fixture.committed(receipt, payload)
        job_id, recording_id = receipt['jobId'], receipt['recordingId']
        for identity in (job_id, recording_id):
            need(uuid.UUID(identity).int != 0, 'Prerequisite: actual GUID identity required')
        need(self.fixture.rows('SELECT id FROM channels WHERE enabled=1')
             == [{'id': payload['feedId']}], 'Explicit activation selected another feed')
        need(len(self.rows('jobs')) == len(self.rows('recordings')) == 1,
             'Prerequisite: exactly one owned job and recording required')
        job = self.rows('jobs')[0]
        need(job['id'] == job_id and job['recording_id'] == recording_id
             and job['state'] == 'scheduled'
             and job['start_ms'] > int(time.time() * 1000) + 5 * 3600000,
             'Prerequisite: owned API job must remain safely future')
        root_a = self.base.media
        settings_a = self.host.get('/settings')
        need(settings_a['storageRootApproved'] is True
             and settings_a['storagePolicyApproved'] is True
             and Path(settings_a['storageRoot']) == root_a,
             'Prerequisite: explicit root A consent readback failed')
        need(root_a.is_dir() and not any(root_a.iterdir()),
             'Prerequisite: approved root A must contain no media')
        stat_a = root_a.stat()
        identity_a = (stat_a.st_dev, stat_a.st_ino)
        need(stat_a.st_ino != 0, 'Prerequisite: directory identity unavailable')
        policy_a = self.rows('settings')
        need(len(policy_a) == 1 and policy_a[0]['storage_approved'] == 1
             and policy_a[0]['root_volume'] and policy_a[0]['root_file_id'],
             'Prerequisite: root A identity must be persisted')
        need(not self.rows('ingest_leases') and not self.rows('recording_segments')
             and not self.rows('finalization_outputs'),
             'Prerequisite: fixture must have no workers, segments or journal')
        state, database = self.host.state, self.host.db
        self.host.stop()
        need(database.resolve().is_relative_to(self.fixture.root),
             'Failure-phase injection escaped owned database')
        # Deliberate interrupted-finalization injection, not normal API capture.
        # Keep the six-hour future window intact for the composed fixture checks.
        with closing(sqlite3.connect(database, timeout=5)) as db:
            need(db.execute("UPDATE jobs SET state='finalizing' WHERE id=? AND state='scheduled'",
                            (job_id,)).rowcount == 1, 'Owned job injection failed')
            need(db.execute("UPDATE recordings SET status='finalizing',capture_phase='finalizing' "
                            'WHERE id=? AND job_id=?',
                            (recording_id, job_id)).rowcount == 1,
                 'Owned recording injection failed')
            db.commit()
        tables = ('jobs', 'recordings', 'recording_intents', 'finalization_outputs',
                  'recording_segments', 'recording_epochs', 'gaps')
        before = {table: self.rows(table) for table in tables}
        files = self.base.secret_files()
        hits = self.base.find.fixture.counts()
        runtime_b = self.fixture.root / 'runtime-finalizing-restart-b'
        need(runtime_b.is_relative_to(self.fixture.root) and not runtime_b.exists(),
             'Prerequisite: runtime B must be fresh owned scratch')
        runtime_b.mkdir()
        root_b = runtime_b / 'media'
        self.host.root = runtime_b
        roots.memory_guard()
        self.host.start()
        need(self.host.state == state and self.host.db == database,
             'Restart changed state/database identity')
        need(self.fixture.fixture_login is not None, 'Owned login inputs unavailable')
        self.host.authenticate(*self.fixture.fixture_login)
        created = root_b.exists()
        deadline = time.monotonic() + 2.0
        while time.monotonic() < deadline:
            time.sleep(min(.05, max(0, deadline - time.monotonic())))
            created |= root_b.exists()
        settings_b = self.host.get('/settings')
        health = self.host.get('/health')
        with self.subTest(assertion='no unconsented filesystem writes'):
            need(not created and not root_b.exists(),
                 'Restart reconciliation created unapproved root B or Other')
        with self.subTest(assertion='interrupted business state preserved'):
            need({table: self.rows(table) for table in tables} == before,
                 'Unbound-root reconciliation rewrote A job/recording/journal business rows')
        with self.subTest(assertion='root B settings blocked'):
            need(Path(settings_b['storageRoot']) == root_b
                 and settings_b.get('storageRootApproved') is False
                 and settings_b.get('storagePolicyApproved') is False,
                 'Settings transferred root A consent to configured B')
        with self.subTest(assertion='root B health blocked'):
            need(health.get('status') == 'notReady'
                 and health.get('storagePolicyConfigured') is False,
                 'Health admitted unbound root B')
        with self.subTest(assertion='persisted root policy unchanged'):
            need(self.rows('settings') == policy_a
                 and settings_b.get('version') == policy_a[0]['version'],
                 'Recovery implicitly approved B or rewrote A policy/identity/version')
        with self.subTest(assertion='approved root A retained'):
            need(root_a.is_dir(), 'Recovery removed root A')
            current = root_a.stat()
            need((current.st_dev, current.st_ino) == identity_a
                 and not any(root_a.iterdir()), 'Recovery replaced or wrote root A')
        with self.subTest(assertion='no capture or uncertain ownership'):
            # A bad zero-media recovery can create a lease; never repair it.
            leases = self.rows('ingest_leases')
            need(not leases and health.get('activeLocalIngests') == 0,
                 'Unbound-root recovery acquired ingest/finalization ownership')
        with self.subTest(assertion='encrypted/provider state unchanged'):
            current_hits = self.base.find.fixture.counts()
            need(self.base.secret_files() == files and current_hits == hits
                 and not any(path.startswith('/stream/') for path in current_hits),
                 'Recovery changed encrypted files or fetched provider data/streams')
        # Stop the owned writer before integrity inspection and fixture disposal.
        self.host.stop()
        with self.subTest(assertion='SQLite integrity'):
            with self.fixture.read_db() as db:
                need(db.execute('PRAGMA integrity_check').fetchall() == [('ok',)],
                     'Owned SQLite integrity check failed')
        # No B approval, state repair, lease deletion or positive A recovery.


    def test_original_root_restart_resumes_finalization(self) -> None:
        # Reuse the unchanged negative case, including its explicit owned
        # interrupted-finalization injection and complete B refusal assertions.
        self.test_finalizing_restart_cannot_transfer_root_consent()
        need(self.host.root != self.original_root,
             'Prerequisite: blocked B runtime was not selected')
        root_b = self.host.root / 'media'
        root_a = self.base.media
        state, database = self.host.state, self.host.db
        policy_a = self.rows('settings')
        jobs, recordings = self.rows('jobs'), self.rows('recordings')
        need(len(jobs) == len(recordings) == 1,
             'Positive recovery requires exactly one owned job and recording')
        job, recording = jobs[0], recordings[0]
        job_id, recording_id = job['id'], recording['id']
        self.fixture.recovery_job_id = job_id
        need(job['state'] == recording['status'] == 'finalizing'
             and job['recording_id'] == recording_id
             and recording['job_id'] == job_id
             and recording['finished_ms'] is None,
             'Blocked B changed interrupted finalization truth')
        receipts = self.rows('recording_intents')
        need(len(receipts) == 1 and receipts[0]['job_id'] == job_id,
             'Original immutable receipt missing')
        receipt_path = '/recording-intents/' + receipts[0]['client_key']
        identity_a = (root_a.stat().st_dev, root_a.stat().st_ino)
        files, hits = self.base.secret_files(), self.base.find.fixture.counts()

        def authenticate() -> None:
            need(self.fixture.fixture_login is not None, 'Owned login unavailable')
            self.host.authenticate(*self.fixture.fixture_login)

        def read_receipt() -> dict[str, Any]:
            status, value = self.fixture.intent_request('GET', receipt_path)
            need(status == 200 and value.get('jobId') == job_id
                 and value.get('recordingId') == recording_id
                 and value.get('state') == 'committed'
                 and value.get('clientIntentKey') == receipts[0]['client_key'],
                 'Original key no longer reads the committed receipt')
            return value

        # B is already stopped by the negative case. No consent PATCH or DB
        # repair occurs: restore only the original owned runtime parent.
        self.host.root = self.original_root
        roots.memory_guard()
        self.host.start()
        need(self.host.state == state and self.host.db == database,
             'Restoration changed state/database identity')
        authenticate()
        deadline = time.monotonic() + 15
        while True:
            leases = self.rows('ingest_leases')
            if len(leases) == 1 and leases[0]['state'] == 'released':
                break
            need(time.monotonic() < deadline,
                 'Natural restart finalization did not release its lease')
            time.sleep(.05)
        settings = self.host.get('/settings')
        need(Path(settings['storageRoot']) == root_a
             and settings['storageRootApproved'] is True
             and settings['storagePolicyApproved'] is True
             and settings['version'] == policy_a[0]['version']
             and self.rows('settings') == policy_a,
             'Restored A did not retain its original consent/identity/policy')
        need((root_a.stat().st_dev, root_a.stat().st_ino) == identity_a
             and not root_b.exists(), 'Recovery replaced A or created B')
        final_job, final_recording = self.rows('jobs'), self.rows('recordings')
        need(len(final_job) == len(final_recording) == 1
             and final_job[0]['id'] == job_id
             and final_job[0]['recording_id'] == recording_id
             and final_job[0]['state'] == 'failed'
             and final_job[0]['reason'] == 'no-playable-media'
             and final_job[0]['version'] == job['version'] + 2
             and final_recording[0]['id'] == recording_id
             and final_recording[0]['job_id'] == job_id
             and final_recording[0]['status'] == 'failed'
             and final_recording[0]['capture_phase'] == 'finalizing'
             and final_recording[0]['finished_ms'] is not None
             and final_recording[0]['has_media'] == 0
             and final_recording[0]['published_path'] is None
             and final_recording[0]['published_volume'] is None
             and final_recording[0]['published_file_id'] is None
             and final_recording[0]['version'] == recording['version'] + 2,
             'Zero-media recovery did not finalize the exact pair truthfully once')
        need(all(not self.rows(table) for table in
                 ('recording_segments', 'recording_epochs', 'gaps', 'finalization_outputs')),
             'Zero-media recovery invented capture or publication evidence')
        need(self.host.get('/health').get('activeLocalIngests') == 0,
             'Recovery retained local ingest ownership')
        original_receipt = read_receipt()
        need(self.rows('recording_intents') == receipts,
             'Recovery rewrote the immutable original receipt')
        self.fixture.no_provider_or_secret_changes()

        # A second legitimate restart verifies terminal rows and the released
        # historical lease remain unchanged, without manufacturing closure.
        tables = ('jobs', 'recordings', 'recording_intents', 'ingest_leases',
                  'recording_segments', 'recording_epochs', 'gaps', 'finalization_outputs')
        terminal = {table: self.rows(table) for table in tables}
        self.host.stop()
        roots.memory_guard()
        self.host.start()
        need(self.host.state == state and self.host.db == database,
             'Idempotence restart changed state/database identity')
        authenticate()
        deadline = time.monotonic() + 2
        while True:
            need({table: self.rows(table) for table in tables} == terminal,
                 'Restart finalized terminal state again or acquired another lease')
            need(not root_b.exists(), 'Later restart created B')
            if time.monotonic() >= deadline:
                break
            time.sleep(.05)
        need(read_receipt() == original_receipt
             and self.rows('settings') == policy_a
             and self.base.secret_files() == files
             and self.base.find.fixture.counts() == hits
             and self.host.get('/health').get('activeLocalIngests') == 0,
             'Restart changed receipt, policy, secrets, provider state or ownership')
        need((root_a.stat().st_dev, root_a.stat().st_ino) == identity_a,
             'Later restart replaced approved A')
        self.fixture.no_provider_or_secret_changes()
        self.host.stop()
        with self.fixture.read_db() as db:
            need(db.execute('PRAGMA integrity_check').fetchall() == [('ok',)],
                 'Restored fixture SQLite integrity failed')


def main() -> int:
    need(os.name == 'nt', 'Prerequisite: Windows real DPAPI required')
    need(len(sys.argv) == 2, 'Usage: storage-root-recovery-http.py CANDIDATE')
    find.ARTIFACT = (find.REPO / sys.argv[1]).resolve()
    need((find.ARTIFACT / 'Dvr.Host.dll').is_file(), 'Prerequisite: candidate artifact missing')
    need((find.REPO / '.tools/dotnet/dotnet.exe').is_file(), 'Prerequisite: private SDK missing')
    need(find.SCRATCH.is_dir(), 'Prerequisite: explicit scratch missing')
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(StorageRootRecoveryTests)
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == '__main__':
    sys.exit(main())
