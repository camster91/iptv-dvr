import { useLayoutEffect, useRef, useState } from 'react';
import type { Api, Mutate } from './core';
import { object } from './core';

type Credential = { id: string; name: string; scope: 'read'; createdMs: number; revokedMs: number | null };
const canonicalId = (value: unknown): value is string => typeof value === 'string' && /^[0-9a-f]{32}$/.test(value);
const validName = (value: unknown): value is string => typeof value === 'string' && value.length > 0 && value.length <= 100 && value === value.trim() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const timestamp = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= -62135596800000 && value <= 253402300799999;
function metadata(value: unknown, actor: string): Credential[] {
  const items = object(value).items;
  if (!Array.isArray(items) || items.length > 32) throw Error('invalid-list');
  const seen = new Set<string>();
  return items.map(item => {
    const row = object(item);
    if (!canonicalId(row.id) || seen.has(row.id) || !validName(row.name) || row.scope !== 'read' ||
        row.actorUserId !== actor || !Number.isSafeInteger(row.actorAuthVersion) || Number(row.actorAuthVersion) < 1 ||
        !timestamp(row.createdMs) || !(row.revokedMs === null || timestamp(row.revokedMs))) throw Error('invalid-list');
    seen.add(row.id);
    return { id: row.id, name: row.name, scope: 'read', createdMs: row.createdMs, revokedMs: row.revokedMs };
  });
}

const secureOnly = 'Keys can only be made or cancelled when you open the DVR at an https address, such as one from Tailscale or Cloudflare. This page is open at a plain one, so there is nothing to do here.';

export default function ApiCredentials({ api, mutate, actor }: { api: Api; mutate: Mutate; actor: string }) {
  const [items, setItems] = useState<Credential[] | null>(null);
  const [name, setName] = useState('');
  const [token, setToken] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [uncertain, setUncertain] = useState(false);
  const live = useRef(false), pending = useRef(false), epoch = useRef(0), generation = useRef(0);
  const field = useRef<HTMLInputElement | null>(null);
  const retainedToken = useRef(false), needsCheck = useRef(false);
  const callbacks = useRef({ api, mutate, actor });
  callbacks.current = { api, mutate, actor };
  const renderedEpoch = epoch.current;

  const clearToken = () => {
    if (field.current) field.current.value = '';
    retainedToken.current = false;
    setToken(null);
  };
  const current = (ticket: number) => live.current && generation.current === ticket;
  const readList = async (ticket: number): Promise<Credential[] | null> => {
    try {
      const rows = metadata(await callbacks.current.api('/api-credentials'), callbacks.current.actor);
      if (!current(ticket)) return null;
      setItems(rows);
      return rows;
    } catch (failure) {
      if (current(ticket)) {
        setItems(null);
        setError(object(object(failure).problem).code === 'api-credential-https-required'
          ? secureOnly : 'Could not reload access keys. Reload this list before making another change.');
      }
      return null;
    }
  };
  // Invalidate callbacks retained from earlier renders, including after an operation settles.
  const begin = (): number | null => {
    if (!live.current || pending.current || renderedEpoch !== epoch.current) return null;
    pending.current = true;
    ++epoch.current;
    setBusy(true);
    return generation.current;
  };
  const finish = (ticket: number) => {
    if (!current(ticket)) return;
    pending.current = false;
    ++epoch.current;
    setBusy(false);
  };

  useLayoutEffect(() => {
    live.current = true;
    const ticket = ++generation.current;
    pending.current = true;
    ++epoch.current;
    setBusy(true);
    void readList(ticket).finally(() => finish(ticket));
    return () => {
      live.current = false;
      ++generation.current;
      ++epoch.current;
      pending.current = false;
      if (field.current) field.current.value = '';
      retainedToken.current = false;
      setToken(null);
    };
  }, [api, actor]);

  const reload = async () => {
    const ticket = begin();
    if (ticket === null) return;
    setError('');
    try {
      if (await readList(ticket)) {
        needsCheck.current = false;
        setUncertain(false);
      }
    } finally { finish(ticket); }
  };
  const create = async () => {
    const requestedName = name;
    if (!items || retainedToken.current || needsCheck.current || !validName(requestedName) || requestedName.length > 80) return;
    const ticket = begin();
    if (ticket === null) return;
    setError('');
    // Every unconfirmed POST outcome requires an explicit inventory check before another create.
    needsCheck.current = true;
    try {
      const result = object(await callbacks.current.mutate('/api-credentials', { name: requestedName }));
      if (!current(ticket)) return;
      if (!canonicalId(result.id) || result.name !== requestedName || result.scope !== 'read' ||
          result.actorUserId !== callbacks.current.actor || !Number.isSafeInteger(result.actorAuthVersion) || Number(result.actorAuthVersion) < 1 ||
          typeof result.token !== 'string' || !new RegExp('^' + result.id + '\\.[0-9a-f]{64}$').test(result.token)) throw Error('invalid-create');
      retainedToken.current = true;
      setToken(result.token);
      setName('');
      const rows = await readList(ticket);
      if (rows) needsCheck.current = false;
    } catch {
      if (current(ticket)) {
        setUncertain(true);
        setError('The key may or may not have been created. Reload the list and check. If it is there, cancel it and make a new one.');
      }
    } finally { finish(ticket); }
  };
  const revoke = async (id: string) => {
    if (!items || retainedToken.current || needsCheck.current || !items.some(item => item.id === id && item.revokedMs === null)) return;
    const ticket = begin();
    if (ticket === null) return;
    try {
      if (!window.confirm('Cancel this access key? Programs using it will lose access.')) return;
      setError('');
      needsCheck.current = true;
      let acknowledged = false;
      try {
        await callbacks.current.mutate(`/api-credentials/${id}/revoke`, undefined, 'POST');
        acknowledged = true;
      } catch { /* Read back without retrying the mutation. */ }
      if (!current(ticket)) return;
      const rows = await readList(ticket);
      if (!current(ticket)) return;
      if (rows?.some(item => item.id === id && item.revokedMs !== null)) {
        needsCheck.current = false;
      } else {
        setUncertain(true);
        setError(acknowledged
          ? 'The key may or may not be cancelled. Reload the list and check.'
          : 'The key may or may not be cancelled. Reload the list and check.');
      }
    } finally { finish(ticket); }
  };

  return <section className="panel" aria-labelledby="api-credentials-heading" aria-busy={busy}>
    <h2 id="api-credentials-heading">Access keys</h2>
    <p>Lets another program on this PC see the DVR’s status, settings and recordings. Keys cannot change settings or control recordings.</p>
    {error && <p role="alert">{error}</p>}
    {error !== secureOnly && <><button type="button" disabled={busy} onClick={() => void reload()}>Reload access keys</button>
    {items === null ? <p>{busy ? 'Loading access keys…' : 'The access keys could not load.'}</p> : <div className="core-list">
      {items.length === 0 && <p>No access keys.</p>}
      {items.map(item => <article key={item.id}>
        <h3>{item.name}</h3>
        <p>Read-only · Created {new Date(item.createdMs).toLocaleString()}</p>
        <p>{item.revokedMs === null ? 'Active' : `Cancelled ${new Date(item.revokedMs).toLocaleString()}`}</p>
        {item.revokedMs === null && <button type="button" disabled={busy || token !== null || uncertain || needsCheck.current}
          onClick={() => void revoke(item.id)}>Cancel key</button>}
      </article>)}
    </div>}
    <form onSubmit={event => { event.preventDefault(); void create(); }}>
      <label htmlFor="api-credential-name">Name</label>
      <input id="api-credential-name" type="text" autoComplete="off" maxLength={80} value={name}
        disabled={busy || token !== null || uncertain || items === null || needsCheck.current}
        onChange={event => setName(event.target.value)} />
      <button type="submit" disabled={busy || token !== null || uncertain || items === null || needsCheck.current || !validName(name) || name.length > 80}>Create access key</button>
    </form></>}
    {token !== null && <div>
      <p>This key is shown only once. Copy it into the other program before you choose Done.</p>
      <label htmlFor="api-credential-token">Access key</label>
      <input id="api-credential-token" type="text" readOnly autoComplete="off" spellCheck={false}
        ref={node => {
          field.current = node;
          // Set only the live DOM property: never serialize the secret into an attribute or defaultValue.
          if (node) node.value = token;
        }} />
      <button type="button" onClick={() => {
        if (!live.current || renderedEpoch !== epoch.current) return;
        ++epoch.current;
        clearToken();
      }}>Done</button>
    </div>}
  </section>;
}
