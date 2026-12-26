import {useCallback, useEffect, useState} from 'react';
import {object, text, type Api, type Dict, type Mutate} from './core';
import {size} from './ScheduleOutlook';

// Watched recordings that are already in Plex. Nothing is removed unless you
// press Delete on that recording and confirm. Only the DVR's copy is removed.
export default function CleanupReview({api, mutate, onDeleted}: {api: Api; mutate: Mutate; onDeleted: () => void}) {
  const [items, setItems] = useState<Dict[]>([]);
  const [total, setTotal] = useState(0);
  const [busy, setBusy] = useState(''), [message, setMessage] = useState('');
  const load = useCallback((signal?: AbortSignal) => api('/cleanup/candidates', {signal}).then(value => {
    const data = object(value);
    setItems(Array.isArray(data.items) ? data.items.map(object) : []);
    setTotal(Number(data.totalBytes) || 0);
  }).catch(() => { /* the list is optional; the rest of the page still works */ }), [api]);
  useEffect(() => { const stop = new AbortController(); void load(stop.signal); return () => stop.abort(); }, [load]);
  if (!items.length && !message) return null;
  const remove = async (item: Dict) => {
    const title = text(item.title);
    if (!confirm(`Delete the DVR copy of “${title}”?\n\nYou’ve watched it and it’s in Plex. The Plex copy stays.${item.adsRemoved === true ? '\n\nThe Plex copy has the ads cut out automatically. This is the only full copy, so check the Plex one plays well first.' : ''}`)) return;
    setBusy(text(item.id)); setMessage('');
    try { await mutate(`/cleanup/candidates/${encodeURIComponent(text(item.id))}/delete`); setMessage(`Deleted the DVR copy of ${title}.`); onDeleted(); }
    catch { setMessage(`${title} wasn’t deleted. It may have changed — the list is refreshed.`); }
    finally { setBusy(''); await load(); }
  };
  return <details className="my-cleanup">
    <summary>{items.length} watched recording{items.length === 1 ? '' : 's'} already in Plex · {size(total)} could be freed</summary>
    <p>These are in your Plex library and you’ve watched them there. Delete the DVR copy one at a time if you don’t need it here. Plex keeps its copy.</p>
    {message && <p role="status">{message}</p>}
    <ul>{items.map(item => <li key={text(item.id)}>
      <strong>{text(item.title)}</strong> · {size(item.bytes)}{item.adsRemoved === true ? ' · ads cut out in Plex' : ''}{' '}
      <button type="button" disabled={busy !== ''} onClick={() => void remove(item)}>Delete DVR copy</button>
    </li>)}</ul>
  </details>;
}
