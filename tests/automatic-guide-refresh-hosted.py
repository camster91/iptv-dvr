"""Real hosted five-minute automatic guide-refresh integration coverage.
Usage: python tests/automatic-guide-refresh-hosted.py CANDIDATE
"""
from __future__ import annotations

from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import time
from typing import Any

SPEC = importlib.util.spec_from_file_location('automatic_refresh_find', Path(__file__).with_name('core-find-http.py'))
assert SPEC is not None and SPEC.loader is not None
m: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(m)

checks: list[str] = []
result: dict[str, Any] = {'passed': False, 'checks': checks, 'cleanupVerified': False}
credentials: dict[str, str] = {}
case: Any = None
original_authenticate = m.FindHost.authenticate


def need(value: Any, label: str) -> None:
    if not value:
        raise AssertionError(label)


def read(sql: str, args: tuple[Any, ...] = ()) -> list[tuple[Any, ...]]:
    with closing(sqlite3.connect(case.host.db.resolve().as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        return db.execute(sql, args).fetchall()


def write(sql: str, args: tuple[Any, ...] = ()) -> None:
    with closing(sqlite3.connect(case.host.db, timeout=5)) as db:
        with db:
            db.execute(sql, args)


def health() -> dict[str, Any]:
    status, body = case.host.request('GET', '/health')
    need(status == 200 and isinstance(body, dict), 'health-unavailable')
    return body


def refresh(whole: dict[str, Any]) -> dict[str, Any]:
    value = whole.get('automaticGuideRefresh')
    need(isinstance(value, dict), 'automatic-refresh-health-missing')
    return value


def provider_counts() -> dict[str, int]:
    return case.fixture.counts()


def count(counts: dict[str, int], path: str) -> int:
    return int(counts.get(path, 0))


def browser_prerequisites() -> tuple[str, Path, Path]:
    node = shutil.which('node')
    module = Path(os.environ.get('PLAYWRIGHT_MODULE', ''))
    chrome = Path(os.environ.get('PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH', ''))
    need(node is not None and module.is_dir() and chrome.is_file(), 'browser-prerequisite-missing')
    return node, module, chrome


def browser_status(origin: str, username: str, password: str) -> bool:
    node, module, chrome = browser_prerequisites()
    script = r'''
const {createRequire}=await import('node:module');
const require=createRequire(process.cwd()+'/fixture.cjs');
const {chromium}=require(process.env.PLAYWRIGHT_MODULE);
let raw='';for await(const part of process.stdin)raw+=part;
const input=JSON.parse(raw);const browser=await chromium.launch({headless:true,executablePath:process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
try{const context=await browser.newContext();try{const page=await context.newPage();page.setDefaultTimeout(15000);await page.goto(input.origin+'/guide');await page.getByLabel('Username',{exact:true}).fill(input.username);await page.getByLabel('Password',{exact:true}).fill(input.password);await page.getByRole('button',{name:'Sign in',exact:true}).click();await page.locator('summary').filter({hasText:/^More$/}).click();await page.getByRole('button',{name:'System status',exact:true}).click();await page.getByText('Last guide refresh succeeded.',{exact:true}).waitFor();if(await page.getByText('Guide metadata is current',{exact:true}).count())throw Error('old-global-wording');console.log('{"passed":true}');}finally{await context.close();}}finally{await browser.close();}
'''
    env = os.environ.copy()
    env.update(PLAYWRIGHT_MODULE=str(module), PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH=str(chrome))
    completed = subprocess.run([node, '--input-type=module', '-e', script], input=json.dumps({'origin': origin, 'username': username, 'password': password}), text=True, capture_output=True, timeout=90, env=env)
    need(completed.returncode == 0 and completed.stdout.strip() == '{"passed":true}', 'guide-ui-status-failed')
    return True


try:
    need(len(sys.argv) == 2, 'usage')
    browser_prerequisites()
    m.ARTIFACT = Path(sys.argv[1]).resolve()
    need((m.ARTIFACT / 'Dvr.Host.dll').is_file(), 'candidate-missing')

    def capture(self: Any, username: str, password: str) -> Any:
        credentials.update(username=username, password=password)
        return original_authenticate(self, username, password)

    m.FindHost.authenticate = capture
    case = m.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
    case.setUp()
    m.FindHost.authenticate = original_authenticate
    need(set(credentials) == {'username', 'password'}, 'fixture-login-not-captured')
    selected, other = case.sources['one'], case.sources['two']
    selected_before = read('SELECT version,last_import_ms FROM sources WHERE id=?', (selected,))
    other_before = read('SELECT version,last_import_ms FROM sources WHERE id=?', (other,))
    actor_rows = read('SELECT id,auth_version FROM users WHERE username=?', (credentials['username'],))
    need(len(selected_before) == len(other_before) == len(actor_rows) == 1, 'owned-fixture-prerequisite-missing')
    selected_version = int(selected_before[0][0])
    other_version = int(other_before[0][0])
    actor_id, actor_version = str(actor_rows[0][0]), int(actor_rows[0][1])
    baseline_hits = provider_counts()
    paths = {'selectedPlaylist': '/one.m3u', 'selectedGuide': '/one.xml', 'otherPlaylist': '/two.m3u', 'otherGuide': '/two.xml'}

    case.host.stop()
    write('UPDATE sources SET last_import_ms=0 WHERE id=?', (selected,))
    need(read('SELECT last_import_ms FROM sources WHERE id=?', (selected,)) == [(0,)], 'stale-seed-failed')
    need(read('SELECT last_import_ms FROM sources WHERE id=?', (other,)) == [(other_before[0][1],)], 'nonselected-source-mutated')

    target = [str(m.REPO / '.tools/dotnet/dotnet.exe'), str(m.ARTIFACT / 'Dvr.Host.dll')]
    real_popen = m.identity.subprocess.Popen
    intercepted = 0

    def configured_popen(args: Any, *extra: Any, **kwargs: Any) -> Any:
        nonlocal_intercepted[0] += 1
        need(isinstance(args, list) and args == target, 'unexpected-host-command')
        env = dict(kwargs['env'])
        env.update({'Dvr__AutomaticGuideRefreshEnabled': 'true', 'Dvr__LocalMcpScope': 'full', 'Dvr__LocalMcpActorUserId': actor_id, 'Dvr__LocalMcpActorAuthVersion': str(actor_version)})
        kwargs['env'] = env
        return real_popen(args, *extra, **kwargs)

    nonlocal_intercepted = [0]
    started = time.monotonic()
    m.identity.subprocess.Popen = configured_popen
    try:
        case.host.start()
    finally:
        m.identity.subprocess.Popen = real_popen
    need(nonlocal_intercepted[0] == 1, 'host-interceptor-not-exactly-once')
    original_authenticate(case.host, credentials['username'], credentials['password'])
    checks.append('real-host-restarted-with-scoped-machine-actor')

    boundary = started + 295.0
    while time.monotonic() < boundary:
        state = refresh(health())
        need(state.get('code') != 'ok' and state.get('lastSuccessMs') is None, 'startup-grace-reported-success')
        now_hits = provider_counts()
        need(all(count(now_hits, paths[name]) == count(baseline_hits, paths[name]) for name in paths), 'provider-contact-before-startup-grace')
        need(int(read('SELECT version FROM sources WHERE id=?', (selected,))[0][0]) == selected_version, 'selected-version-changed-before-grace')
        need(int(read('SELECT version FROM sources WHERE id=?', (other,))[0][0]) == other_version, 'other-version-changed-before-grace')
        time.sleep(0.2)
    checks.append('wall-clock-startup-grace-without-provider-contact')

    first_contact: float | None = None
    successful: dict[str, Any] | None = None
    deadline = started + 335.0
    while time.monotonic() < deadline:
        now_hits = provider_counts()
        if first_contact is None and (count(now_hits, paths['selectedPlaylist']) > count(baseline_hits, paths['selectedPlaylist']) or count(now_hits, paths['selectedGuide']) > count(baseline_hits, paths['selectedGuide'])):
            first_contact = time.monotonic()
        state = refresh(health())
        if state.get('code') == 'ok' and state.get('lastSuccessMs') is not None:
            successful = state
            break
        time.sleep(0.2)
    need(successful is not None and first_contact is not None, 'scheduled-import-timeout')
    elapsed = first_contact - started
    need(elapsed >= 295.0 and elapsed < 335.0, 'five-minute-startup-timer-not-observed')
    result['observedElapsedSeconds'] = round(elapsed, 3)

    final_hits = provider_counts()
    need(count(final_hits, paths['selectedPlaylist']) == count(baseline_hits, paths['selectedPlaylist']) + 1 and count(final_hits, paths['selectedGuide']) == count(baseline_hits, paths['selectedGuide']) + 1, 'selected-provider-not-hit-exactly-once')
    need(count(final_hits, paths['otherPlaylist']) == count(baseline_hits, paths['otherPlaylist']) and count(final_hits, paths['otherGuide']) == count(baseline_hits, paths['otherGuide']), 'nonselected-provider-contacted')
    need(int(read('SELECT version FROM sources WHERE id=?', (selected,))[0][0]) == selected_version + 1, 'selected-source-version-not-incremented-once')
    need(int(read('SELECT version FROM sources WHERE id=?', (other,))[0][0]) == other_version, 'nonselected-source-version-changed')
    need(successful.get('enabled') is True and successful.get('actorConfigured') is True and successful.get('sourceId') == selected and successful.get('quarantined') is False, 'success-status-not-configured')
    need(isinstance(successful.get('lastAttemptMs'), int) and successful['lastAttemptMs'] > 0 and isinstance(successful.get('lastSuccessMs'), int) and successful['lastSuccessMs'] > 0 and successful.get('lastSuccessMs') <= successful.get('lastAttemptMs'), 'success-timestamps-invalid')
    need(read('SELECT source_id FROM automatic_guide_refresh_run WHERE id=1') == [(None,)], 'automatic-refresh-run-still-active')
    final_health = health()
    need(int(final_health.get('activeLocalIngests', -1)) == 0, 'active-local-ingest-remained')
    need(not any(path.startswith('/stream/') for path in final_hits), 'capture-or-stream-route-contacted')
    need(read('SELECT COUNT(*) FROM jobs') == [(0,)] and read('SELECT COUNT(*) FROM recordings') == [(0,)], 'capture-created')
    checks.append('single-due-source-real-scheduled-import-and-idle-cleanup')

    if browser_status(case.host.origin, credentials['username'], credentials['password']):
        checks.append('real-guide-ui-success-status')
    else:
        raise AssertionError('browser-not-exercised')
    result['passed'] = True
except Exception as error:
    result['failure'] = str(error) if isinstance(error, AssertionError) and str(error).replace('-', '').isalnum() else type(error).__name__
finally:
    m.FindHost.authenticate = original_authenticate
    credentials.clear()
    root = Path(case.temp.name) if case is not None and hasattr(case, 'temp') else None
    if case is not None:
        case.host.stop()
        cleaned = case.doCleanups()
        result['cleanupVerified'] = bool(cleaned and root is not None and not root.exists())
    result['passed'] = bool(result['passed'] and result['cleanupVerified'])
print(json.dumps(result, allow_nan=False))
sys.exit(0 if result['passed'] else 1)
