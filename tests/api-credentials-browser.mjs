import assert from 'node:assert/strict';
import path from 'node:path';
import fs from 'node:fs/promises';
import { randomBytes } from 'node:crypto';
import { createRequire } from 'node:module';

// Actual built UI; every HTTPS request is fulfilled from disk or mocked.
// No production network, backend persistence or trusted-proxy certification.
// PLAYWRIGHT_MODULE=<installed module> node tests/api-credentials-browser.mjs <absolute artifact>
// No screenshots, tracing, HAR, video, response dumps or secret-bearing errors.
const require = createRequire(import.meta.url);
const origin = 'https://dvr.fixture.test';
const actor = 'aaaaaaaaaaaa4aaa8aaaaaaaaaaaaaaa';
const csrf = 'mock-csrf-token-000000000000000000000000';
const existingId = '11111111111141118111111111111111';
const issuedId = '22222222222242228222222222222222';
const checks = [];
let browser, root;
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
const button = (p, name) => p.getByRole('button', { name, exact: true });
const control = (p, name) => button(p, name).or(p.getByRole('link', { name, exact: true }));
const section = p => p.locator('section').filter({ has: p.getByRole('heading', { name: 'Access keys', exact: true }) });
const nameField = p => section(p).getByRole('textbox', { name: 'Name', exact: true });
const create = p => button(section(p), 'Create access key');
const tokenField = p => p.getByRole('textbox', { name: 'Access key', exact: true });
const credentialRow = (p, name) => section(p).getByRole('article').or(section(p).getByRole('row')).or(section(p).getByRole('listitem')).filter({ hasText: name });
const alerts = async p => (await section(p).getByRole('alert').allTextContents()).join(' ');
const writes = s => s.calls.filter(c => c.method !== 'GET');
const lists = s => s.calls.filter(c => c.method === 'GET' && c.endpoint === '/api-credentials');
async function eventually(check, label = 'Condition did not settle') {
  const end = Date.now() + 6000;
  do { if (await check()) return; await pause(25); } while (Date.now() < end);
  assert.fail(label);
}
async function bounded(promise) {
  let timer;
  try {
    return await Promise.race([promise, new Promise((_, reject) => { timer = setTimeout(() => reject(Error('Operation timed out')), 8000); })]);
  } finally { clearTimeout(timer); }
}
function metadata(id, name) {
  return { id, name, actorUserId: actor, actorAuthVersion: 1, scope: 'read', createdMs: Date.UTC(2030, 0, 15), revokedMs: null };
}
const inside = file => {
  const relative = path.relative(root, file);
  return !path.isAbsolute(relative) && relative !== '..' && !relative.startsWith('..' + path.sep);
};
async function staticResponse(route, url) {
  const pathname = decodeURIComponent(url.pathname);
  let file = path.resolve(root, '.' + pathname);
  if (!inside(file)) return route.fulfill({ status: 403 });
  const stat = await fs.stat(file).catch(error => {
    if (['ENOENT', 'ENOTDIR'].includes(error.code)) return null;
    throw error;
  });
  if (!stat?.isFile()) {
    if (path.extname(pathname)) return route.fulfill({ status: 404 });
    file = path.join(root, 'index.html');
  }
  file = await fs.realpath(file);
  if (!inside(file)) return route.fulfill({ status: 403 });
  const mime = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.png': 'image/png', '.ico': 'image/x-icon', '.woff2': 'font/woff2' };
  return route.fulfill({ status: 200, contentType: mime[path.extname(file)] ?? 'application/octet-stream', headers: { 'Cache-Control': 'no-store' }, body: await fs.readFile(file) });
}
async function noSecret(p, s, allowField = false) {
  // Return booleans only: assertions must never format the synthetic token.
  const clean = await p.evaluate(({ token, allowField }) => {
    const fields = [...document.querySelectorAll('input, textarea')];
    const tokenFields = fields.filter(field => field.value.includes(token));
    const permitted = allowField && tokenFields.length === 1 && tokenFields[0].readOnly && tokenFields[0].value === token;
    return !document.documentElement.outerHTML.includes(token) &&
      !document.body.textContent.includes(token) &&
      (tokenFields.length === 0 || permitted) &&
      [...fields].every(field => !field.defaultValue.includes(token)) &&
      [localStorage, sessionStorage].every(storage => Object.keys(storage).every(key => !key.includes(token) && !String(storage.getItem(key)).includes(token))) &&
      !window.__credentialStorageLeak;
  }, { token: s.token, allowField });
  assert.ok(clean, 'Credential secret escaped its temporary read-only field');
}
async function mock(context, s) {
  await context.addCookies([
    { name: 'dvr_session', value: 'synthetic-browser-session', url: origin, secure: true, httpOnly: true, sameSite: 'Strict' },
    { name: 'dvr_csrf', value: csrf, url: origin, secure: true, sameSite: 'Strict' }
  ]);
  await context.addInitScript(() => {
    window.__credentialStorageLeak = false;
    const original = Storage.prototype.setItem;
    Storage.prototype.setItem = function(key, value) {
      if (/[0-9a-f]{32}\.[0-9a-f]{64}/i.test(String(key) + String(value))) window.__credentialStorageLeak = true;
      return original.call(this, key, value);
    };
  });
  await context.route('**/*', async route => {
    try {
      const req = route.request(), url = new URL(req.url()), method = req.method();
      const headers = await req.allHeaders();
      // Check before retaining request metadata. Never retain headers or raw bodies.
      assert.ok(![req.url(), req.postData() ?? '', ...Object.values(headers)].some(value => value.includes(s.token)), 'Issued token was sent in a later request');
      if (url.origin !== origin) { s.faults++; return route.abort(); }
      if (!url.pathname.startsWith('/api/')) {
        if (!['GET', 'HEAD'].includes(method)) { s.faults++; return route.abort(); }
        return await staticResponse(route, url);
      }
      assert.ok(url.pathname.startsWith('/api/v1/'), 'Unexpected API prefix');
      const endpoint = url.pathname.slice('/api/v1'.length);
      const call = { method, endpoint, query: Object.fromEntries(url.searchParams) };
      s.calls.push(call);
      const json = (value, status = 200) => route.fulfill({ status, contentType: 'application/json', headers: { 'Cache-Control': 'no-store' }, body: JSON.stringify(value) });
      if (endpoint === '/api-credentials' || endpoint.startsWith('/api-credentials/')) {
        assert.deepEqual(call.query, {});
        assert.ok(!Object.keys(headers).some(key => key === 'authorization' || /^x-dvr-(api|mcp)-/i.test(key)), 'Browser credential management used machine authentication');
        assert.ok(headers.cookie?.includes('dvr_session=synthetic-browser-session'));
        assert.ok(headers.cookie?.includes('dvr_csrf=' + csrf));
        if (method !== 'GET') assert.ok(headers['x-dvr-csrf'] === csrf, 'Mutation omitted browser CSRF challenge');
        if (method === 'GET' && endpoint === '/api-credentials') {
          if (s.listFails) return json({ code: 'api-credential-operation-unavailable' }, 503);
          return json({ items: s.items.map(item => ({ ...item })) });
        }
        if (method === 'POST' && endpoint === '/api-credentials') {
          assert.match(headers['content-type'] ?? '', /^application\/json(?:;|$)/i);
          const body = req.postDataJSON();
          assert.ok(body && Object.keys(body).length === 1 && body.name === s.createName, 'Create must send only the explicit credential name');
          call.body = { name: body.name };
          const item = metadata(issuedId, body.name);
          s.items.push(item); // Model acceptance before a lost response as well.
          if (s.lostCreate) return route.abort('failed');
          return json({ id: item.id, name: item.name, token: s.token, actorUserId: actor, actorAuthVersion: 1, scope: 'read' }, 201);
        }
        if (method === 'POST' && endpoint === `/api-credentials/${issuedId}/revoke`) {
          assert.ok(!req.postData() || req.postData() === '{}', 'Revoke must not send a token or credential grant');
          s.items.find(item => item.id === issuedId).revokedMs = Date.UTC(2030, 0, 16);
          s.revokeAt = s.calls.length;
          return route.fulfill({ status: 204 });
        }
        s.faults++; return json({ code: 'unexpected-mocked-request' }, 500);
      }
      const data = {
        '/csrf': { csrfToken: csrf }, '/setup': { setupRequired: false }, '/session': { userId: actor },
        '/settings': { version: 8, storageRoot: 'D:\\Synthetic-recordings', storageRootApproved: true, storagePolicyApproved: true, displayTimezone: 'America/Toronto', plexEnabled: false },
        '/health': { status: 'ready', utcNow: '2030-01-15T00:00:00Z', displayTimezone: 'America/Toronto', activeLocalIngests: 0, externalSessions: 'unknown', issues: [], storagePolicyConfigured: true },
        '/sources': { items: [], nextCursor: null }, '/channels/page': { items: [], nextCursor: null },
        '/guide/refresh': {state:'idle',sourceCount:0,completedCount:0},
        '/guide/channels': { items: [], nextCursor: null, catalogueVersion: 'a'.repeat(64) },
        '/find': { items: [], nextCursor: null, catalogueVersion: 'a'.repeat(64) },
        '/jobs': { items: [], nextCursor: null }, '/recordings': { items: [], nextCursor: null }
      };
      if (method === 'GET' && Object.hasOwn(data, endpoint)) return json(data[endpoint]);
      // Other panels on the page show for themselves what they could not load.
      if (method === 'GET') return json({ code: 'not-in-this-test' }, 404);
      s.faults++; return json({ code: 'unexpected-mocked-request' }, 500);
    } catch {
      s.faults++; // Never print a request, assertion value or token-bearing exception.
      await route.abort().catch(() => {});
    }
  });
}
async function openSettings(p, s) {
  await p.goto(origin + '/settings');
  await p.getByText('Access for other programs',{exact:true}).click();
  // Expected first RED against the supplied production UI: section is absent.
  await p.getByRole('heading', { name: 'Access keys', exact: true }).waitFor();
  assert.equal(await section(p).count(), 1);
  assert.ok(await p.evaluate(() => location.protocol === 'https:' && isSecureContext));
  assert.ok(s.calls.some(call => call.method === 'GET' && call.endpoint === '/session'));
  assert.equal(writes(s).length, 0, 'Opening Settings must not write');
}
async function backToSettings(p) {
  await p.getByText('More', { exact: true }).click();
  await control(p, 'Settings').click();
  await p.getByText('Access for other programs', { exact: true }).click();
}
async function fixedReadScope(p) {
  assert.match(await section(p).innerText(), /read[ -]only/i);
  for (const role of ['combobox', 'radio', 'checkbox', 'spinbutton']) {
    for (const input of await section(p).getByRole(role).all()) {
      assert.ok(await input.isDisabled(), 'Credential scope must not be editable');
    }
  }
  assert.equal(await section(p).getByRole('textbox').count(), 1, 'Only the credential name is editable before creation');
}
async function scenario(name, options, run) {
  const s = { calls: [], faults: 0, pageErrors: 0, items: [metadata(existingId, 'Existing reader')], createName: 'Living room reader', token: issuedId + '.' + randomBytes(32).toString('hex'), ...options };
  let context;
  try {
    context = await browser.newContext({ viewport: { width: 390, height: 844 }, timezoneId: 'America/Toronto', serviceWorkers: 'block', acceptDownloads: false });
    await mock(context, s);
    const p = await context.newPage(); p.setDefaultTimeout(6000);
    p.on('pageerror', () => { s.pageErrors++; });
    await openSettings(p, s);
    await run(p, s);
    await noSecret(p, s);
    assert.equal(s.faults, 0, 'Unexpected request or fixture contract violation');
    assert.equal(s.pageErrors, 0, 'Production page error');
    checks.push({ name, pass: true }); console.log('PASS mocked API credentials: ' + name);
  } catch {
    checks.push({ name, pass: false }); console.error('FAIL mocked API credentials: ' + name);
  } finally {
    s.token = '';
    if (context) await bounded(context.close());
  }
}
async function main() {
  assert.ok(process.argv.length === 3 && path.isAbsolute(process.argv[2]) && process.env.PLAYWRIGHT_MODULE, 'Usage: PLAYWRIGHT_MODULE=<installed module> node tests/api-credentials-browser.mjs <absolute artifact>');
  for (const candidate of [path.join(process.argv[2], 'wwwroot'), process.argv[2]]) {
    const stat = await fs.stat(path.join(candidate, 'index.html')).catch(error => { if (error.code === 'ENOENT') return null; throw error; });
    if (stat?.isFile()) { root = await fs.realpath(candidate); break; }
  }
  assert.ok(root, 'Built production artifact index.html missing');
  const { chromium } = require(process.env.PLAYWRIGHT_MODULE);
  browser = await chromium.launch({ headless: true, ...(process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH ? { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH } : {}) });
  await scenario('metadata, explicit read-only creation, one-time disclosure and confirmed revocation', {}, async (p, s) => {
    await credentialRow(p, 'Existing reader').waitFor();
    await eventually(() => lists(s).length > 0);
    assert.equal(await tokenField(p).count(), 0);
    assert.doesNotMatch(await section(p).innerText(), /[0-9a-f]{32}\.[0-9a-f]{64}|protected_key|ciphertext/i);
    await fixedReadScope(p); await noSecret(p, s);
    await nameField(p).fill(s.createName);
    await pause(150); assert.equal(writes(s).length, 0, 'Typing must not create a credential');
    await create(p).click();
    await tokenField(p).waitFor();
    assert.equal(writes(s).length, 1);
    assert.deepEqual(writes(s)[0], { method: 'POST', endpoint: '/api-credentials', query: {}, body: { name: s.createName } });
    assert.ok(await tokenField(p).evaluate(field => field.readOnly), 'One-time token must be a labelled read-only field');
    assert.ok(await tokenField(p).inputValue() === s.token, 'One-time field must show the issued token');
    assert.match(await p.locator('main').innerText(), /(?:only once|one[ -]time|shown once|will not be shown again)/i);
    await noSecret(p, s, true);
    await button(p, 'Done').click();
    await tokenField(p).waitFor({ state: 'detached' });
    await noSecret(p, s);
    await control(p, 'Search').click(); await backToSettings(p);
    const row = credentialRow(p, s.createName);
    await row.waitFor();
    assert.equal(await tokenField(p).count(), 0, 'Reopening Settings must not redisclose the token');
    assert.match(await row.innerText(), /read/i);
    assert.equal(writes(s).length, 1);
    let nativeConfirmation = false;
    p.once('dialog', async dialog => {
      nativeConfirmation = true;
      assert.equal(dialog.type(), 'confirm');
      assert.equal(writes(s).length, 1, 'Revoke wrote before confirmation');
      await dialog.accept();
    });
    await row.getByRole('button', { name: 'Cancel key' }).click();
    const dialog = p.getByRole('dialog');
    await eventually(async () => writes(s).length === 2 || await dialog.isVisible());
    if (await dialog.isVisible()) {
      assert.equal(writes(s).length, 1, 'Revoke wrote before confirmation');
      await dialog.getByRole('button', { name: /^(Confirm revocation|Revoke credential|Revoke)$/i }).click();
    } else assert.ok(nativeConfirmation, 'Revocation requires an explicit confirmation');
    await eventually(() => writes(s).length === 2 && s.calls.slice(s.revokeAt).some(call => call.method === 'GET' && call.endpoint === '/api-credentials'));
    await eventually(async () => /cancelled/i.test(await credentialRow(p, s.createName).innerText()));
    assert.deepEqual(writes(s)[1], { method: 'POST', endpoint: `/api-credentials/${issuedId}/revoke`, query: {} });
    await pause(150); assert.equal(writes(s).length, 2);
    await noSecret(p, s);
    await p.reload(); await p.getByText('Access for other programs',{exact:true}).click(); await credentialRow(p, s.createName).waitFor();
    assert.match(await credentialRow(p, s.createName).innerText(), /cancelled/i);
    assert.equal(await tokenField(p).count(), 0);
    assert.equal(writes(s).length, 2);
  });
  await scenario('lost creation response is uncertain and never automatically retried', { lostCreate: true }, async (p, s) => {
    await credentialRow(p, 'Existing reader').waitFor();
    await nameField(p).fill(s.createName);
    assert.equal(writes(s).length, 0);
    await create(p).click();
    await eventually(async () => /may or may not have been created|may have (?:succeeded|been created)|could not (?:verify|confirm)/i.test(await alerts(p)));
    assert.equal(await tokenField(p).count(), 0);
    assert.equal(writes(s).length, 1);
    await pause(3500);
    await control(p, 'Search').click(); await backToSettings(p);
    await section(p).waitFor(); await pause(150);
    assert.equal(writes(s).length, 1, 'An uncertain creation must not automatically resubmit');
    assert.equal(await tokenField(p).count(), 0);
  });
  await scenario('list failure settles with explicit reload and no polling or mutations', { listFails: true }, async (p, s) => {
    await eventually(async () => /could not|unavailable|failed|unable/i.test(await alerts(p)));
    assert.equal(lists(s).length, 1);
    await pause(3500);
    assert.equal(lists(s).length, 1, 'Failed credential list must settle without automatic retries');
    assert.equal(writes(s).length, 0);
    s.listFails = false;
    await button(section(p), 'Reload access keys').click();
    await credentialRow(p, 'Existing reader').waitFor();
    assert.equal(lists(s).length, 2);
    assert.equal(await alerts(p), '');
    assert.equal(writes(s).length, 0);
  });
}
try { await main(); }
catch { checks.push({ name: 'harness', pass: false }); console.error('FAIL API credentials harness'); }
finally {
  try { if (browser) await bounded(browser.close()); }
  finally {
    console.log(JSON.stringify({ label: 'built UI / fully mocked HTTPS / no production network or backend certification', checks }));
    if (!checks.length || checks.some(check => !check.pass)) process.exitCode = 1;
  }
}
