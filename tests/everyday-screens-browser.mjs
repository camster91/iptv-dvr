import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';
import {createRequire} from 'node:module';

// The built web app with canned answers: what the everyday screens say after an ordinary click.
// PLAYWRIGHT_MODULE=<playwright-core> PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH=<browser> node tests/everyday-screens-browser.mjs [part of a name]
const {chromium} = createRequire(import.meta.url)(process.env.PLAYWRIGHT_MODULE);
const root = path.resolve(import.meta.dirname, '../src/Dvr.Host/wwwroot');
const types = {'.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml'};
const server = http.createServer(async (req, res) => {
  const wanted = path.join(root, new URL(req.url, 'http://x').pathname);
  const file = path.extname(wanted) && wanted.startsWith(root) ? wanted : path.join(root, 'index.html');
  try { const body = await fs.readFile(file); res.writeHead(200, {'content-type': types[path.extname(file)] ?? 'application/octet-stream'}).end(body); }
  catch { res.writeHead(404).end(); }
});
await new Promise(done => server.listen(0, '127.0.0.1', done));
const origin = `http://127.0.0.1:${server.address().port}`;
const browser = await chromium.launch({executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
const hour = 3600000, now = Date.now(), none = {items: [], nextCursor: null};
const base = {
  '/session': {userId: 'aaaaaaaaaaaa4aaa8aaaaaaaaaaaaaaa'}, '/setup': {setupRequired: false}, '/csrf': {csrfToken: 'x'.repeat(40)}, '/jobs': none, '/recordings': none, '/sources': none,
  '/booked': {items: []},
  '/health': {status: 'ready', utcNow: new Date().toISOString(), displayTimezone: 'America/Toronto', activeLocalIngests: 0, externalSessions: 'unknown', issues: [], storagePolicyConfigured: true},
  '/settings': {version: 1, storageRootApproved: true, storagePolicyApproved: true, displayTimezone: 'America/Toronto', plexEnabled: false},
  '/series-watch': none, '/padding/suggestion': {}, '/guide/refresh': {state: 'idle', sourceCount: 0, completedCount: 0}
};
const recording = (id, status, extra = {}) => ({id, job_id: 'j-' + id, title: 'Show ' + id, status, has_media: 0, started_ms: null, finished_ms: null, keep_flag: 0, gap_count: 0,
  coverage_uncertain: 0, deletion_state: 'none', version: 1, ...extra});
let failed = 0;
// answers: canned replies by "GET /path"; a function gets the request body.
async function check(name, url, answers, run) {
  if (process.argv[2] && !name.includes(process.argv[2])) return;
  const calls = [], context = await browser.newContext({viewport: {width: 1280, height: 900}, timezoneId: 'America/Toronto', locale: 'en-CA', serviceWorkers: 'block'});
  const page = await context.newPage(); page.setDefaultTimeout(5000);
  try {
    await context.route('**/api/v1/**', route => {
      const request = route.request(), at = new URL(request.url()).pathname.slice(7), key = request.method() + ' ' + at;
      calls.push(key);
      const answer = answers[key] ?? (request.method() === 'GET' ? base[at] : undefined);
      const body = typeof answer === 'function' ? answer(request.postDataJSON()) : answer;
      return route.fulfill({status: body === undefined ? 404 : typeof body.status === 'number' ? body.status : 200, contentType: 'application/json', body: JSON.stringify(body ?? {code: 'not-in-this-test'})});
    });

    await page.goto(origin + url);
    await run(page, calls);
    console.log('PASS ' + name);
  } catch (error) { failed++; console.error('FAIL ' + name + '\n  ' + String(error.message).slice(0, 300), '\n  calls: ' + [...new Set(calls)].join(', '), '\n  page: ' + (await page.locator('body').innerText()).slice(0, 400)); }
  finally { await context.close(); }
}

await check('a recording that only missed its start is not a feed problem', '/recordings', {
  'GET /recordings': {items: [
    recording('late', 'partial', {has_media: 1, coverage_uncertain: 1, started_ms: now - hour, reason: 'adjacent-recording-segment-playback'}),
    recording('gaps', 'partial', {has_media: 1, coverage_uncertain: 1, gap_count: 2, started_ms: now - hour})], nextCursor: null}
}, async page => {
  await page.locator('#library-late').getByText('Incomplete recording', {exact: true}).waitFor();
  await page.locator('#library-gaps').getByText('Signal was interrupted', {exact: true}).waitFor();
});

{
  let booked = true;
  await check('cancelling says so and updates the outlook', '/upcoming', {
    'GET /jobs': () => ({items: booked ? [{id: 'j1', title: 'Harbour Lights', state: 'scheduled', start_ms: now + hour, end_ms: now + 2 * hour, version: 1}] : [], nextCursor: null}),
    'GET /schedule/outlook': () => ({clashes: [], notBooked: [], streamLimit: 1, disk: {usedBytes: 0, freeBytes: 1e12, upcomingHours: booked ? 1 : 0, neededBytes: 3e9, enough: true, hoursOfRoom: 5}}),
    'POST /jobs/j1/cancel': () => { booked = false; return {state: 'cancelled'}; }
  }, async page => {
    await page.getByText(/next 7 days need about/).waitFor();
    await page.getByRole('button', {name: 'Cancel recording', exact: true}).click();
    await page.getByText('No upcoming recordings.', {exact: true}).waitFor();
    await page.getByText('Harbour Lights won’t be recorded.', {exact: true}).waitFor();
    await page.getByText(/next 7 days need about/).waitFor({state: 'detached'});
  });
}

const show = (id, title, start, minutes, extra = {}) => ({id, title, startUtcMs: start, endUtcMs: start + minutes * 60000, feedCount: 1, sourceName: 'Fixture', ...extra});
const page = items => ({items, nextCursor: null, catalogueVersion: 'c'.repeat(64)});
const half = Math.floor(now / 1800000) * 1800000;
const court = {id: 'g1', name: 'Court TV HD', isFavorite: false, favoriteVersion: 0, programmes: [show('a1', 'Judge Harbour', half, 60), show('a2', 'Trial Room', half + hour, 60)]};

{
  let rule = {id: 'r1', title: 'Harbour Lights', feedId: 'f1', feedName: 'One', mode: 'auto', version: 1, prePaddingSeconds: 60, postPaddingSeconds: 180, keepLast: 0, newOnly: false, booked: 3}, sent;
  await check('a series is changed and removed from its own card', '/upcoming?series=1', {
    'GET /series-watch': () => ({items: rule ? [rule] : []}),
    'PUT /series-watch/r1': body => { sent = body; return rule = {...rule, ...body, version: 2}; },
    'POST /series-watch/r1/check': () => rule,
    'DELETE /series-watch/r1': () => { rule = null; return {cancelled: 3}; }
  }, async (page, calls) => {
    await page.getByText('Options', {exact: true}).click();
    await page.getByLabel('Keep').selectOption('5');
    await page.getByLabel('Minutes after').fill('10');
    await page.getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText(/Saved/).waitFor();
    assert.deepEqual([sent.mode, sent.keepLast, sent.prePaddingSeconds, sent.postPaddingSeconds], ['auto', 5, 60, 600]);
    await page.getByRole('button', {name: 'Remove', exact: true}).click();
    await page.getByRole('button', {name: /cancel/i}).last().click();
    await page.getByText(/No series yet/).waitFor();
    assert.ok(calls.includes('DELETE /series-watch/r1'));
  });
}

for (const refused of [false, true]) {
  let booked = false, sent;
  await check(refused ? 'a show that can’t be recorded says why and offers another time' : 'one click records a show, a second one undoes it', '/find?group=a1&airing=a1', {
    'GET /find/groups/a1/airings/a1': page([show('a1', 'Judge Harbour', now + hour, 60, {subtitle: 'The Fence'})]),
    'GET /find/airings/a1/feeds': page([{id: 'f1', name: 'Court TV HD', enabled: true, isRecommended: true}]),
    'GET /find/airings/a1/other-showings': {items: [{airingId: 'a9', startUtcMs: now + 9 * hour, endUtcMs: now + 10 * hour, channel: 'Court TV HD'}]},
    'GET /booked': () => ({items: booked ? [{id: 'j1', airingId: 'a1', state: 'scheduled'}] : []}),
    'POST /record': body => { sent = body; if (refused) return {status: 409, code: 'one-ingest-conflict'}; booked = true; return {jobId: 'j1', state: 'scheduled', startMs: now + hour, endMs: now + 2 * hour, channel: 'Court TV HD'}; },
    'POST /jobs/j1/cancel': () => { booked = false; return {state: 'cancelled'}; }
  }, async page => {
    await page.getByRole('button', {name: 'Record', exact: true}).click();
    if (refused) {
      await page.getByRole('alert').waitFor();
      await page.getByRole('group', {name: 'Other showings of this episode'}).getByRole('button').waitFor();
      return;
    }
    await page.getByText(/Booked/).first().waitFor();
    assert.deepEqual([sent.airingId, sent.feedId], ['a1', 'f1']);
    await page.getByRole('button', {name: 'Don’t record', exact: true}).click();
    await page.getByRole('button', {name: 'Record', exact: true}).waitFor();
  });
}

{
  let booked = false; const sent = [];
  await check('the owner chooses which show goes when too much is on', '/find?group=a1&airing=a1', {
    'GET /find/groups/a1/airings/a1': page([show('a1', 'Judge Harbour', now + hour, 60)]),
    'GET /find/airings/a1/feeds': page([{id: 'f1', name: 'Court TV HD', enabled: true, isRecommended: true}]),
    'GET /find/airings/a1/other-showings': {items: []},
    'GET /find/airings/a1/in-the-way': {items: [{id: 'j7', title: 'Trial Room', startMs: now + hour, endMs: now + 2 * hour}]},
    'GET /booked': () => ({items: booked ? [{id: 'j1', airingId: 'a1', state: 'scheduled'}] : []}),
    'POST /record': body => { sent.push(body.insteadOf); if (!body.insteadOf) return {status: 409, code: 'one-ingest-conflict'}; booked = true; return {jobId: 'j1', state: 'scheduled', startMs: now + hour, endMs: now + 2 * hour, channel: 'Court TV HD'}; }
  }, async page => {
    await page.getByRole('button', {name: 'Record', exact: true}).click();
    await page.getByRole('button', {name: /^Record this instead of Trial Room/}).click();
    await page.getByText(/Booked/).first().waitFor();
    assert.deepEqual(sent, [undefined, 'j7']);
    assert.equal(await page.getByRole('button', {name: /instead of/}).count(), 0);
  });
}

await check('the grid marks booked shows and opens the one that is clicked', '/guide', {
  'GET /guide/channels': page([court]), 'GET /booked': {items: [{id: 'j1', airingId: 'a2', state: 'scheduled'}]}
}, async page => {
  await page.locator('#guide-airing-a2').getByText('● Booked').waitFor();
  await page.getByRole('button', {name: /^Judge Harbour,.*on now$/}).click();
  await page.waitForURL(url => url.pathname === '/find' && url.searchParams.get('airing') === 'a1');
});

{
  let star = {guideId: 'g1', isFavorite: false, version: 4, available: true};
  await check('a favourite that was not saved is shown as it really is', '/guide', {
    'GET /guide/channels': page([court]), 'PUT /guide/channels/g1/favorite': {status: 409, code: 'favorite-version-conflict'}, 'GET /guide/channels/g1/favorite': () => star
  }, async page => {
    await page.getByRole('button', {name: 'List', exact: true}).click();
    await page.getByRole('button', {name: 'Add Court TV HD to favourites'}).click();
    await page.getByText('The favourite wasn’t saved. Try again.').waitFor();
    star = {...star, isFavorite: true, version: 5};
    await page.getByRole('button', {name: 'Add Court TV HD to favourites'}).click();
    await page.getByRole('button', {name: 'Remove Court TV HD from favourites'}).waitFor();
  });
}

{
  let asked;
  await check('a channel without listings can still be recorded for a while', '/guide', {
    'GET /guide/channels': page([{...court, standalone: true, directFeedId: 'f7', programmes: [show('block:f7:1', 'Court TV', half, 120, {timeBlock: true})]}]),
    'POST /channels/f7/time-blocks': body => { asked = body; return {airingId: 'made1'}; }
  }, async page => {
    await page.getByRole('button', {name: /^No listings/}).click();
    await page.waitForURL(url => url.searchParams.get('airing') === 'made1');
    assert.equal(asked.startUtcMs, half);
  });
}

await check('finding a channel, another day and a channel’s own list', '/guide', {
  'GET /guide/channels': page([court]), 'GET /guide/channels/g1/programmes': page([show('a1', 'Judge Harbour', half, 60)])
}, async page => {
  const next = part => page.waitForRequest(request => decodeURIComponent(request.url()).includes(part));
  let asked = next('search=court'); await page.getByLabel('Find a channel').fill('court'); await asked;
  asked = next('listings=all'); await page.getByLabel('Channels to show').selectOption('all'); await asked;
  const tomorrow = new Date(); tomorrow.setDate(tomorrow.getDate() + 1);
  await page.getByLabel('Day', {exact: true}).selectOption({label: 'Tomorrow'});
  await page.locator('.guide-hours').getByText(new RegExp(String(tomorrow.getDate()))).waitFor();
  await page.getByRole('button', {name: 'Court TV HD', exact: true}).click();
  await page.getByRole('button', {name: 'Record the rest', exact: true}).waitFor();
  await page.getByRole('button', {name: 'Back to guide'}).click();
  await page.getByRole('heading', {name: 'TV guide'}).waitFor();
});

await check('the guide update line says when, in one sentence', '/guide', {
  'GET /guide/refresh': {state: 'complete', finishedMs: now, lastImportMs: now, sourceCount: 1, completedCount: 1, activeChannels: 22, previousChannels: 20, addedChannels: 2, removedChannels: 0}
}, async page => {
  const line = page.locator('.guide-update p').filter({hasText: 'Guide updated'});
  await line.waitFor();
  assert.match(await line.textContent(), /[^.]\. 2 channels added\.$/);
});

await check('home shows what records now, what comes next and what is new', '/home', {
  'GET /sources': {items: [{id: 's1', playlistConfigured: true, epgConfigured: true}]}, 'GET /find': {items: [{id: 'a1'}]},
  'GET /recordings': {items: [...Array(8).keys()].map(i => recording('short' + i, 'complete', {has_media: 1, started_ms: new Date(2026, 0, 5, 20, 30).getTime()})), nextCursor: 'more'},
  'GET /jobs': {items: [{id: 'j1', title: 'Long Game', state: 'recording', start_ms: now - 2 * hour, end_ms: now + hour, version: 1},
    {id: 'j2', title: 'Tomorrow Show', state: 'scheduled', start_ms: now + 24 * hour, end_ms: now + 25 * hour, version: 1}], nextCursor: null}
}, async page => {
  const part = name => page.locator('section').filter({has: page.getByRole('heading', {name, exact: true})}).last();
  await part('Recording now').getByText('Long Game', {exact: true}).waitFor();
  assert.equal(await part('Recording now').getByText('Tomorrow Show').count(), 0);
  await part('Up next').getByText('Tomorrow Show', {exact: true}).waitFor();
  await page.getByText(/Jan.* 5/).first().waitFor();
  assert.equal(await page.getByText('Finish setting up').count(), 0);
});

{
  let source = null, links;
  await check('a new owner is led from home to a provider login and a suggested recording space', '/home', {
    'GET /find': none, 'GET /sources': () => ({items: source ? [source] : []}),
    'GET /settings': {version: 1, storageRoot: 'D:\\TV', storageRootApproved: false, storagePolicyApproved: false, freeSpaceReserveBytes: null, quotaBytes: null, availableFreeBytes: 500 * 1024 ** 3},
    'POST /sources': body => { links = body; return source = {id: 's1', name: body.name, enabled: true, playlistConfigured: true, epgConfigured: true}; },
    'POST /sources/s1/imports': {candidateChannels: 1200, parsedProgrammes: 5000}
  }, async page => {
    await page.getByRole('button', {name: 'Continue in Settings'}).click();
    assert.equal(await page.getByLabel('Recordings may use up to (GB)').inputValue(), '360');
    assert.equal(await page.getByLabel('Always keep this much free on the drive (GB)').inputValue(), '50');
    await page.getByRole('button', {name: 'Username and password'}).click();
    await page.getByLabel('Server address').fill('https://tv.example.test:8080');
    await page.getByLabel('Provider username').fill('me&you');
    await page.getByLabel('Provider password').fill('pass word');
    await page.getByRole('button', {name: 'Save and load channels'}).click();
    await page.getByText('Done: 1,200 channels and 5,000 shows loaded.').waitFor();
    assert.equal(links.playlistUrl, 'https://tv.example.test:8080/get.php?username=me%26you&password=pass+word&type=m3u_plus&output=ts');
    assert.equal(links.epgUrl, 'https://tv.example.test:8080/xmltv.php?username=me%26you&password=pass+word');
    assert.ok(!(await page.locator('body').innerText()).includes('pass word') && (await page.locator('input').evaluateAll(all => all.every(input => !input.value.includes('pass word')))));
  });
}

{
  let links, saves = 0, imports = 0;
  await check('provider links: both are needed, a failed load is tried again, an unsure save is not sent twice', '/settings', {
    'GET /find': none, 'POST /sources': body => { saves++; links = body; return saves === 1 ? {id: 's1', name: body.name, enabled: true, playlistConfigured: true, epgConfigured: true} : {what: 'unreadable'}; },
    'POST /sources/s1/imports': () => ++imports === 1 ? {status: 422, code: 'source-auth-rejected'} : {candidateChannels: 3, parsedProgrammes: 9}
  }, async page => {
    const send = page.getByRole('button', {name: 'Save and load channels'});
    await page.getByLabel('Playlist link', {exact: true}).fill('https://tv.example.test/list.m3u');
    await send.click();
    await page.getByText('The DVR needs both links. Paste the missing one.').waitFor(); assert.equal(saves, 0);
    await page.getByLabel('Playlist link', {exact: true}).fill('https://tv.example.test/get.php?username=u&password=p&type=m3u_plus');
    await send.click();
    await page.getByText(/refused access/).waitFor();
    assert.equal(links.epgUrl, 'https://tv.example.test/xmltv.php?username=u&password=p');
    await page.getByRole('button', {name: 'Try again', exact: true}).click();
    await page.getByText('Done: 3 channels and 9 shows loaded.').waitFor(); assert.deepEqual([saves, imports], [1, 2]);
    await page.getByRole('button', {name: 'Change the links or login'}).click();
    await page.getByLabel('Playlist link', {exact: true}).fill('https://tv.example.test/other.m3u');
    await send.click();
    await page.getByText(/may or may not be saved/).waitFor();
    assert.ok(await page.locator('.provider-setup button[type=submit]').isDisabled()); assert.equal(saves, 2);
  });
}

{
  let stored = {version: 1, storageRoot: 'D:\\TV', storageRootApproved: true, storagePolicyApproved: true, freeSpaceReserveBytes: 10 * 1024 ** 3, quotaBytes: 100 * 1024 ** 3, availableFreeBytes: 500 * 1024 ** 3, usedBytes: 7 * 1024 ** 3}, sent;
  await check('the recording space is changed and read back', '/settings?section=storage', {
    'GET /settings': () => stored, 'PATCH /settings': body => { sent = body; stored = {...stored, quotaBytes: body.quotaBytes}; return {}; }
  }, async page => {
    const most = page.getByLabel('Recordings may use up to (GB)'), save = page.getByRole('button', {name: 'Save recording space'});
    await most.waitFor(); assert.ok(await save.isDisabled());
    await most.fill('5'); assert.ok(await save.isDisabled());
    await most.fill('200'); await save.click();
    await page.getByText('Recording space saved.').waitFor();
    assert.deepEqual([sent.quotaBytes, sent.expectedStorageRoot, sent.approveStorageRoot], [200 * 1024 ** 3, 'D:\\TV', true]);
  });
}

await check('the last check on the OK page ends in one full stop', '/health', {
  'GET /health/everything': {state: 'ok', checkedMs: now, lines: []}, 'GET /health/care': {lastOkMs: now, restarts: 0}
}, async page => assert.doesNotMatch(await page.getByText(/last checked and copied/).textContent(), /\.\./));

await check('small files are not 0.0 GB', '/upcoming', {
  'GET /schedule/outlook': {clashes: [], notBooked: [], streamLimit: 1, disk: {usedBytes: 40 * 1024 ** 2, freeBytes: 0, upcomingHours: 0}}
}, async page => { await page.getByText(/Recordings use 40 MB, 0 MB free/).waitFor(); });

await check('the history page tells trouble from what fixed itself', '/history', {
  'GET /history': {days: 30, items: [{id: 'r1', kind: 'problem', atMs: now - hour, title: 'Judge Harbour', text: 'Nothing was recorded.', recordingId: 'r1'},
    {id: 'r2', kind: 'fixed', atMs: now - 48 * hour, title: 'Trial Room', text: 'It was recorded again.', recordingId: 'r2'}]}
}, async page => {
  await page.getByText('Judge Harbour', {exact: true}).waitFor();
  await page.getByRole('combobox').selectOption('fixed');
  await page.getByText('Trial Room', {exact: true}).waitFor();
  assert.equal(await page.getByText('Judge Harbour', {exact: true}).count(), 0);
});

{
  let set = false;
  const report = () => ({items: {AlertWebhook: {value: null, set, locked: false}}, found: {ffmpeg: true, ffprobe: true, comskip: true}, timeZone: 'America/Toronto', dataFolder: 'x', restartNeeded: false});
  await check('alerts are set up and tried on the settings page', '/settings', {
    'GET /app-settings': report, 'PUT /app-settings': body => { set = body.AlertWebhook === 'https://chat.example.test/x'; return report(); }, 'POST /alerts/test': {problem: null}
  }, async page => {
    await page.getByText('Alerts', {exact: true}).click();
    const test = page.getByRole('button', {name: 'Send a test'});
    assert.ok(await test.isDisabled());
    await page.getByLabel('Discord or other web address').fill('https://chat.example.test/x');
    await page.getByRole('button', {name: 'Save settings'}).click();
    await page.getByText('Saved.', {exact: true}).waitFor();
    await test.click();
    await page.getByText('Sent. Check your phone or chat.').waitFor();
  });
}

{
  const found = {version: '1.0.0', system: 'win-x64', oneClick: true, checks: true, checkedMs: now, latest: {version: '1.1.0', page: 'https://github.com/someone/iptv-dvr/releases/tag/v1.1.0', ready: true}, step: null, percent: 0, problem: null, result: null};
  let report = found, polls = 0;
  await check('a new version is installed with one click', '/health', {
    'GET /app-update': () => { if (report.step && ++polls > 1) report = {...found, version: '1.1.0', latest: null, result: {state: 'updated', from: '1.0.0', to: '1.1.0', atMs: Date.now()}}; return report; },
    'POST /app-update/install': body => { assert.deepEqual(body, {version: '1.1.0'}); return report = {...found, step: 'download', percent: 40}; }
  }, async page => {
    await page.getByText('Version 1.1.0 is ready.').waitFor();
    await page.getByRole('button', {name: 'See the update'}).click();
    await page.getByRole('button', {name: 'Update to version 1.1.0'}).click();
    await page.getByText('Downloading… 40%').waitFor();
    await page.getByText('The DVR now runs version 1.1.0.').waitFor({timeout: 15000});
    assert.equal(await page.getByRole('button', {name: /Update to/}).count(), 0);
  });
  await check('an update that did not work says what happened', '/settings', {
    'GET /app-update': {...found, result: {state: 'rolled-back', from: '1.0.0', to: '1.1.0', atMs: now}}, 'POST /app-update/install': {status: 409, code: 'update-recording-now'}
  }, async page => {
    await page.getByText(/Version 1\.1\.0 didn’t work on this computer, so the DVR went back to version 1\.0\.0/).waitFor();
    await page.getByRole('button', {name: 'Update to version 1.1.0'}).click();
    await page.getByText('Something is recording or playing. Update when it has finished.').waitFor();
  });
  await check('a DVR in Docker says how to update it', '/settings', {'GET /app-update': {...found, system: 'docker', oneClick: false}}, async page => {
    await page.getByText('docker compose pull').waitFor();
    assert.equal(await page.getByRole('button', {name: /Update to/}).count(), 0);
  });
}

await browser.close(); server.close();
process.exit(failed ? 1 : 0);
