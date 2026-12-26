import {useEffect, useRef, useState} from 'react';
import {object, rows, type Api, type Dict} from './core';

type Page = {items: Dict[]; nextCursor: string | null; catalogueVersion: string};
const empty: Page = {items: [], nextCursor: null, catalogueVersion: ''};

function page(value: unknown): Page {
  const x = object(value);
  if (typeof x.catalogueVersion !== 'string' || !x.catalogueVersion || !(x.nextCursor === null || typeof x.nextCursor === 'string')) throw Error('invalid-page');
  return {items: rows(value), nextCursor: x.nextCursor, catalogueVersion: x.catalogueVersion};
}

/** One list from the guide search, with a “More results” page at a time. */
export function usePage(api: Api, path: string | null) {
  const [data, setData] = useState<Page>(empty), [error, setError] = useState(''), [loading, setLoading] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const generation = useRef(0), busy = useRef(false), latest = useRef({path, data});
  const loadedPath = useRef<string | null>(null);
  latest.current = {path, data};
  useEffect(() => {
    const seq = ++generation.current, controller = new AbortController();
    busy.current = false; setData(empty); setError(''); setLoading(!!path);
    if (path) void api(path, {signal: controller.signal}).then(page).then(value => {
      if (seq === generation.current) { loadedPath.current = path; setData(value); }
    }).catch(() => { if (seq === generation.current) setError('This could not load.'); })
      .finally(() => { if (seq === generation.current) setLoading(false); });
    return () => { ++generation.current; controller.abort(); };
  }, [api, path, attempt]);
  const more = async () => {
    const current = latest.current, seq = generation.current;
    if (busy.current || !current.path || !current.data.nextCursor) return;
    busy.current = true; setLoading(true); setError('');
    try {
      const next = page(await api(`${current.path}${current.path.includes('?') ? '&' : '?'}cursor=${encodeURIComponent(current.data.nextCursor)}`));
      if (seq !== generation.current) return;
      if (next.catalogueVersion !== current.data.catalogueVersion) throw Error('snapshot-changed');
      setData(previous => ({...next, items: [...previous.items, ...next.items.filter(item => !previous.items.some(old => old.id === item.id))]}));
    } catch { if (seq === generation.current) setError('The guide changed meanwhile, or this could not load.'); }
    finally { if (seq === generation.current) { busy.current = false; setLoading(false); } }
  };
  return {data: loadedPath.current === path ? data : empty, error, loading, more, retry: () => setAttempt(value => value + 1)};
}
type Source = ReturnType<typeof usePage>;

export function PageState({source}: {source: Source}) {
  return <>{source.loading && <p role="status">Loading…</p>}
    {source.error && <div className="find-feedback"><p role="alert">{source.error}</p><button type="button" onClick={source.retry}>Try again</button></div>}</>;
}

export function MoreResults({source}: {source: Source}) {
  return source.data.nextCursor ? <button type="button" disabled={source.loading} onClick={() => void source.more()}>More results</button> : null;
}
