import {object} from './core';

// Every call to the DVR goes through here.
let csrf = '';
export class ApiError extends Error { constructor(message:string, readonly uncertain=false, readonly status=0, readonly problem:unknown=null){super(message)} }
export async function challenge() {
  const r = await fetch('/api/v1/csrf', { credentials: 'same-origin' });
  if (!r.ok) throw new ApiError('csrf-challenge-failed', false, r.status);
  const token = object(await r.json()).csrfToken;
  if (typeof token !== 'string' || token.length < 32) throw new ApiError('invalid-csrf-challenge');
  csrf = token;
  return {
    accessAvailable: r.headers.get('DVR-Cloudflare-Sign-In') === 'available',
    cloudflareOnly: r.headers.get('DVR-Sign-In-Mode') === 'cloudflare-only'
  };
}
export async function api(path: string, options: RequestInit = {}) {
  if (!csrf) await challenge();
  const headers = new Headers(options.headers); if (options.body) headers.set('Content-Type', 'application/json');
  if ((options.method ?? 'GET') !== 'GET') headers.set('X-DVR-CSRF', csrf);
  let response:Response; try { response = await fetch('/api/v1' + path, { ...options, headers, credentials: 'same-origin' }); }
  catch { throw new ApiError('network-error', (options.method ?? 'GET') !== 'GET'); }
  if (response.status === 401) throw new ApiError('session-expired', false, 401);
  const body = response.status === 204 ? null : await response.json().catch(() => null);
  if (!response.ok) throw new ApiError(String(body?.code ?? `request-${response.status}`), response.status >= 500 && (options.method ?? 'GET') !== 'GET', response.status, body); return body;
}
export const mutate = (path: string, body?: unknown, method = 'POST') => api(path, { method, body: body === undefined ? undefined : JSON.stringify(body), headers: { 'Idempotency-Key': crypto.randomUUID() } });
