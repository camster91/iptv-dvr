import { useState } from 'react';
import { object, text } from './core';
import type { Api } from './core';

export default function SonarrShows({api, search}: {api: Api; search: (title: string) => void}) {
  const [items, setItems] = useState<{title: string; airings: number}[]>([]);
  const [status, setStatus] = useState('');
  const [busy, setBusy] = useState(false);
  const [count, setCount] = useState(10);
  async function load() {
    setBusy(true);
    setStatus('Checking the guide…');
    try {
      const data = object(await api('/integrations/sonarr/airings'));
      const rows = (Array.isArray(data.items) ? data.items : []).map(object)
        .map(row => ({ title: text(row.title), airings: Number(row.airings) }));
      setItems(rows);
      setStatus(data.configured !== true ? 'Sonarr has not been connected to this DVR.' :
        rows.length ? '' : 'None of your monitored Sonarr shows are in the current guide.');
    } catch { setStatus('Could not reach Sonarr. Close this list and reopen it to retry.'); setItems([]); }
    finally { setBusy(false); }
  }
  return <details className="find-recents" onToggle={e => {
    if (e.currentTarget.open && !busy && !items.length) void load();
  }}>
    <summary>Shows from Sonarr</summary>
    {status && <p role="status">{status}</p>}
    <div className="core-actions">{items.slice(0, count).map(item =>
      <button type="button" key={item.title} onClick={() => search(item.title)}>
        {item.title} · {item.airings} {item.airings === 1 ? 'airing' : 'airings'}
      </button>)}</div>
    {items.length > count && <button type="button" onClick={() => setCount(count + 10)}>Show more</button>}
  </details>;
}
