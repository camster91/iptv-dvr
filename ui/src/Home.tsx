import {useEffect, useState} from 'react';
import {Warnings} from './Care';
import {BookedMark} from './RecordButton';
import SetupChecklist from './SetupChecklist';
import {identifier, object, text, type Api, type Dict} from './core';

// Provider labels look like "US: abc 7 (WZVN) Fort Myers (A)" or "US (S)"; show the useful part.
export function cleanChannel(name: string) {
  const cleaned = name.replace(/\((?:[A-Z0-9]{1,2}|HD|FHD|SD|UHD|4K)\)/g, ' ')
    .replace(/^\s*(?:USA?|CA|UK)\b\s*[:|\-]?\s*/i, '').replace(/\s{2,}/g, ' ').trim();
  return cleaned || name.replace(/\([^)]*\)/g, '').trim() || name;
}

function when(ms: unknown) {
  const value = Number(ms);
  return Number.isFinite(value) && value > 0
    ? new Intl.DateTimeFormat(undefined, {weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit'}).format(value) : '';
}

export function ChannelMark({name}: {name: string}) {
  const initials = cleanChannel(name).replace(/[^\p{L}\p{N}\s]/gu, ' ').trim().split(/\s+/).slice(0, 2).map(word => Array.from(word)[0]).join('').toUpperCase();
  return <span className="my-channel-mark" aria-hidden="true">{initials || 'TV'}</span>;
}

type Card = {id: string; title: string; channel: string; detail: string; airing?: string};

function Cards({title, more, items, open}: {title: string; more?: {label: string; go: () => void}; items: Card[]; open: (item: Card) => void}) {
  return <section><header className="my-section-heading"><h2>{title}</h2>{more && <button type="button" onClick={more.go}>{more.label}</button>}</header>
    <div className="my-card-rail">{items.map(item => <button type="button" key={item.id} onClick={() => open(item)}>
      <ChannelMark name={item.channel || item.title}/><strong>{item.title}</strong><span>{item.detail}</span>{item.airing && <BookedMark airing={item.airing}/>}
    </button>)}</div></section>;
}

/** What needs you, what is recording, what comes next and what is new. */
export default function Home({api, go}: {api: Api; go: (path: string) => void}) {
  const [live, setLive] = useState<Card[]>([]), [recordings, setRecordings] = useState<Dict[]>([]), [jobs, setJobs] = useState<Dict[]>([]);
  const [state, setState] = useState<'loading' | 'ready' | 'partial'>('loading');
  useEffect(() => {
    const stop = new AbortController();
    const load = () => {
      const now = Date.now(), signal = stop.signal;
      void Promise.allSettled([
        api('/guide/channels?' + new URLSearchParams({fromUtcMs: String(now), toUtcMs: String(now + 3600000)}), {signal}),
        api('/recordings?limit=8', {signal}), api('/jobs?view=active&limit=20', {signal})
      ]).then(([guide, saved, active]) => {
        if (signal.aborted) return;
        const list = (result: PromiseSettledResult<unknown>) => {
          const items = result.status === 'fulfilled' ? object(result.value).items : null;
          return Array.isArray(items) ? items.map(object) : [];
        };
        setLive(list(guide).flatMap(channel => {
          const shows = Array.isArray(channel.programmes) ? channel.programmes.map(object) : [];
          const show = shows.find(item => item.timeBlock !== true && Number(item.startUtcMs) <= now && now < Number(item.endUtcMs) && identifier(item.id));
          return show ? [{id: text(show.id), airing: text(show.id), title: text(show.title), channel: text(channel.name), detail: cleanChannel(text(channel.name))}] : [];
        }).slice(0, 8));
        setRecordings(list(saved).filter(item => identifier(item.id)));
        setJobs(list(active).filter(item => identifier(item.id)));
        setState([guide, saved, active].some(result => result.status === 'rejected') ? 'partial' : 'ready');
      });
    };
    load();
    const timer = setInterval(() => { if (!document.hidden) load(); }, 60_000);
    return () => { stop.abort(); clearInterval(timer); };
  }, [api]);
  const booking = (item: Dict): Card => ({id: text(item.id), title: text(item.title), channel: text(item.channel_name),
    detail: [item.state === 'recording' ? '' : when(item.show_start_ms ?? item.start_ms), cleanChannel(text(item.channel_name))].filter(Boolean).join(' · ') || 'Recording'});
  const recording = jobs.filter(item => item.state === 'recording').map(booking), next = jobs.filter(item => item.state === 'scheduled').slice(0, 4).map(booking);
  const finished = recordings.filter(item => item.status !== 'growing' && item.status !== 'scheduled').slice(0, 4).map(item => ({id: text(item.id), title: text(item.title), channel: text(item.channel_name),
    detail: [text(item.episode_subtitle), when(item.started_ms)].filter(Boolean).join(' · ') || cleanChannel(text(item.channel_name))}));
  const airing = (id: string) => go('/find?' + new URLSearchParams({group: id, airing: id, fromGuide: '1', fromUtcMs: String(Date.now()), toUtcMs: String(Date.now() + 3600000)}));
  return <section className="my-home" aria-label="Home"><h1>Home</h1>
    <Warnings api={api}/>
    <SetupChecklist api={api} open={() => go('/settings')}/>
    {state === 'loading' && <p role="status">Loading your DVR…</p>}
    {state === 'partial' && <p role="status">Some items could not load. Reload the page to try again.</p>}
    {recording.length > 0 && <Cards title="Recording now" items={recording} open={() => go('/recordings')}/>}
    {next.length > 0 ? <Cards title="Up next" more={{label: 'All scheduled', go: () => go('/upcoming')}} items={next} open={() => go('/upcoming')}/>
      : state === 'ready' && <section><h2>Up next</h2><p>Nothing is booked. Find a show in the guide and choose Record, or Record series to get every episode.</p>
        <button type="button" className="primary" onClick={() => go('/guide')}>Open the guide</button></section>}
    {finished.length > 0 && <Cards title="Recently recorded" more={{label: 'All recordings', go: () => go('/recordings')}} items={finished} open={() => go('/recordings')}/>}
    {live.length > 0 && <Cards title="On now" more={{label: 'Guide', go: () => go('/guide')}} items={live} open={item => airing(item.id)}/>}
  </section>;
}
