import http from 'node:http';
import readline from 'node:readline';
import {createRequire} from 'node:module';
const require = createRequire(import.meta.url);
const input = readline.createInterface({input: process.stdin, crlfDelay: Infinity});
const result = {protocol: 'logout-browser/1', outcome: 'ERROR', browserClosed: false};
let browser, context, release, routeDone, pendingDelete;
let blocked = 0;
const sockets = new Set();
function need(value) { if (!value) throw Error('check-failed'); }
function deferred() { let resolve; const promise = new Promise(r => { resolve = r; }); return {promise, resolve}; }
async function bounded(promise, ms = 12000) {
  let timer;
  try { return await Promise.race([promise, new Promise((_, reject) => {
    timer = setTimeout(() => reject(Error('timeout')), ms);
  })]); } finally { clearTimeout(timer); }
}
const fixture = new Promise((resolve, reject) => {
  input.once('line', line => {
    try { need(line.length <= 16384); resolve(JSON.parse(line)); } catch { reject(Error('input')); }
  });
  input.once('close', () => reject(Error('input-closed')));
});
// Keep the Popen-owned tree root alive until Python calls its supplied stop helper.
const keepAlive = setInterval(() => {}, 1000);

async function run() {
  const f = await bounded(fixture);
  const origin = new URL(f.origin);
  need(origin.protocol === 'http:' && origin.hostname === '127.0.0.1'
    && origin.port && origin.port !== '18743' && origin.origin === f.origin);
  need(typeof f.actor === 'string' && typeof f.username === 'string' && typeof f.password === 'string');
  const {chromium} = require(process.env.PLAYWRIGHT_MODULE);
  browser = await chromium.launch({headless: true, timeout: 15000,
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
  context = await browser.newContext({serviceWorkers: 'block', acceptDownloads: false});
  context.setDefaultTimeout(10000);
  await context.route('**/*', async route => {
    const r = route.request(), u = new URL(r.url());
    const allowed = u.origin === f.origin && !u.search
      && ((u.pathname === '/api/v1/csrf' && r.method() === 'GET')
        || (u.pathname === '/api/v1/session' && ['GET', 'POST', 'DELETE'].includes(r.method())));
    if (!allowed) { blocked++; await route.abort(); } else await route.continue();
  });
  const oldPage = await context.newPage();
  const newPage = await context.newPage();
  for (const page of [oldPage, newPage]) {
    const response = await page.goto(f.origin + '/api/v1/csrf', {waitUntil: 'load'});
    need(response.status() === 200);
  }
  async function api(page, method, path, body, csrf) {
    return bounded(page.evaluate(async ({method, path, body, csrf}) => {
      const headers = {};
      if (csrf !== undefined) headers['X-DVR-CSRF'] = csrf;
      if (body !== undefined) headers['Content-Type'] = 'application/json';
      const r = await fetch('/api/v1' + path, {method, credentials: 'same-origin',
        redirect: 'error', headers, body: body === undefined ? undefined : JSON.stringify(body)});
      const text = await r.text();
      return {status: r.status, body: text ? JSON.parse(text) : null};
    }, {method, path, body, csrf}));
  }
  function identity(r) {
    need(r.status === 200 && r.body && Object.keys(r.body).length === 1 && r.body.userId === f.actor);
  }
  function denied(r) {
    need(r.status === 401 && r.body?.code === 'authentication-required' && !('userId' in r.body));
  }
  async function cookie() {
    const values = (await context.cookies(f.origin)).filter(c => c.name === 'dvr_session');
    need(values.length <= 1);
    return values[0];
  }
  async function cookieHeader() {
    return (await context.cookies(f.origin)).map(c => c.name + '=' + c.value).join('; ');
  }
  function raw(method, headers) {
    return new Promise((resolve, reject) => {
      const request = http.request({hostname: '127.0.0.1', port: Number(origin.port),
        path: '/api/v1/session', method, headers, agent: false}, response => {
        const chunks = []; let size = 0;
        response.on('data', chunk => {
          size += chunk.length;
          if (size > 1048576) request.destroy(Error('response-limit'));
          else chunks.push(chunk);
        });
        response.on('error', reject);
        response.on('end', () => resolve({status: response.statusCode,
          rawHeaders: response.rawHeaders, body: Buffer.concat(chunks)}));
      });
      sockets.add(request);
      const timer = setTimeout(() => request.destroy(Error('transport-timeout')), 5000);
      request.on('close', () => { clearTimeout(timer); sockets.delete(request); });
      request.on('error', reject);
      request.end();
    });
  }
  async function rawIdentity(header, expected) {
    const r = await raw('GET', {Cookie: header});
    const value = {status: r.status, body: r.body.length ? JSON.parse(r.body.toString('utf8')) : null};
    if (expected === 200) identity(value); else denied(value);
  }
  const csrfResponse = await api(oldPage, 'GET', '/csrf');
  need(csrfResponse.status === 200 && typeof csrfResponse.body.csrfToken === 'string');
  const csrf = csrfResponse.body.csrfToken;
  const credentials = {username: f.username, password: f.password};
  async function login(page) {
    need((await api(page, 'POST', '/session', credentials, csrf)).status === 200);
    const c = await cookie();
    need(c && c.httpOnly && c.sameSite === 'Strict' && c.path === '/' && !c.secure);
    identity(await api(page, 'GET', '/session'));
    return c.value;
  }
  const oldToken = await login(oldPage);
  const oldHeader = await cookieHeader();
  need((await api(oldPage, 'DELETE', '/session')).status === 403);
  identity(await api(oldPage, 'GET', '/session'));

  const captured = deferred();
  release = deferred();
  routeDone = deferred();
  let intercepted = 0;
  await oldPage.route(f.origin + '/api/v1/session', async route => {
    if (route.request().method() !== 'DELETE') { await route.fallback(); return; }
    try {
      need(++intercepted === 1);
      const headers = await route.request().allHeaders();
      need(headers.cookie === oldHeader && headers.origin === f.origin && headers['x-dvr-csrf'] === csrf);
      // No Playwright request client: its cookie jar must not see this response.
      const held = await raw('DELETE', headers);
      need(held.status === 204);
      const converted = {};
      const seen = new Set();
      let cookieCount = 0;
      for (let i = 0; i < held.rawHeaders.length; i += 2) {
        const name = held.rawHeaders[i], lower = name.toLowerCase();
        if (lower === 'set-cookie') cookieCount++;
        // Fail closed on repeated fields rather than silently combining cookies.
        need(!seen.has(lower)); seen.add(lower);
        converted[name] = held.rawHeaders[i + 1];
      }
      need(cookieCount <= 1);
      result.deleteSetCookieCount = cookieCount;
      captured.resolve({held, converted});
      await release.promise;
      await route.fulfill({status: held.status, headers: converted, body: held.body});
    } catch {
      captured.resolve(null);
      try { await route.abort(); } catch {}
    } finally { routeDone.resolve(); }
  });
  // This evaluation remains pending while the backend has already revoked A.
  pendingDelete = api(oldPage, 'DELETE', '/session', undefined, csrf);
  pendingDelete.catch(() => {});
  const response = await bounded(captured.promise);
  need(response);
  need((await cookie())?.value === oldToken);
  denied(await api(oldPage, 'GET', '/session'));
  await rawIdentity(oldHeader, 401);
  const newToken = await login(newPage);
  need(newToken !== oldToken);
  const newHeader = await cookieHeader();
  // Still holding the DELETE response: only actual login has changed the jar.
  need((await cookie())?.value === newToken);
  release.resolve();
  need((await pendingDelete).status === 204);
  await bounded(routeDone.promise);
  await oldPage.unroute(f.origin + '/api/v1/session');
  const delayed = await api(newPage, 'GET', '/session');
  result.delayedStatus = delayed.status;
  const after = await cookie();
  result.cookieErased = !after;
  await rawIdentity(newHeader, 200);
  await rawIdentity(oldHeader, 401);
  result.newServerSessionStillValid = true;
  result.oldSessionRemainsRevoked = true;

  // Exercise normal browser logout on GREEN; on RED the preserved independent
  // new credential permits revocation without fabricating/restoring any cookie.
  if (delayed.status === 200) {
    identity(delayed);
    need(after?.value === newToken && result.deleteSetCookieCount === 0);
    need(!Object.keys(response.converted).some(k => k.toLowerCase() === 'clear-site-data'));
    need((await api(newPage, 'DELETE', '/session', undefined, csrf)).status === 204);
    need((await cookie())?.value === newToken);
  } else {
    denied(delayed);
    need(!after && result.deleteSetCookieCount === 1);
    const entries = Object.entries(response.converted);
    const deletion = entries.find(([name]) => name.toLowerCase() === 'set-cookie')?.[1];
    need(typeof deletion === 'string' && /^dvr_session=/i.test(deletion)
      && /(?:max-age=0|expires=)/i.test(deletion));
    need((await raw('DELETE', {Cookie: newHeader, Origin: f.origin, 'X-DVR-CSRF': csrf})).status === 204);
  }
  await rawIdentity(newHeader, 401);
  denied(await api(newPage, 'GET', '/session'));
  result.normalLogoutVerified = true;
  need(intercepted === 1 && blocked === 0);
  result.outcome = delayed.status === 200 ? 'PASS' : 'RED';
}

try { await bounded(run(), 70000); }
catch { result.outcome = 'ERROR'; }
finally {
  release?.resolve();
  for (const request of sockets) request.destroy();
  if (routeDone) { try { await bounded(routeDone.promise, 6000); } catch {} }
  if (pendingDelete) { try { await bounded(pendingDelete, 2000); } catch {} }
  try {
    if (browser) await bounded(browser.close(), 8000);
    result.browserClosed = !!browser;
  } catch { result.outcome = 'ERROR'; }
  result.blockedRequests = blocked;
  process.stdout.write(JSON.stringify(result) + '\n');
  // Parent owns termination; do not exit and orphan an unclosed browser tree.
}
