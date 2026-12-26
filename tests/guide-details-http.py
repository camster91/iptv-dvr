"""Private native HTTP tracer for XMLTV details exposed by Find airings.

Parent owns execution. Never opens provider streams.
Expected first RED on the current implementation: guide-details-missing.
"""
from __future__ import annotations

from datetime import timedelta
import importlib.util
import json
import os
from pathlib import Path
import re
import sys
import time
import urllib.parse

SPEC = importlib.util.spec_from_file_location(
    'guide_details_guards',
    Path(__file__).with_name('local-mcp-provider-refresh-guards-http.py'))
assert SPEC is not None and SPEC.loader is not None
g = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(g)

DETAILS = frozenset(('subtitle', 'description', 'seasonNumber',
                     'episodeNumber', 'originalAirDate', 'isNew', 'isRepeat'))
LEGACY = frozenset(('id', 'title', 'startUtcMs', 'endUtcMs',
                    'episodeIdentityVerified', 'feedCount', 'sourceName'))


def qualify(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    checks.append('native-ui-full-actor-baseline')
    start = server.start
    g.need(int(start.timestamp() * 1000) > int(time.time() * 1000) + 18000000,
           'guide-details-fixture-not-future')
    starts = [start + timedelta(minutes=30 * index) for index in range(5)]
    extras = (
        '<sub-title>The Pilot</sub-title><desc>Anna returns home.</desc>'
        '<episode-num system="xmltv_ns">0.0.</episode-num>'
        '<date>20201005</date><new/>',
        '<sub-title>Second Chances</sub-title><desc>A case with history.</desc>'
        '<episode-num system="onscreen">S01E02</episode-num>'
        '<previously-shown start="20201012000000 +0000"/>',
        '',
        '<desc>' + ('é' * 949) + '\n\n' + ('é' * 949) + '</desc>',
        '<desc>Line one.\nLine two.</desc>',
    )
    server.guide = ('<tv>' + ''.join(
        f'<programme channel="shared" start="{when:%Y%m%d%H%M%S} +0000" '
        f'stop="{when + timedelta(minutes=30):%Y%m%d%H%M%S} +0000">'
        "<title>Anna's Inn</title><category>Series</category>"
        + extra + '</programme>'
        for when, extra in zip(starts, extras)) + '</tv>').encode('utf-8')

    response = g.send(machine, key, g.envelope(actor, source, key, 1))
    g.need(response[0] == 200, 'guide-details-refresh-not-200')
    receipt = g.support.decode(response)
    g.need(isinstance(receipt, dict)
           and set(receipt) == {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
           and receipt['sourceId'] == source
           and type(receipt['version']) is int and receipt['version'] == 2
           and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0
           and receipt['metadataOnly'] is True,
           'guide-details-refresh-receipt-invalid')
    checks.append('guide-details-actor-bound-refresh')

    values = {
        'search': "Anna's Inn", 'limit': 10,
        'fromUtcMs': int((start - timedelta(hours=1)).timestamp() * 1000),
        'toUtcMs': int((starts[-1] + timedelta(hours=1)).timestamp() * 1000),
    }

    def page(path):
        target = path + '?' + urllib.parse.urlencode(values)
        proof = g.auth.request_proof(key, 'GET', target, b'')
        answer = g.auth.Client.rawsend(machine, 'GET', target, b'', proof)
        g.auth.verify_response(answer, key, proof)
        g.need(not any(c.name == 'dvr_session' for c in machine.jar),
               'guide-details-machine-session-created')
        body = g.support.decode(answer)
        g.need(answer[0] == 200 and isinstance(body, dict)
               and body.get('nextCursor') is None
               and isinstance(body.get('items'), list),
               'guide-details-find-page-invalid')
        return body['items']

    groups = page('/api/local-mcp/v1/find')
    g.need(len(groups) == 1 and groups[0].get('title') == "Anna's Inn"
           and groups[0].get('category') == 'tv'
           and type(groups[0].get('airingCount')) is int
           and groups[0]['airingCount'] == 5,
           'guide-details-group-invalid')
    identifier = groups[0].get('id')
    g.need(isinstance(identifier, str)
           and re.fullmatch('[A-Za-z0-9_-]{1,128}', identifier),
           'guide-details-group-id-invalid')
    airings = page('/api/local-mcp/v1/find/groups/'
                   + urllib.parse.quote(identifier, safe='') + '/airings')
    g.need(len(airings) == 5 and all(isinstance(item, dict) for item in airings),
           'guide-details-airing-count-invalid')
    checks.append('guide-details-metadata-airings-read')

    # Check presence first so the current DTO produces the intended RED label.
    g.need(all(DETAILS <= item.keys() for item in airings),
           'guide-details-missing')
    checks.append('guide-details-fields-present')

    provider = host.rows('SELECT name FROM sources WHERE id=?', (source,))
    g.need(len(provider) == 1, 'guide-details-source-missing')
    ids = set()
    for index, item in enumerate(airings):
        g.need(LEGACY <= item.keys()
               and isinstance(item['id'], str)
               and re.fullmatch('[A-Za-z0-9_-]{1,128}', item['id'])
               and item['title'] == "Anna's Inn"
               and type(item['startUtcMs']) is int
               and item['startUtcMs'] == int(starts[index].timestamp() * 1000)
               and type(item['endUtcMs']) is int
               and item['endUtcMs'] == int((starts[index] + timedelta(minutes=30)).timestamp() * 1000)
               and type(item['episodeIdentityVerified']) is bool
               # Unchanged legacy identity parser: '0.0.' (trailing part) and onscreen
               # numbers are not verified identities; only display fields change here.
               and item['episodeIdentityVerified'] is False
               and type(item['feedCount']) is int and item['feedCount'] == 2
               and item['sourceName'] == provider[0]['name'],
               'guide-details-existing-fields-changed')
        ids.add(item['id'])
        for field in ('subtitle', 'description'):
            g.need(item[field] is None or isinstance(item[field], str),
                   'guide-details-text-type-invalid')
        for field in ('seasonNumber', 'episodeNumber'):
            g.need(item[field] is None or
                   (type(item[field]) is int and item[field] >= 1),
                   'guide-details-number-type-invalid')
        g.need(item['originalAirDate'] is None or
               (isinstance(item['originalAirDate'], str)
                and re.fullmatch(r'\d{4}-\d{2}-\d{2}', item['originalAirDate'])),
               'guide-details-date-type-invalid')
        for field in ('isNew', 'isRepeat'):
            g.need(item[field] is None or type(item[field]) is bool,
                   'guide-details-flag-type-invalid')
    g.need(len(ids) == 5, 'guide-details-airing-ids-not-unique')
    checks.append('guide-details-existing-fields-preserved')

    a, b, c, long_description, multiline_description = airings
    g.need(a['subtitle'] == 'The Pilot'
           and a['description'] == 'Anna returns home.'
           and a['seasonNumber'] == 1 and a['episodeNumber'] == 1
           and a['originalAirDate'] == '2020-10-05'
           and a['isNew'] is True and a['isRepeat'] is None,
           'guide-details-xmltv-ns-invalid')
    checks.append('guide-details-xmltv-ns-and-new')
    g.need(b['subtitle'] == 'Second Chances'
           and b['description'] == 'A case with history.'
           and b['seasonNumber'] == 1 and b['episodeNumber'] == 2
           and b['originalAirDate'] is None
           and b['isNew'] is None and b['isRepeat'] is True,
           'guide-details-onscreen-repeat-invalid')
    checks.append('guide-details-onscreen-and-repeat')
    g.need(all(c[field] is None for field in DETAILS),
           'guide-details-absent-elements-not-null')
    checks.append('guide-details-absent-elements-null')
    g.need(isinstance(long_description['description'], str)
           and long_description['description'] == 'é' * 500
           and len(long_description['description'].encode('utf-16-le')) // 2 <= 500
           and '\n' not in long_description['description'],
           'guide-details-mcp-description-budget-invalid')
    checks.append('guide-details-mcp-description-budget')
    g.need(multiline_description['description'] == 'Line one. Line two.',
           'guide-details-description-whitespace-invalid')
    checks.append('guide-details-description-whitespace')


def main():
    result = {'passed': False, 'case': {}, 'count': 0, 'cleanupVerified': False}
    try:
        g.need(os.name == 'nt', 'windows-real-dpapi-required')
        g.need(Path(sys.executable).resolve() ==
               (g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
               'pinned-project-python-required')
        g.need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (g.core.REPO / sys.argv[1]).resolve()
        g.need(g.core.SCRATCH.is_dir(), 'private-scratch-missing')
        g.need(artifact.is_relative_to(g.core.SCRATCH.resolve()),
               'candidate-not-private-scratch')
        for path in (g.core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            g.need(path.is_file(), 'required-artifact-or-tool-missing')
        case = g.run_case(artifact, 'guide-details', qualify)
        result.update(passed=case['passed'], case=case, count=case['count'],
                      cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
