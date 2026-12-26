import assert from 'node:assert/strict';
import http from 'node:http';
import path from 'node:path';
import fs from 'node:fs/promises';
import { createRequire } from 'node:module';

// Actual built UI, explicitly mocked HTTP. No backend or cookie certification.
const require = createRequire(import.meta.url);
const KEY = 'dvr:access-suppressed:v1';
const ACTOR = 'aaaaaaaaaaaa4aaa8aaaaaaaaaaaaaaa';
const TOKEN = 'fixture-csrf-header-value-000000000000';
const filter = process.argv[3] || '';
const checks = [];
let browser, server, origin;
function barrier() {
  let resolve;
  const promise = new Promise(r => { resolve = r; });
  return { promise, resolve };
}
async function bounded(promise, label = 'operation') {
  let timer;
  try {
    return await Promise.race([promise, new Promise((_, reject) => {
      timer = setTimeout(() => reject(Error(label + ' timed out')), 8000);
    })]);
  } finally { clearTimeout(timer); }
}
const button = (p, name) => p.getByRole('button', { name, exact: true });
const app = p => p.getByRole('navigation', { name: 'Main navigation', exact: true });
async function fallback(p) {
  await p.getByRole('heading', { name: 'Welcome back', exact: true }).waitFor();
  assert.equal(await app(p).count(), 0);
  assert.ok(await p.getByLabel('Username', { exact: true }).isVisible());
  assert.ok(await p.getByLabel('Password', { exact: true }).isVisible());
  assert.equal(await p.getByLabel('Password', { exact: true }).inputValue(), '');
}
async function drain(p) {
  await bounded(p.evaluate(() => new Promise(resolve => {
    setTimeout(() => requestAnimationFrame(() => requestAnimationFrame(resolve)), 0);
  })), 'browser drain');
}
async function fixture(options = {}) {
  const context = await browser.newContext({ serviceWorkers: 'block', acceptDownloads: false });
  context.setDefaultTimeout(6000);
  const s = { gets: 0, exchanges: 0, deletes: 0, local: 0, log: [], errors: [], releases: [], completed: [], ...options };
  await context.addInitScript(({ key, seeded, unavailable, eligibilityFlip }) => {
    if (seeded && !sessionStorage.getItem('fixture-seeded')) {
      localStorage.setItem(key, 'signed-out');
      sessionStorage.setItem('fixture-seeded', 'yes');
    }
    const get = Storage.prototype.getItem, set = Storage.prototype.setItem;
    let suppressionReads = 0;
    Storage.prototype.getItem = function(k) {
      if (this === localStorage) {
        if (unavailable === 'read') throw new DOMException('Unavailable', 'SecurityError');
        // First eligibility call reads this key twice. Change eligibility at
        // access() preflight, without a storage event or generation change.
        if (eligibilityFlip && k === key && ++suppressionReads === 3) set.call(this, key, 'signed-out');
      }
      return get.call(this, k);
    };
    Storage.prototype.setItem = function(k, v) {
      if (this === localStorage && unavailable === 'write') throw new DOMException('Unavailable', 'QuotaExceededError');
      return set.call(this, k, v);
    };
    // A finite browser-side barrier acknowledges fetch body consumption.
    const originalFetch = window.fetch;
    window.__authBodies = [];
    window.fetch = async (...args) => {
      const response = await originalFetch(...args);
      const json = response.json.bind(response);
      response.json = async () => {
        try { return await json(); }
        finally { window.__authBodies.push(new URL(response.url).pathname); }
      };
      return response;
    };
  }, { key: KEY, seeded: !!s.seeded, unavailable: s.unavailable, eligibilityFlip: !!s.eligibilityFlip });
  const json = (route, body, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
  async function answer(route, mode, identity = false) {
    if (mode === 'network') return route.abort('failed');
    if (mode === 'unreadable') return route.fulfill({ status: 200, contentType: 'application/json', body: '{' });
    if (mode === 'invalid') return json(route, { userId: ACTOR, extra: true });
    if (mode === 'zero') return json(route, { userId: '00000000000000000000000000000000' });
    if (typeof mode === 'number') return json(route, { code: 'session-expired' }, mode);
    return json(route, identity ? { userId: ACTOR } : {});
  }
  await context.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), method = request.method();
    if (url.origin !== origin) { s.errors.push('external request'); return route.abort(); }
    if (!url.pathname.startsWith('/api/')) return route.continue();
    const endpoint = url.pathname.slice('/api/v1'.length);
    s.log.push(method + ' ' + endpoint);
    if (method !== 'GET') assert.equal(request.headers()['x-dvr-csrf'], TOKEN);
    if (endpoint === '/csrf') return route.fulfill({ status: s.csrfFailure ? 500 : 200,
      contentType: 'application/json', body: JSON.stringify({ csrfToken: TOKEN }),
      headers: { ...(s.localOnly ? {} : { 'DVR-Cloudflare-Sign-In': 'available' }),
        ...(s.cloudflareOnly ? { 'DVR-Sign-In-Mode': 'cloudflare-only' } : {}) } });
    if (endpoint === '/setup' && method === 'GET') return json(route, { setupRequired: !!s.setup }, s.setupFailure ? 500 : 200);
    if (endpoint === '/setup-capability/renew' && method === 'POST' && s.setup) return route.fulfill({ status: 204 });
    if (endpoint === '/setup' && method === 'POST' && s.setup) {
      const credentials = request.postDataJSON();
      if (credentials.bootstrapCapability === 'expired-fixture-code') return json(route, { code: 'bootstrap-capability-rejected' }, 403);
      assert.deepEqual(credentials, { username: 'fixture-user', password: 'fixture-password-only', bootstrapCapability: 'fresh-fixture-code' });
      s.setup = false;
      s.created = true;
      return json(route, { created: true }, 201);
    }
    if (endpoint === '/health') return json(route, {}, 401);
    if (endpoint === '/session/access' && method === 'POST') {
      s.exchanges++;
      assert.ok(s.log.indexOf('GET /csrf') < s.log.indexOf('POST /session/access'));
      assert.ok(s.log.indexOf('GET /setup') < s.log.indexOf('POST /session/access'));
      s.exchangeEntered?.resolve();
      if (s.exchangeGate) await bounded(s.exchangeGate.promise, 'exchange release');
      await answer(route, s.exchange);
      return;
    }
    if (endpoint === '/session' && method === 'GET') {
      const n = ++s.gets;
      if (s.holdGet === n) {
        s.getEntered.resolve();
        await bounded(s.getGate.promise, 'session release');
      }
      await answer(route, s.afterLogout ? 401 : n === 1 ? (s.initial ?? 401) : s.identity, true);
      return;
    }
    if (endpoint === '/session' && method === 'DELETE') {
      s.deletes++;
      if (!s.unavailable) assert.ok(await request.frame().page().evaluate(key => localStorage.getItem(key), KEY), 'Suppression must precede DELETE');
      s.afterLogout = true;
      s.deleteEntered?.resolve();
      if (s.deleteGate) await bounded(s.deleteGate.promise, 'delete release');
      if (s.deleteFailure) return route.abort('failed');
      return route.fulfill({ status: 204 });
    }
    if (endpoint === '/session' && method === 'POST') {
      s.local++;
      if (s.created && s.setupSignInFails) return json(route, { code: 'invalid-login' }, 401);
      if (s.localSuccess) {
        assert.deepEqual(request.postDataJSON(), { username: 'fixture-user', password: 'fixture-password-only' });
        s.afterLogout = false;
        s.identity = 'valid';
        if (s.created) s.initial = 'valid';
        return json(route, {});
      }
      s.errors.push('unexpected local login submission');
      return json(route, {}, 401);
    }
    if (method === 'GET') return json(route, { items: [], nextCursor: null, catalogueVersion: 'a'.repeat(64), window: { fromUtcMs: 0, toUtcMs: 1 } });
    s.errors.push(method + ' ' + endpoint);
    return json(route, {}, 500);
  });
  const p = await context.newPage();
  p.on('pageerror', error => s.errors.push(error.message));
  return {
    context, p, s,
    open: () => p.goto(origin + '/'),
    async close() {
      for (const release of s.releases) release();
      try { assert.deepEqual(s.errors, []); } finally { await bounded(context.close(), 'context cleanup'); }
    }
  };
}
async function test(name, options, run) {
  if (filter && !name.includes(filter)) return;
  let f;
  try {
    f = await fixture(options);
    await run(f);
    checks.push({ name, pass: true });
    console.log('PASS ' + name);
  } catch (error) {
    checks.push({ name, pass: false });
    console.error('FAIL ' + name, error.stack);
  } finally {
    if (f) try { await f.close(); } catch (error) {
      checks.push({ name: name + ' cleanup', pass: false }); console.error(error.stack);
    }
  }
}
async function writer(f) {
  const other = await f.context.newPage();
  await other.goto(origin + '/fixture-writer.html');
  return other;
}
async function suppressFrom(other, p) {
  await p.evaluate(key => {
    window.__suppressionSeen = new Promise(resolve => {
      const listener = event => {
        if (event.key === key && event.newValue !== null) {
          removeEventListener('storage', listener); resolve(true);
        }
      };
      addEventListener('storage', listener);
    });
  }, KEY);
  await other.evaluate(key => localStorage.setItem(key, 'signed-out'), KEY);
  await bounded(p.evaluate(() => window.__suppressionSeen), 'actual storage event');
  await fallback(p);
}
async function watchStorage(p, key) {
  await p.evaluate(expectedKey => {
    window.__nativeStorageSeen = new Promise(resolve => {
      const listener = event => {
        if (event.isTrusted && event.storageArea === localStorage && event.key === expectedKey) {
          removeEventListener('storage', listener);
          resolve({ key: event.key, newValue: event.newValue });
        }
      };
      addEventListener('storage', listener);
    });
  }, key);
}
async function storageSeen(p) {
  const event = await bounded(p.evaluate(() => window.__nativeStorageSeen), 'native storage acknowledgement');
  await drain(p);
  return event;
}
async function localSignIn(p) {
  await p.getByLabel('Username', { exact: true }).fill('fixture-user');
  await p.getByLabel('Password', { exact: true }).fill('fixture-password-only');
  await button(p, 'Sign in').click();
  await app(p).waitFor();
}
async function retainedAttempts(p) {
  await p.evaluate(() => {
    const b = [...document.querySelectorAll('button')].find(x => x.textContent === 'Continue with Cloudflare');
    const props = node => node[Object.keys(node).find(k => k.startsWith('__reactProps$'))];
    const form = document.querySelector('form');
    props(b).onClick(); props(b).onClick();
    props(form).onSubmit({ preventDefault() {}, currentTarget: form });
  });
}
async function consumed(p, endpoint, count) {
  await p.waitForFunction(({ endpoint, count }) => window.__authBodies.filter(x => x === endpoint).length >= count, { endpoint, count });
  await drain(p);
}
async function run() {
  await test('Cloudflare-only public sign-in opens the DVR without local setup', { cloudflareOnly: true }, async f => {
    await f.open(); await app(f.p).waitFor();
    assert.equal(f.s.exchanges, 1);
    assert.equal(f.s.local, 0);
  });
  await test('Cloudflare-only local address shows no credential form', { cloudflareOnly: true, localOnly: true, initial: 403 }, async f => {
    await f.open(); await f.p.getByRole('heading', { name: 'Cloudflare Access' }).waitFor();
    await f.p.getByText('Open the public DVR address', { exact: false }).waitFor();
    assert.equal(await f.p.getByLabel('Password', { exact: true }).count(), 0);
    assert.equal(f.s.exchanges, 0);
  });
  await test('local sign-in without Cloudflare exchange', { localOnly: true, localSuccess: true }, async f => {
    await f.open(); await fallback(f.p);
    assert.equal(await button(f.p, 'Continue with Cloudflare').count(), 0);
    await localSignIn(f.p); await app(f.p).waitFor();
    assert.equal(f.s.exchanges, 0);
  });
  await test('auto401', {}, async f => {
    await f.open(); await app(f.p).waitFor();
    assert.equal(f.s.exchanges, 1); assert.equal(f.s.gets, 2);
    assert.deepEqual(f.s.log.slice(0, 5), ['GET /csrf', 'GET /setup', 'GET /session', 'POST /session/access', 'GET /session']);
  });
  await test('existing verified session', { initial: 'valid' }, async f => {
    await f.open(); await app(f.p).waitFor(); assert.equal(f.s.exchanges, 0);
  });
  for (const initial of [500, 403, 404, 'network', 'invalid', 'zero', 'unreadable']) {
    await test('session refusal ' + initial + ' with protected health', { initial }, async f => {
      await f.open(); await fallback(f.p); await drain(f.p);
      assert.equal(f.s.exchanges, 0); assert.equal(f.s.gets, 1);
    });
  }
  for (const exchange of [401, 403, 404, 500, 'network']) {
    await test('exchange refusal ' + exchange, { exchange }, async f => {
      await f.open(); await fallback(f.p); await drain(f.p);
      assert.equal(f.s.exchanges, 1); assert.equal(f.s.gets, 1);
      // 404 (SSO not configured) and 403 (not via trusted proxy) are not verification
      // failures: the automatic attempt stays silent and hides unavailable SSO.
      const failed = f.p.getByText('Cloudflare sign-in could not be verified', { exact: false });
      assert.equal(await failed.count(), exchange === 403 || exchange === 404 ? 0 : 1);
      assert.equal(await button(f.p, 'Continue with Cloudflare').count(), exchange === 403 || exchange === 404 ? 0 : 1);
    });
  }
  for (const identity of ['invalid', 'zero', 'unreadable', 'network', 401, 500]) {
    await test('verification refuses ' + identity, { identity }, async f => {
      await f.open(); await fallback(f.p); await drain(f.p);
      assert.equal(f.s.exchanges, 1); assert.equal(f.s.gets, 2);
    });
  }
  await test('setup required', { setup: true }, async f => {
    await f.open(); await f.p.getByRole('heading', { name: 'Create your DVR account', exact: true }).waitFor();
    assert.equal(f.s.exchanges, 0); assert.equal(f.s.gets, 0);
  });
  for (const setupSignInFails of [false, true]) {
    await test(`setup code recovery and ${setupSignInFails ? 'sign-in fallback' : 'automatic sign-in'}`, { setup: true, localOnly: true, localSuccess: true, setupSignInFails }, async f => {
      await f.open();
      await f.p.getByLabel('Username', { exact: true }).fill('fixture-user');
      await f.p.getByLabel('Password (at least 12 characters)', { exact: true }).fill('fixture-password-only');
      const code = f.p.getByLabel('Setup code', { exact: true });
      await code.fill('expired-fixture-code');
      await button(f.p, 'Create account and continue').click();
      await f.p.getByRole('alert').filter({ hasText: 'wrong or too old' }).waitFor();
      await button(f.p, 'Request new setup code').click();
      await f.p.getByText('New code ready.', { exact: false }).waitFor();
      assert.equal(await code.inputValue(), '');
      await code.fill(' fresh-fixture-code ');
      await button(f.p, 'Create account and continue').click();
      if (setupSignInFails) {
        await fallback(f.p);
        await f.p.getByText('Your DVR account was created.', { exact: false }).waitFor();
      } else {
        await app(f.p).waitFor();
        assert.equal(new URL(f.p.url()).pathname, '/settings');
      }
      assert.equal(f.s.local, 1);
      assert.equal(f.s.exchanges, 0);
    });
  }
  for (const failure of ['csrfFailure', 'setupFailure']) {
    await test(failure, { [failure]: true }, async f => {
      await f.open(); await f.p.getByText('The DVR is not responding.', { exact: true }).waitFor();
      assert.equal(f.s.exchanges, 0); assert.equal(f.s.gets, 0);
    });
  }
  for (const unavailable of ['read', 'write']) {
    await test('storage unavailable ' + unavailable + ' manual override', { unavailable }, async f => {
      await f.open(); await fallback(f.p); assert.equal(f.s.exchanges, 0);
      await button(f.p, 'Continue with Cloudflare').click(); await app(f.p).waitFor();
      assert.equal(f.s.exchanges, 1); assert.equal(f.s.gets, 2);
    });
  }
  await test('eligibility changes at access preflight shows login', { eligibilityFlip: true }, async f => {
    await f.open(); await fallback(f.p); assert.equal(f.s.exchanges, 0);
    assert.equal(f.s.gets, 1);
  });
  await test('manual clears marker and synchronous submit exclusion', { seeded: true, exchangeGate: barrier(), exchangeEntered: barrier() }, async f => {
    f.s.releases.push(f.s.exchangeGate.resolve);
    await f.open(); await fallback(f.p); assert.equal(f.s.exchanges, 0);
    await retainedAttempts(f.p); await bounded(f.s.exchangeEntered.promise);
    assert.equal(await f.p.evaluate(key => localStorage.getItem(key), KEY), null);
    await drain(f.p); assert.equal(f.s.exchanges, 1); assert.equal(f.s.local, 0);
    f.s.exchangeGate.resolve(); await app(f.p).waitFor(); assert.equal(f.s.gets, 2);
  });
  for (const deleteFailure of [false, true]) {
    await test('durable logout ' + (deleteFailure ? 'uncertain' : 'confirmed'), { initial: 'valid', deleteFailure, deleteGate: barrier(), deleteEntered: barrier() }, async f => {
      f.s.releases.push(f.s.deleteGate.resolve);
      await f.open(); await app(f.p).waitFor();
      await f.p.locator('.dvr-more:not([open]) > summary').click();
      await button(f.p, 'Sign out of DVR').click(); await bounded(f.s.deleteEntered.promise);
      assert.equal(await f.p.locator('form').count(), 0);
      assert.equal(await button(f.p, 'Continue with Cloudflare').count(), 0);
      assert.equal(f.s.local, 0); assert.equal(f.s.exchanges, 0);
      f.s.deleteGate.resolve();
      if (deleteFailure) {
        await f.p.getByText(/You may still be signed in/).waitFor();
        assert.equal(await f.p.locator('form').count(), 0);
        assert.equal(await button(f.p, 'Continue with Cloudflare').count(), 0);
      } else await fallback(f.p);
      await f.p.reload(); await fallback(f.p); assert.equal(f.s.exchanges, 0);
      const other = await f.context.newPage(); await other.goto(origin + '/'); await fallback(other);
      assert.equal(f.s.exchanges, 0); assert.equal(f.s.deletes, 1); assert.equal(f.s.local, 0);
    });
  }
  await test('repeated logout notifies authenticated sibling after local login', { initial: 'valid', localSuccess: true }, async f => {
    await f.open(); await app(f.p).waitFor();
    await f.p.locator('.dvr-more:not([open]) > summary').click();
    await button(f.p, 'Sign out of DVR').click(); await fallback(f.p);
    const first = await f.p.evaluate(key => localStorage.getItem(key), KEY);
    assert.ok(first);
    await localSignIn(f.p);
    assert.equal(await f.p.evaluate(key => localStorage.getItem(key), KEY), null);
    const sibling = await f.context.newPage();
    await sibling.goto(origin + '/'); await app(sibling).waitFor();
    await watchStorage(sibling, KEY);
    await f.p.locator('.dvr-more:not([open]) > summary').click();
    await button(f.p, 'Sign out of DVR').click(); await fallback(f.p);
    const second = await f.p.evaluate(key => localStorage.getItem(key), KEY);
    assert.ok(second); assert.notEqual(second, first);
    const event = await storageSeen(sibling);
    assert.equal(event.newValue, second);
    await fallback(sibling); await drain(f.p);
    assert.equal(f.s.local, 1); assert.equal(f.s.exchanges, 0); assert.equal(f.s.deletes, 2);
  });
  for (const change of ['clear', 'set']) {
    for (const deleteFailure of [false, true]) {
      await test('held logout native ' + change + ' ' + (deleteFailure ? 'uncertain' : 'confirmed'), { initial: 'valid', deleteFailure, deleteGate: barrier(), deleteEntered: barrier() }, async f => {
        f.s.releases.push(f.s.deleteGate.resolve);
        await f.open(); await app(f.p).waitFor();
        const other = await writer(f);
        await f.p.locator('.dvr-more:not([open]) > summary').click();
        await button(f.p, 'Sign out of DVR').click(); await bounded(f.s.deleteEntered.promise);
        await watchStorage(f.p, change === 'clear' ? null : KEY);
        await other.evaluate(({ key, change }) => {
          if (change === 'clear') localStorage.clear();
          else localStorage.setItem(key, 'fixture-other-tab-notification');
        }, { key: KEY, change });
        const event = await storageSeen(f.p);
        assert.equal(event.newValue, change === 'clear' ? null : 'fixture-other-tab-notification');
        assert.equal(await f.p.locator('form').count(), 0);
        assert.equal(await button(f.p, 'Continue with Cloudflare').count(), 0);
        assert.equal(f.s.exchanges, 0); assert.equal(f.s.local, 0); assert.equal(f.s.deletes, 1);
        f.s.deleteGate.resolve();
        if (deleteFailure) {
          await f.p.getByText(/You may still be signed in/).waitFor();
          assert.equal(await f.p.locator('form').count(), 0);
          assert.equal(await button(f.p, 'Continue with Cloudflare').count(), 0);
        } else await fallback(f.p);
        await drain(f.p);
        assert.equal(f.s.exchanges, 0); assert.equal(f.s.local, 0); assert.equal(f.s.deletes, 1);
      });
    }
  }
  for (const unavailable of ['read', 'write']) {
    await test('confirmed logout preserves storage warning ' + unavailable, { initial: 'valid', unavailable, deleteGate: barrier(), deleteEntered: barrier() }, async f => {
      f.s.releases.push(f.s.deleteGate.resolve);
      await f.open();
      if (unavailable === 'read') {
        await fallback(f.p);
        await button(f.p, 'Continue with Cloudflare').click();
      }
      await app(f.p).waitFor();
      await f.p.locator('.dvr-more:not([open]) > summary').click();
      await button(f.p, 'Sign out of DVR').click(); await bounded(f.s.deleteEntered.promise);
      const warning = f.p.getByText('You may still be signed in. Reload the page to check.', { exact: true });
      await warning.waitFor();
      f.s.deleteGate.resolve(); await fallback(f.p); await drain(f.p);
      await warning.waitFor();
      assert.equal(await f.p.getByText('Signed out of DVR. Your Cloudflare session may remain active.', { exact: true }).count(), 0);
      assert.equal(f.s.deletes, 1); assert.equal(f.s.exchanges, unavailable === 'read' ? 1 : 0); assert.equal(f.s.local, 0);
    });
  }
  for (const holdGet of [1, 2]) {
    await test('actual storage event fences held session ' + holdGet, { holdGet, getEntered: barrier(), getGate: barrier() }, async f => {
      f.s.releases.push(f.s.getGate.resolve);
      await f.open(); await bounded(f.s.getEntered.promise);
      const other = await writer(f); await suppressFrom(other, f.p);
      f.s.getGate.resolve();
      // The initial 401 throws before JSON consumption; the successful second
      // GET consumes JSON, so use the network response barrier for the former.
      if (holdGet === 2) await consumed(f.p, '/api/v1/session', 1);
      else {
        await f.p.waitForFunction(() => performance.getEntriesByType('resource').some(x => new URL(x.name).pathname === '/api/v1/session'));
        await drain(f.p);
      }
      await fallback(f.p); assert.equal(f.s.exchanges, holdGet === 1 ? 0 : 1); assert.equal(f.s.deletes, 0);
      await other.evaluate(key => localStorage.removeItem(key), KEY);
      await drain(f.p); assert.equal(f.s.exchanges, holdGet === 1 ? 0 : 1);
    });
  }
  await test('held exchange storage event retains mutation ownership until settlement', { exchangeEntered: barrier(), exchangeGate: barrier() }, async f => {
    f.s.releases.push(f.s.exchangeGate.resolve);
    await f.open(); await bounded(f.s.exchangeEntered.promise);
    const other = await writer(f); await suppressFrom(other, f.p);
    await retainedAttempts(f.p); await drain(f.p);
    assert.equal(f.s.exchanges, 1, 'Storage invalidation must not release physical mutation ownership');
    assert.equal(f.s.local, 0);
    assert.equal(await f.p.evaluate(key => localStorage.getItem(key), KEY), 'signed-out', 'Blocked Continue must not clear suppression');
    f.s.exchangeGate.resolve(); await consumed(f.p, '/api/v1/session/access', 1);
    await fallback(f.p); assert.equal(f.s.gets, 1); assert.equal(f.s.deletes, 0);
    // The stale owner's finally must release its own lock, allowing a fresh
    // deliberate attempt after settlement despite its invalid UI generation.
    await button(f.p, 'Continue with Cloudflare').click(); await app(f.p).waitFor();
    assert.equal(f.s.exchanges, 2); assert.equal(f.s.gets, 2);
  });
  await test('suppressed reload preserves marker without attempting exchange', { seeded: true, identity: 401 }, async f => {
    for (const gets of [1, 2]) {
      if (gets === 1) await f.open(); else await f.p.reload();
      await fallback(f.p); await drain(f.p);
      assert.equal(await f.p.evaluate(key => localStorage.getItem(key), KEY), 'signed-out');
      assert.equal(f.s.gets, gets);
      assert.equal(f.s.log.filter(x => x === 'GET /session').length, gets);
      assert.equal(f.s.exchanges, 0); assert.equal(f.s.deletes, 0); assert.equal(f.s.local, 0);
      assert.deepEqual(f.s.log.filter(x => !x.startsWith('GET ')), []);
    }
  });
  await test('suppressed startup and reload reject a late valid cookie', { seeded: true, initial: 'valid', identity: 'valid' }, async f => {
    for (const gets of [1, 2]) {
      if (gets === 1) await f.open(); else await f.p.reload();
      await fallback(f.p); await drain(f.p);
      assert.equal(await f.p.evaluate(key => localStorage.getItem(key), KEY), 'signed-out');
      assert.equal(f.s.gets, gets);
      assert.equal(f.s.log.filter(x => x === 'GET /session').length, gets);
      assert.equal(f.s.exchanges, 0); assert.equal(f.s.deletes, 0); assert.equal(f.s.local, 0);
      assert.deepEqual(f.s.log.filter(x => !x.startsWith('GET ')), []);
    }
  });
}
try {
  assert.ok(process.argv[2] && process.env.PLAYWRIGHT_MODULE, 'Usage: PLAYWRIGHT_MODULE=<cached module> node tests/access-sso-bootstrap-browser.mjs <built-ui-directory> [name-substring]');
  const root = await fs.realpath(path.resolve(process.argv[2]));
  assert.ok((await fs.stat(path.join(root, 'index.html'))).isFile());
  const inside = file => { const relative = path.relative(root, file); return !path.isAbsolute(relative) && relative !== '..' && !relative.startsWith('..' + path.sep); };
  server = http.createServer(async (req, res) => {
    try {
      const pathname = decodeURIComponent(new URL(req.url, 'http://localhost').pathname);
      if (!['GET', 'HEAD'].includes(req.method) || pathname.startsWith('/api/')) { res.writeHead(405); res.end(); return; }
      if (pathname === '/fixture-writer.html') { res.writeHead(200, { 'Content-Type': 'text/html' }); res.end('<!doctype html><title>Storage writer</title>'); return; }
      let file = path.resolve(root, '.' + pathname);
      if (!inside(file)) { res.writeHead(403); res.end(); return; }
      const stat = await fs.stat(file).catch(e => { if (['ENOENT', 'ENOTDIR'].includes(e.code)) return null; throw e; });
      if (!stat?.isFile()) {
        if (path.extname(pathname)) { res.writeHead(404); res.end(); return; }
        file = path.join(root, 'index.html');
      }
      file = await fs.realpath(file);
      if (!inside(file)) { res.writeHead(403); res.end(); return; }
      const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.png': 'image/png', '.woff2': 'font/woff2', '.ico': 'image/x-icon' };
      res.writeHead(200, { 'Content-Type': types[path.extname(file)] || 'application/octet-stream', 'Cache-Control': 'no-store' });
      res.end(req.method === 'HEAD' ? undefined : await fs.readFile(file));
    } catch { res.writeHead(500); res.end(); }
  });
  await bounded(new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); }));
  origin = `http://127.0.0.1:${server.address().port}`;
  const { chromium } = require(process.env.PLAYWRIGHT_MODULE);
  browser = await chromium.launch({ headless: true, ...(process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH ? { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH } : {}) });
  await run(); assert.ok(checks.length, 'Filter selected no tests');
} catch (error) { checks.push({ name: 'harness', pass: false }); console.error(error.stack); }
finally {
  try { if (browser) await bounded(browser.close(), 'browser cleanup'); }
  catch (error) { checks.push({ name: 'browser cleanup', pass: false }); console.error(error.stack); }
  if (server?.listening) { server.closeAllConnections(); await bounded(new Promise(resolve => server.close(resolve))); }
  console.log(JSON.stringify({ label: 'canonical built UI; mocked HTTP; no backend certification', checks }));
  if (!checks.length || checks.some(c => !c.pass)) process.exitCode = 1;
}
