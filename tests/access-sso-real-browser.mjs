import {createRequire} from 'node:module';
import readline from 'node:readline';
const require = createRequire(import.meta.url);
const input = readline.createInterface({input: process.stdin, crlfDelay: Infinity});
const result = {protocol: 'access-real-browser/1', passed: false, browserClosed: false, trace: []};
let browser, blocked = 0, sockets = 0;
let stage = 'input', substage = 'input';
let pendingResponses = () => [];
result.observationMode = 'headers-and-request-lifecycle-no-response-body-watchers';
result.identityChecks = [];
result.observations = [];
// Stay alive until Python terminates the containing Windows Job, including any
// browser descendants left by a failed browser.close().
setInterval(() => {}, 1000);
function need(value, label) { if (!value) throw Error(label); }
async function bounded(promise, ms = 12000) {
  let timer;
  try { return await Promise.race([promise, new Promise((_, reject) => {timer = setTimeout(() => reject(Error('bounded-timeout')), ms);})]); }
  finally { clearTimeout(timer); }
}
async function run() {
  const f = await bounded(new Promise((resolve, reject) => {
    input.once('line', line => {try {need(line.length <= 16384, 'input-limit'); resolve(JSON.parse(line));} catch {reject(Error('input-invalid'));}});
    input.once('close', () => reject(Error('input-closed')));
  }));
  const u = new URL(f.origin);
  need(u.protocol === 'https:' && u.hostname === 'localhost' && !!u.port && u.origin === f.origin, 'fixture-origin-invalid');
  need(typeof f.actor === 'string' && /^[a-f0-9]{32}$/i.test(f.actor), 'actor-invalid');
  const {chromium} = require(f.playwright);
  stage = 'launch';
  browser = await chromium.launch({headless: true, executablePath: f.chromium, timeout: 15000,
    args: ['--no-proxy-server', '--disable-background-networking', '--disable-component-update', '--disable-domain-reliability', '--disable-sync', '--no-first-run', '--host-resolver-rules=MAP localhost 127.0.0.1, MAP * ~NOTFOUND'],
    env: Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^(?:https?_proxy|all_proxy|no_proxy|sslkeylogfile)$/i.test(k)))});
  const context = await browser.newContext({ignoreHTTPSErrors: true, serviceWorkers: 'block', acceptDownloads: false});
  context.setDefaultTimeout(10000);
  await context.route('**/*', async route => {
    const request = route.request();
    let allowed = false;
    try {allowed = new URL(request.url()).origin === f.origin;} catch {}
    if (!allowed) {blocked++; await route.abort();} else await route.continue();
  });
  need(typeof context.routeWebSocket === 'function', 'playwright-websocket-routing-required');
  await context.routeWebSocket('**/*', socket => {sockets++; socket.close();});
  const page = await context.newPage();
  let pageErrors = 0;
  page.on('pageerror', () => pageErrors++);
  const exchanges = [], deletes = [], reads = [];
  // Request lifecycle is diagnostic only. Never call response.json()/body():
  // protocol body retrieval can stall even after the renderer consumed the body.
  const pending = new Map();
  pendingResponses = () => [...pending.values()].map(x => ({...x, ageMs: Date.now() - x.startedAt})).map(({startedAt, ...x}) => x);
  page.on('request', request => {
    const url = new URL(request.url());
    if (url.origin === f.origin && url.pathname.startsWith('/api/v1/'))
      pending.set(request, {method: request.method(), path: url.pathname, phase: 'awaiting-headers', startedAt: Date.now()});
  });
  page.on('requestfinished', request => pending.delete(request));
  page.on('requestfailed', request => pending.delete(request));
  page.on('response', response => {
    const request = response.request(), url = new URL(response.url());
    if (url.origin !== f.origin || !url.pathname.startsWith('/api/v1/')) return;
    const entry = {method: request.method(), path: url.pathname, status: response.status()};
    result.trace.push(entry);
    if (url.pathname === '/api/v1/session/access' && request.method() === 'POST') exchanges.push(entry);
    if (url.pathname === '/api/v1/session' && request.method() === 'DELETE') deletes.push(entry);
    if (pending.has(request)) Object.assign(pending.get(request), {phase: 'awaiting-requestfinished', status: entry.status});
    if (url.pathname === '/api/v1/session' && request.method() === 'GET') reads.push(entry);
  });
  async function observe(ms = 1200) {
    substage = 'finite-observation';
    const before = pendingResponses();
    await new Promise(resolve => setTimeout(resolve, ms));
    result.observations.push({stage, durationMs: ms, before, after: pendingResponses()});
  }
  const app = () => page.getByRole('navigation', {name: 'Main navigation', exact: true});
  async function fallback() {
    substage = 'fallback-ui';
    await page.getByRole('heading', {name: 'Welcome back', exact: true}).waitFor();
    need(await app().count() === 0, 'protected-ui-after-logout');
    for (const label of ['Username', 'Password']) need(await page.getByLabel(label, {exact: true}).isVisible(), 'password-fallback-missing');
    need(await page.getByRole('button', {name: 'Sign in', exact: true}).isVisible(), 'password-submit-missing');
    need(await page.getByRole('button', {name: 'Continue with Cloudflare', exact: true}).isVisible(), 'manual-access-missing');
  }
  async function identity(status) {
    // Actual renderer fetch with the context's own cookie jar. Never inject a
    // cookie or use Playwright's independent APIRequestContext.
    substage = 'renderer-identity-fetch';
    const r = await bounded(page.evaluate(async () => {
      const controller = new AbortController();
      const timer = setTimeout(() => controller.abort(), 8000);
      try {
        const response = await fetch('/api/v1/session', {credentials: 'same-origin', redirect: 'error', cache: 'no-store', signal: controller.signal});
        return {status: response.status, body: await response.json()};
      } finally {clearTimeout(timer);}
    }), 10000);
    substage = 'renderer-identity-assertion';
    need(r.status === status, 'real-session-status-mismatch');
    if (status === 200) need(JSON.stringify(r.body) === JSON.stringify({userId: f.actor}), 'real-actor-mismatch');
    else need(r.body?.code === 'authentication-required' && !('userId' in r.body), 'real-session-denial-mismatch');
    result.identityChecks.push({stage, status, verified: true, source: 'renderer-fetch-real-cookie-jar'});
  }
  async function cookie() {
    substage = 'real-cookie-assertions';
    const cookies = (await context.cookies(f.origin)).filter(c => c.name === 'dvr_session');
    need(cookies.length === 1, 'session-cookie-count');
    const c = cookies[0];
    need(c.secure && c.httpOnly && c.sameSite === 'Strict' && c.path === '/' && c.domain === 'localhost', 'session-cookie-attributes');
    need(c.expires > Date.now() / 1000 + 43000 && c.expires < Date.now() / 1000 + 43300, 'session-cookie-expiry');
    need(!await page.evaluate(() => document.cookie.split(';').some(v => v.trim().startsWith('dvr_session='))), 'httponly-cookie-exposed');
    return c;
  }
  if (f.delayLogout) {
    stage = 'delayed-cookie-logout';
    const delayedPage = await context.newPage();
    await delayedPage.goto(f.origin + '/find', {waitUntil: 'load'});
    await bounded(delayedPage.evaluate(async () => {
      for (let n = 0; n < 100; n++) {
        if ((await (await fetch('/fixture/delay-status')).json()).held) return;
        await new Promise(r => setTimeout(r, 50));
      }
      throw Error('delay-not-held');
    }));
    await page.goto(f.origin + '/find', {waitUntil: 'load'});
    await app().waitFor();
    await identity(200);
    await page.locator('.dvr-more:not([open]) > summary').click();
    await page.getByRole('button', {name: 'Sign out of DVR', exact: true}).click();
    await fallback();
    await identity(401);
    const response = delayedPage.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/session/access');
    await page.evaluate(() => fetch('/fixture/delay-release', {method: 'POST'}));
    need((await response).status() === 200, 'delayed-real-exchange-failed');
    await delayedPage.getByRole('heading', {name: 'Welcome back', exact: true}).waitFor();
    // Prove the real late Set-Cookie is valid, then prove reload does not use
    // it to re-enter the UI. This is suppression, not all-session revocation.
    await identity(200);
    await page.reload({waitUntil: 'load'});
    await fallback();
    await delayedPage.reload({waitUntil: 'load'});
    await delayedPage.getByRole('heading', {name: 'Welcome back', exact: true}).waitFor();
    need(await page.evaluate(() => localStorage.getItem('dvr:access-suppressed:v1')) !== null, 'late-cookie-cleared-suppression');
    await page.getByRole('button', {name: 'Continue with Cloudflare', exact: true}).click();
    await app().waitFor();
    await identity(200);
    need(await page.evaluate(() => localStorage.getItem('dvr:access-suppressed:v1')) === null, 'explicit-continue-marker');
    result.delayedCookieInstalled = true;
    result.twoTabReloadSuppressionVerified = true;
    result.explicitContinueVerified = true;
    result.passed = true;
    return;
  }
  stage = 'automatic-exchange'; substage = 'navigation';
  await page.goto(f.origin + '/find', {waitUntil: 'load', timeout: 15000});
  substage = 'protected-ui-wait';
  await app().waitFor();
  await observe();
  need(exchanges.length === 1 && exchanges[0].status === 200, 'automatic-exchange-count');
  need(reads.some(r => r.status === 401) && reads.some(r => r.status === 200), 'startup-session-verification-missing');
  await identity(200);
  const first = await cookie();
  need(await page.getByRole('button', {name: 'Search', exact: true}).isVisible(), 'protected-find-missing');
  result.automaticExchangeVerified = true;
  stage = 'logout'; substage = 'logout-click-and-response';
  const deleted = page.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/session' && r.request().method() === 'DELETE');
  await page.locator('.dvr-more:not([open]) > summary').click();
  await page.getByRole('button', {name: 'Sign out of DVR', exact: true}).click();
  need((await deleted).status() === 204, 'real-delete-failed');
  await fallback();
  await identity(401);
  // Server intentionally retains the revoked cookie to prevent a delayed
  // logout response from erasing a newer login. Session gone means revoked.
  const retained = await cookie();
  need(retained.value === first.value, 'unexpected-logout-cookie-replacement');
  need(await page.evaluate(() => localStorage.getItem('dvr:access-suppressed:v1')) !== null, 'durable-suppression-missing');
  stage = 'suppressed-reload'; substage = 'reload-navigation';
  const reloadReadStart = reads.length;
  await page.reload({waitUntil: 'load', timeout: 15000});
  await fallback();
  await observe(2000);
  need(reads.slice(reloadReadStart).some(r => r.status === 401), 'reload-denial-missing');
  await identity(401);
  need(exchanges.length === 1 && deletes.length === 1, 'automatic-exchange-after-logout');
  need(reads.at(-1)?.status === 401, 'reload-denial-missing');
  result.logoutRevocationVerified = true;
  result.suppressedReloadObservationMs = 2000;
  result.passwordFallbackVisible = true;
  stage = 'explicit-continue'; substage = 'continue-click-and-response';
  const exchanged = page.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/session/access' && r.request().method() === 'POST');
  await page.getByRole('button', {name: 'Continue with Cloudflare', exact: true}).click();
  need((await exchanged).status() === 200, 'explicit-exchange-failed');
  substage = 'protected-ui-wait';
  await app().waitFor();
  await observe();
  await identity(200);
  const second = await cookie();
  need(second.value !== first.value, 'exchange-reused-session-token');
  need(exchanges.length === 2 && exchanges.every(x => x.status === 200) && deletes.length === 1, 'final-auth-counts');
  need(await page.evaluate(() => localStorage.getItem('dvr:access-suppressed:v1')) === null, 'explicit-continue-did-not-clear-suppression');
  need(blocked === 0 && sockets === 0 && pageErrors === 0, 'browser-unexpected-network-or-error');
  need(!result.trace.some(x => x.method === 'POST' && x.path === '/api/v1/session'), 'unexpected-password-submission');
  result.manualExchangeVerified = true;
  result.sessionCookie = {secure: true, httpOnly: true, sameSite: 'Strict', path: '/', domain: 'localhost', valueRecorded: false};
  result.passed = true;
}
try {await bounded(run(), 75000);}
catch (error) {result.passed = false; result.failureStage = stage; result.failureSubstage = substage; result.pendingResponsesAtFailure = pendingResponses(); const code = String(error?.message || ''); result.failureCode = /^[a-z][a-z0-9-]{0,90}$/.test(code) ? code : 'browser-assertion-or-timeout';}
finally {
  try {if (browser) {await bounded(browser.close(), 8000); result.browserClosed = true;}}
  catch {result.passed = false;}
  result.blockedRequests = blocked;
  result.blockedWebSockets = sockets;
  input.close();
  process.stdout.write(JSON.stringify(result) + '\n');
  // Python owns final process-tree termination and active-process verification.
}
