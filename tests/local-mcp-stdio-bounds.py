"""Owned native stdio admission/frame regressions; parent owns execution.

Uses the pinned official SDK and existing native fixture, without protocol mocks.
Timing establishes only the observed cancellation window. It does not bound SDK
request tasks, write backpressure, or every possible cancellation interleaving.
"""
from __future__ import annotations

import asyncio
from contextlib import closing
import importlib.metadata
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile

SPEC = importlib.util.spec_from_file_location(
    'bounds_stdio_fixture', Path(__file__).with_name('local-mcp-control-stdio.py'))
assert SPEC is not None and SPEC.loader is not None
support = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(support)
writes, core, need = support.writes, support.core, support.need
fixture, base, auth = support.fixture, support.base, support.auth
PYTHON, SERVER = support.PYTHON, support.SERVER
ACTOR = support.ACTOR


def safe_failure(error):
    if isinstance(error, AssertionError):
        label = str(error)
        if label == 'available-memory-must-exceed-3GiB':
            return 'insufficient-available-memory'
        if re.fullmatch('[a-z0-9-]{1,120}', label):
            return label
    if isinstance(error, BaseExceptionGroup):
        for child in error.exceptions:
            label = safe_failure(child)
            if label != 'mcp-bounds-case-failed':
                return label
    return 'mcp-bounds-case-failed'


def closed_transport(error):
    # A timeout or arbitrary JSON-RPC/schema error is not proof of closure.
    import anyio
    from mcp.shared.exceptions import MCPError as McpError
    if isinstance(error, (anyio.EndOfStream, anyio.ClosedResourceError,
                          anyio.BrokenResourceError)):
        return True
    if isinstance(error, McpError):
        detail = error.error
        return (detail.code == -32000 and
                detail.message.lower().rstrip('.') == 'connection closed')
    if isinstance(error, BaseExceptionGroup):
        return bool(error.exceptions) and all(closed_transport(e) for e in error.exceptions)
    return False


def inspect(answer, host, key):
    support.private(answer.model_dump(by_alias=True, mode='json'), host, key)
    need(type(answer.structured_content) is dict, 'mcp-structured-result-required')
    return answer.structured_content


async def discovery(session):
    listed = await asyncio.wait_for(session.list_tools(), 1.0)
    names = [tool.name for tool in listed.tools]
    need(len(names) == len(set(names)) and
         {'control_capabilities', 'set_recording_keep', 'find_shows'} <= set(names),
         'mcp-bounds-discovery-invalid')


async def busy(session, host, key, owned, label):
    task = asyncio.create_task(session.call_tool(
        'control_capabilities', {}, read_timeout_seconds=20.0))
    owned.append(task)
    done, _ = await asyncio.wait({task}, timeout=1.0)
    need(task in done, label)
    answer = task.result()
    dto = inspect(answer, host, key)
    need(answer.is_error is True and dto == {'code': 'mcp-busy'}, label)
    await discovery(session)


async def admission(session, host, actor, key, checks):
    owned = []
    lock = sqlite3.connect(core.beneath(host.db, host.root), timeout=1)
    try:
        need(lock.execute('PRAGMA journal_mode').fetchone()[0].lower() == 'wal',
             'mcp-bounds-wal-required')
        lock.execute('BEGIN IMMEDIATE')
        for index in range(4):
            args = {ACTOR: actor, 'recording_id': f'guard-recording-{index:03d}',
                    'expected_recording_version': 1, 'keep': True}
            owned.append(asyncio.create_task(session.call_tool(
                'set_recording_keep', args, read_timeout_seconds=20.0)))
        # The official transport serializes each call. Discovery and a bounded
        # settling window allow callbacks to dispatch before testing admission.
        await discovery(session)
        await asyncio.sleep(0.15)
        await discovery(session)
        need(all(not task.done() for task in owned),
             'mcp-four-blocking-workers-not-observed')
        await busy(session, host, key, owned, 'mcp-worker-admission-unbounded')
        checks.append('mcp-four-worker-admission')
        original = owned[0]
        original.cancel()
        cancelled = await asyncio.gather(original, return_exceptions=True)
        need(isinstance(cancelled[0], asyncio.CancelledError),
             'mcp-caller-cancellation-not-observed')
        await asyncio.sleep(0.1)
        need(all(not task.done() for task in owned[1:4]),
             'mcp-blocking-window-ended-early')
        await busy(session, host, key, owned, 'mcp-cancelled-worker-capacity-released')
        checks.append('mcp-cancellation-retains-observed-worker-slot')
    finally:
        # Release before draining tasks or leaving either SDK context, including
        # RED/timeout paths: a shielded native command must be allowed to unwind.
        try:
            if lock.in_transaction:
                lock.rollback()
        finally:
            lock.close()
        if owned:
            settled = await asyncio.wait_for(asyncio.gather(
                *owned, return_exceptions=True), 25)
            for index, answer in enumerate(settled):
                if isinstance(answer, BaseException):
                    need(index == 0 and isinstance(answer, asyncio.CancelledError),
                         'mcp-owned-call-drain-failed')
                    continue
                dto = inspect(answer, host, key)
                if index < 4:
                    need(answer.is_error is False and dto == {
                        'recordingId': f'guard-recording-{index:03d}',
                        'recordingVersion': 2, 'keep': True},
                        'mcp-keep-drain-receipt-invalid')
    # Cancellation may precede HTTP dispatch; do not require its write to commit.
    # Recovery probes are reads only; no mutation is retried or given a new version.
    recovered = False
    for _ in range(10):
        answer = await asyncio.wait_for(session.call_tool(
            'control_capabilities', {}, read_timeout_seconds=20.0), 2)
        dto = inspect(answer, host, key)
        if answer.is_error is False:
            need(dto.get('scope') == 'full' and dto.get('actorUserId') == actor,
                 'mcp-recovery-actor-invalid')
            recovered = True
            break
        need(dto == {'code': 'mcp-busy'}, 'mcp-recovery-error-invalid')
        await asyncio.sleep(0.1)
    need(recovered, 'mcp-worker-capacity-not-recovered')
    checks.append('mcp-worker-capacity-recovered')


async def frames(session, host, actor, key, checks):
    # The SDK serializes this arguments object into the real RPC line. The
    # payload alone exceeds 65536 UTF-8 bytes; no handwritten wire parser exists.
    payload = 'x' * 70000
    need(len(payload.encode('utf-8')) > 65536, 'mcp-frame-probe-too-small')
    try:
        answer = await asyncio.wait_for(session.call_tool(
            'find_shows', {'search': payload}, read_timeout_seconds=20.0), 3)
        inspect(answer, host, key)
    except Exception as error:
        need(closed_transport(error), 'mcp-frame-closure-not-established')
    try:
        await asyncio.wait_for(session.list_tools(), 2)
    except Exception as error:
        need(closed_transport(error), 'mcp-frame-followup-closure-not-established')
    else:
        raise AssertionError('mcp-stdio-message-size-unbounded')
    checks.append('mcp-oversize-line-followup-fails-closed')


async def protocol(case, host, actor, key, checks):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client
    params = StdioServerParameters(command=str(PYTHON),
        args=[str(SERVER), *support.arguments(host)], env=support.child_env(host))
    completed = False
    try:
        with (host.root / 'sdk-private.log').open('w', encoding='utf-8') as log:
            async with stdio_client(params, errlog=log) as (read, write):
                async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                    await asyncio.wait_for(session.initialize(), 15)
                    await discovery(session)
                    caps = await asyncio.wait_for(session.call_tool(
                        'control_capabilities', {}, read_timeout_seconds=20.0), 5)
                    dto = inspect(caps, host, key)
                    need(caps.is_error is False and dto.get('scope') == 'full'
                         and dto.get('actorUserId') == actor, 'mcp-bounds-actor-invalid')
                    await case(session, host, actor, key, checks)
                    completed = True
    except Exception as error:
        if not (case is frames and completed and closed_transport(error)):
            raise


def exercise(case, host, checks):
    base.exercise(host)
    fixture.seed(host)
    before = writes.database(host)
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted, secrets = credential.read_bytes(), auth.secret_files(host.state)
    key = auth.unprotect(credential)
    users = host.rows('SELECT id FROM users')
    need(len(users) == 1, 'mcp-bounds-single-actor-required')
    actor = users[0]['id']
    try:
        asyncio.run(asyncio.wait_for(protocol(case, host, actor, key, checks), 70))
    finally:
        after = writes.database(host)
        changes = []
        if case is admission:
            for index in range(4):
                identity = f'guard-recording-{index:03d}'
                old, new = (writes.row(s, 'recordings', identity) for s in (before, after))
                need(old['version'] == 1 and old['keep_flag'] == 0,
                     'mcp-keep-baseline-invalid')
                need((new['version'], new['keep_flag']) in ((1, 0), (2, 1)),
                     'mcp-keep-transition-invalid')
                changes.append(('recordings', identity,
                                {'version': new['version'], 'keep_flag': new['keep_flag']}))
        writes.assert_delta(before, after, changes)
        need(not host.media.exists(), 'mcp-bounds-created-media')
        need(credential.read_bytes() == encrypted and
             auth.secret_files(host.state) == secrets, 'mcp-bounds-changed-credentials')
        for path in host.root.glob('*private.*'):
            need(path.stat().st_size <= 262144, 'mcp-bounds-log-too-large')
            raw = path.read_bytes()
            need(key not in raw and key.hex().encode() not in raw, 'mcp-key-in-log')
        checks.append('mcp-private-database-and-files-preserved')


def run_case(name, case, artifact):
    result = {'name': name, 'passed': False, 'checkNames': [], 'cleanupVerified': False}
    root = host = None
    try:
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix='stdio-bounds-',
                                                dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   Dvr__LocalMcpEnabled='true', DVR_ALLOW_SYNTHETIC_LOOPBACK='false',
                   DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(case, host, result['checkNames'])
        result['passed'] = True
    except Exception as error:
        result['failure'] = safe_failure(error)
    finally:
        try:
            if host is not None:
                need(host.p is None or isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
                for log in host.logs:
                    log.close()
            if root is not None:
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            result['cleanupVerified'] = root is None or not root.exists()
        except Exception:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
        result['count'] = len(result['checkNames'])
    return result


def main():
    result = {'passed': False, 'cases': [], 'count': 0}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        need(Path(sys.executable).resolve() == PYTHON.resolve(), 'private-sdk-python-required')
        need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (PYTHON, SERVER, core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        result['cases'] = [run_case(name, case, artifact) for name, case in
                           (('worker-admission', admission), ('raw-message-cap', frames))]
        result['count'] = sum(case['count'] for case in result['cases'])
        result['passed'] = all(case['passed'] for case in result['cases'])
    except Exception as error:
        result['failure'] = safe_failure(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
