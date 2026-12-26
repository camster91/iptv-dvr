import { useMemo, useState } from 'react';
import type { ReactNode } from 'react';

type Channel = { id: string; name: string };
const PAGE_SIZE = 40;

export default function ChannelBrowser<T extends Channel>({ items, render }: {
  items: T[]; render: (channel: T) => ReactNode;
}) {
  const [query, setQuery] = useState('');
  const [page, setPage] = useState(0);
  const matches = useMemo(() => {
    const search = query.trim().toLocaleLowerCase();
    return search ? items.filter(item => item.name.toLocaleLowerCase().includes(search)) : items;
  }, [items, query]);
  const lastPage = Math.max(0, Math.ceil(matches.length / PAGE_SIZE) - 1);
  const currentPage = Math.min(page, lastPage);
  const start = currentPage * PAGE_SIZE;
  return <div>
    <label htmlFor="channel-search">Find a channel</label>
    <input id="channel-search" type="search" value={query} placeholder="Search channel names"
      onChange={event => { setQuery(event.target.value); setPage(0); }} />
    <p role="status">{matches.length ? `${start + 1}–${Math.min(start + PAGE_SIZE, matches.length)} of ${matches.length.toLocaleString()} channels` : 'No matching channels.'}</p>
    {matches.slice(start, start + PAGE_SIZE).map(channel => <div key={channel.id}>{render(channel)}</div>)}
    {lastPage > 0 && <nav aria-label="Channel pages">
      <button type="button" disabled={currentPage === 0} onClick={() => setPage(currentPage - 1)}>Previous channels</button>
      <button type="button" disabled={currentPage === lastPage} onClick={() => setPage(currentPage + 1)}>Next channels</button>
    </nav>}
  </div>;
}
