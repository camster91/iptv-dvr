"""Native desktop API credential acceptance; uses the existing owned HTTP host.
Apply this file and the HTTP callback edits before applying product changes.
"""
from __future__ import annotations

import asyncio
import importlib.metadata
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys

SPEC = importlib.util.spec_from_file_location(
    'api_http_fixture', Path(__file__).with_name('local-api-credential-http.py'))
assert SPEC is not None and SPEC.loader is not None
http = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(http)
core, need = http.core, http.need
PYTHON = core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe'
SERVER = core.REPO / 'tools/dvr-mcp/server.py'
BRIDGE = SERVER.with_name('call.py')
IMPORTER = SERVER.with_name('import-credential.py')
READS = {'control_capabilities', 'health', 'settings', 'list_jobs', 'list_recordings'}
ACTOR = 'expected_actor_user_id'


def desktop(host, created, *, page_callback=None):
    need(IMPORTER.is_file(), 'api-credential-desktop-import-missing')
    need(Path(sys.executable).resolve() == PYTHON.resolve(), 'private-sdk-python-required')
    need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
    spec = importlib.util.spec_from_file_location('desktop_import', IMPORTER)
    need(spec is not None and spec.loader is not None, 'api-credential-import-spec-invalid')
    sys.path.insert(0, str(SERVER.parent))
    try:
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
    finally:
        sys.path.pop(0)
    root = host.root / 'desktop-private'
    token = created['token']
    key = bytes.fromhex(token.rsplit('.', 1)[1])
    module.import_token(str(root), token)
    encrypted = (root / 'local-mcp/credential.dpapi').read_bytes()
    need(token.encode() not in encrypted and key not in encrypted
         and key.hex().encode() not in encrypted, 'api-credential-desktop-plaintext')
    import win32crypt
    clear = win32crypt.CryptUnprotectData(encrypted, None, None, None, 1)[1]
    payload = json.loads(clear.decode('utf-8'))
    need(payload == {'version': 1, 'id': created['id'], 'secret': key.hex()},
         'api-credential-desktop-dpapi-binding-invalid')
    del clear, payload
    try:
        module.import_token(str(root), token)
    except Exception:
        pass
    else:
        raise AssertionError('api-credential-desktop-overwrite-accepted')
    need((root / 'local-mcp/credential.dpapi').read_bytes() == encrypted,
         'api-credential-desktop-overwrite-changed-store')
    # An intermediate junction must not select an otherwise valid DPAPI store.
    alias = host.root / 'alias-ancestor'
    made = subprocess.run(['cmd.exe', '/d', '/c', 'mklink', '/J', str(alias), str(host.root)],
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=10,
                          creationflags=subprocess.CREATE_NO_WINDOW)
    need(made.returncode == 0, 'owned-junction-setup-failed')
    try:
        try:
            module.import_token.__globals__['load_credential'](str(alias / 'desktop-private'))
        except Exception as error:
            need(getattr(error, 'code', None) == 'credential-unavailable',
                 'api-credential-junction-refusal-invalid')
        else:
            raise AssertionError('api-credential-runtime-ancestor-junction-accepted')
    finally:
        os.rmdir(alias)  # Removes only this owned junction, not its target.
    http.check(True, 'api-credential-runtime-ancestor-pinned')

    # Same-user native fixture: synchronize replacement attempts with the real
    # credential read and real CurrentUser DPAPI decrypt. No HTTP is needed.
    import threading
    import win32file
    native_client = sys.modules['client']
    ancestor = host.root / 'during-load-ancestor'
    ancestor.mkdir()
    during_root = ancestor / 'desktop-private'
    module.import_token(str(during_root), token)
    during_encrypted = (during_root / 'local-mcp/credential.dpapi').read_bytes()
    load = module.import_token.__globals__['load_credential']
    targets = (ancestor, during_root, during_root / 'local-mcp')
    gates = [(threading.Event(), threading.Event()) for _ in range(2)]
    outcomes = []
    worker_failures = []
    stage_calls = [0, 0]
    forbidden_calls = [0, 0]
    real_read = win32file.ReadFile
    real_unprotect = win32crypt.CryptUnprotectData
    real_send = native_client.Client._send
    real_fallback = native_client.unprotect_native

    def replace_during_load():
        try:
            for requested, finished in gates:
                try:
                    if not requested.wait(10):
                        worker_failures.append('synchronization-timeout')
                        return
                    for target in targets:
                        parked = target.with_name(target.name + '-parked')
                        try:
                            os.rename(target, parked)
                        except OSError as error:
                            outcomes.append(getattr(error, 'winerror', None))
                        else:
                            # Restore immediately even when testing vulnerable code.
                            outcomes.append(0)
                            os.rename(parked, target)
                finally:
                    finished.set()
        except Exception:
            worker_failures.append('replacement-worker-failed')

    def checkpoint(stage):
        stage_calls[stage] += 1
        requested, finished = gates[stage]
        requested.set()
        need(finished.wait(10), 'api-credential-load-replacement-timeout')

    def synchronized_read(*arguments, **keywords):
        checkpoint(0)
        return real_read(*arguments, **keywords)

    def synchronized_unprotect(*arguments, **keywords):
        result = real_unprotect(*arguments, **keywords)
        # Pause after native DPAPI succeeds, before the private reader returns.
        checkpoint(1)
        return result

    def forbidden_send(*arguments, **keywords):
        forbidden_calls[0] += 1
        raise AssertionError('api-credential-load-http-attempted')

    def forbidden_fallback(*arguments, **keywords):
        forbidden_calls[1] += 1
        raise AssertionError('api-credential-load-fallback-attempted')

    worker = threading.Thread(target=replace_during_load, daemon=True)
    win32file.ReadFile = synchronized_read
    win32crypt.CryptUnprotectData = synchronized_unprotect
    native_client.Client._send = forbidden_send
    native_client.unprotect_native = forbidden_fallback
    worker.start()
    try:
        loaded = load(str(during_root))
        need(loaded == (created['id'], key),
             'api-credential-during-load-binding-invalid')
        del loaded
    finally:
        win32file.ReadFile = real_read
        win32crypt.CryptUnprotectData = real_unprotect
        native_client.Client._send = real_send
        native_client.unprotect_native = real_fallback
        for requested, _ in gates:
            requested.set()
        worker.join(15)
        need(not worker.is_alive(), 'api-credential-load-worker-stop-unverified')
    need(not worker_failures and stage_calls == [1, 1]
         and len(outcomes) == 6 and all(value in (5, 32) for value in outcomes),
         'api-credential-during-load-replacement-not-blocked-' + '-'.join(str(v) for v in outcomes) + '-calls-' + '-'.join(str(v) for v in stage_calls))
    need(forbidden_calls == [0, 0],
         'api-credential-during-load-http-or-fallback')
    need((during_root / 'local-mcp/credential.dpapi').read_bytes() == during_encrypted,
         'api-credential-during-load-store-changed')

    # Once loading releases its handles, the same user's rename and junction
    # replacement must succeed. This also checks that the reader leaked no pins.
    parked = ancestor.with_name(ancestor.name + '-parked')
    os.rename(ancestor, parked)
    junction_created = False
    try:
        made = subprocess.run(
            ['cmd.exe', '/d', '/c', 'mklink', '/J', str(ancestor), str(host.root)],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=10,
            creationflags=subprocess.CREATE_NO_WINDOW)
        junction_created = made.returncode == 0
        need(junction_created, 'api-credential-after-load-junction-setup-failed')
    finally:
        if junction_created:
            os.rmdir(ancestor)
        os.rename(parked, ancestor)
    need(load(str(during_root)) == (created['id'], key),
         'api-credential-after-load-binding-invalid')
    http.check(True, 'api-credential-runtime-during-load-replacement-blocked')
    env = {k: v for k, v in core.child_env().items()
           if not k.lower().startswith(('python', 'dvr'))}
    env.update(TEMP=str(host.root), TMP=str(host.root), TMPDIR=str(host.root))
    args = ['--scope', 'full', '--auth-mode', 'api-credential',
            '--state-root', str(root), '--base-url', host.origin]

    async def inventory():
        from mcp import ClientSession
        from mcp.client.stdio import StdioServerParameters, stdio_client
        params = StdioServerParameters(command=str(PYTHON),
            args=[str(SERVER), *args], env=env)
        with open(os.devnull, 'w') as log:
            async with stdio_client(params, errlog=log) as (read, write):
                async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                    initialized = await session.initialize()
                    listed = await session.list_tools()
                    need(len(listed.tools) == 5 and {t.name for t in listed.tools} == READS,
                         'api-credential-sdk-inventory-invalid')
                    need('read-only' in (initialized.instructions or '').lower(),
                         'api-credential-sdk-grant-description-invalid')
                    for tool in listed.tools:
                        hints = tool.annotations
                        need(hints is not None and hints.read_only_hint is True
                             and hints.destructive_hint is False
                             and hints.open_world_hint is False,
                             'api-credential-sdk-hints-invalid')
                    refused = await session.call_tool('status', {})
                    need(refused.is_error is True and refused.structured_content ==
                         {'code': 'unknown-tool'}, 'api-credential-sdk-extra-tool-accepted')
    asyncio.run(asyncio.wait_for(inventory(), 45))

    def run(name, arguments, error=None, selected_root=root, bridge_error=None,
            expected_page=None):
        selected_args = list(args)
        selected_args[selected_args.index('--state-root') + 1] = str(selected_root)
        process = subprocess.Popen([str(PYTHON), str(BRIDGE), *selected_args],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            env=env, creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            out, err = process.communicate(json.dumps(
                {'tool': name, 'arguments': arguments}, allow_nan=False).encode(), timeout=45)
        finally:
            if process.poll() is None:
                core.stop(process)
            need(process.poll() is not None, 'owned-bridge-stop-unverified')
        need(len(out) <= 262145 and len(err) <= 262144,
             'api-credential-sdk-output-too-large')
        for raw in (out, err):
            need(token.encode() not in raw and key not in raw and key.hex().encode() not in raw,
                 'api-credential-sdk-secret-disclosed')
        need(not err, 'api-credential-sdk-diagnostics')
        result = json.loads(out)
        if expected_page is not None:
            if type(result) is dict and type(result.get('bridgeFailure')) is dict:
                code = result['bridgeFailure'].get('code')
                need(code not in ('bridge-result-invalid', 'bridge-transport-failed'), code)
            need(out.endswith(b'\n') and len(out[:-1]) <= 262144,
                 'budget-delivered-envelope-too-large')
            need(result != {'bridgeFailure': {
                'code': 'bridge-result-invalid', 'outcome': 'unknown'}},
                'bridge-result-invalid')
            need(type(result) is dict, 'budget-delivered-result-invalid')
            if result.get('isError') is True:
                error = 'response-too-large'
        if bridge_error is not None:
            need(process.returncode == 1 and result == {'bridgeFailure': {
                'code': bridge_error, 'outcome': 'unknown'}},
                'api-credential-bridge-refusal-invalid')
            return None
        need(process.returncode == 0 and type(result) is dict
             and result.get('isError') is (error is not None)
             and type(result.get('structuredContent')) is dict
             and type(result.get('content')) is list,
             'api-credential-sdk-result-invalid')
        dto = result['structuredContent']
        need(len(result['content']) == 1
             and json.loads(result['content'][0]['text']) == dto,
             'api-credential-sdk-dual-result-invalid')
        if error is not None:
            need(dto == {'code': error}, 'api-credential-sdk-refusal-fidelity')
        elif expected_page is not None:
            need(dto == expected_page, 'budget-delivered-page-changed')
        return dto

    actor = created['actorUserId']
    for name in sorted(READS):
        dto = run(name, {} if name == 'control_capabilities' else {ACTOR: actor})
        if name == 'control_capabilities':
            need(dto.get('scope') == 'read' and dto.get('actorUserId') == actor
                 and dto.get('actorAuthVersion') == created['actorAuthVersion'],
                 'api-credential-sdk-capabilities-invalid')
    run('health', {ACTOR: 'wrong-actor'}, 'machine-actor-changed')
    run('health', {ACTOR: actor}, 'credential-unavailable',
        selected_root=host.root / 'desktop-missing')
    run('status', {}, bridge_error='bridge-tool-unavailable')
    run('set_recording_keep', {ACTOR: actor, 'recording_id': 'unused',
        'expected_recording_version': 1, 'keep': True},
        bridge_error='bridge-tool-unavailable')
    need((root / 'local-mcp/credential.dpapi').read_bytes() == encrypted,
         'api-credential-sdk-store-changed')
    http.check(True, 'api-credential-desktop-sdk-five-reads')
    if page_callback is not None:
        page_callback(host, created, run)

    def revoked():
        run('health', {ACTOR: actor}, 'api-credential-revoked')
        need((root / 'local-mcp/credential.dpapi').read_bytes() == encrypted,
             'api-credential-sdk-revocation-changed-store')
        http.check(True, 'api-credential-desktop-sdk-revoked-after-restart')
    return revoked


original_exercise = http.exercise


def exercise(host):
    original_exercise(host, desktop_callback=desktop)


http.exercise = exercise

if __name__ == '__main__':
    raise SystemExit(http.main())
