"""Native API pages versus delivered official SDK dual-envelope budget.
Run against an owned private candidate; no retries or reduced pages.
"""
from __future__ import annotations

import importlib.util
import json
from pathlib import Path


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


stdio = load('budget_api_stdio', 'local-api-credential-stdio.py')
guards = load('budget_owned_rows', 'local-mcp-control-guards.py')
http, need = stdio.http, stdio.need
LIMIT = 262144
PREFIX = 'budget-"\\\U0001f4fa-'
EXPECTED_TITLE = PREFIX + 'x' * (4096 - len(PREFIX.encode('utf-8')) - 4) + '\U0001f680'
# Exercise native rune-aware clipping without changing the full legal DTO title.
STORED_TITLE = EXPECTED_TITLE + '\U0001f680-clipped-tail'


def budget(host, created, run):
    from mcp.types import CallToolResult, TextContent

    need(len(EXPECTED_TITLE.encode('utf-8')) == 4096,
         'budget-title-fixture-invalid')
    guards.seed(host, count=40, title=STORED_TITLE)
    need(host.rows('SELECT COUNT(*) n FROM jobs')[0]['n'] == 40
         and host.rows('SELECT COUNT(*) n FROM recordings')[0]['n'] == 40,
         'budget-owned-row-count-invalid')
    secret = bytes.fromhex(created['token'].rsplit('.', 1)[1])
    proxy = http.PublicProxy(host.origin)
    pages = {}

    # Establish both native prerequisites before either bridge invocation.
    for tool, operation, prefix, fields in (
        ('list_jobs', 'jobs', 'guard-job-', guards.JOB_FIELDS),
        ('list_recordings', 'recordings', 'guard-recording-', guards.REC_FIELDS),
    ):
        path = (http.PREFIX + '/' + operation + '?expectedActorUserId='
                + created['actorUserId'] + '&limit=40')
        status, page = http.signed_get(proxy, created['id'], secret, path)
        # signed_get verifies the response MAC and actual native byte cap.
        need(status == 200 and set(page) == {'items', 'nextCursor'}
             and type(page['items']) is list and len(page['items']) == 40
             and page['nextCursor'] is None,
             'budget-native-page-invalid')
        need(all(type(item) is dict and set(item) == fields
                 for item in page['items']), 'budget-native-fields-invalid')
        need([item['id'] for item in page['items']]
             == [prefix + f'{n:03}' for n in range(40)],
             'budget-native-ids-invalid')
        need(all(item['title'] == EXPECTED_TITLE for item in page['items']),
             'budget-native-title-invalid')
        answer = CallToolResult(
            content=[TextContent(type='text', text=json.dumps(
                page, ensure_ascii=False, separators=(',', ':'), allow_nan=False))],
            structured_content=page, is_error=False)
        envelope = json.dumps(answer.model_dump(by_alias=True, mode='json'),
                              ensure_ascii=False, separators=(',', ':'),
                              allow_nan=False).encode('utf-8')
        need(len(envelope) > LIMIT, 'budget-sdk-envelope-not-oversized')
        pages[tool] = page
        http.check(True, 'budget-native-' + operation + '-forty-full-titles')

    failed = []
    for tool, page in pages.items():
        try:
            run(tool, {stdio.ACTOR: created['actorUserId'], 'limit': 40},
                expected_page=page)
        except AssertionError as error:
            if str(error) != 'bridge-result-invalid':
                raise
            failed.append(tool)
        else:
            http.check(True, 'budget-delivered-' + tool.replace('_', '-') + '-bounded')
    # Exercise each tool exactly once even when both exhibit the same RED.
    need(not failed, 'bridge-result-invalid')


def desktop(host, created):
    return stdio.desktop(host, created, page_callback=budget)


def exercise(host):
    stdio.original_exercise(host, desktop_callback=desktop)


http.exercise = exercise

if __name__ == '__main__':
    raise SystemExit(http.main())
