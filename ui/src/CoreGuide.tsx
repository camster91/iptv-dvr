import {useCallback, useEffect, useRef, useState} from 'react';
import ChannelListings from './ChannelListings';
import {identifier, object, text, type Api, type Dict, type Mutate} from './core';
import GuideFeedUpdate from './GuideFeedUpdate';
import GuideGrid from './GuideGrid';
import GuideList from './GuideList';
import {dayChoices, slotStart, SPAN} from './guideTimes';
import {useFavorites} from './useFavorites';
import './guide.css';

type Scope = 'with' | 'favorites' | 'all';
const day = new Intl.DateTimeFormat(undefined, {weekday: 'long', month: 'long', day: 'numeric'});
const clock = new Intl.DateTimeFormat(undefined, {hour: 'numeric', minute: '2-digit'});
const remembered = (key: string) => { try { return localStorage.getItem(key); } catch { return null; } };
const remember = (key: string, value: string) => { try { localStorage.setItem(key, value); } catch { /* private window */ } };

export default function CoreGuide({api, mutate, go, active, url, onChanged}: {api: Api; mutate: Mutate; go: (url: string) => void; active: boolean; url: string; onChanged: () => void}) {
  const [typed, setTyped] = useState(''), [search, setSearch] = useState('');
  const [scope, setScope] = useState<Scope>(() => { const saved = remembered('dvr-guide-channels'); return saved === 'favorites' || saved === 'all' ? saved : 'with'; });
  const [grid, setGrid] = useState(() => (remembered('dvr-guide-view') ?? (matchMedia('(min-width: 900px)').matches ? 'grid' : 'list')) === 'grid');
  const [now, setNow] = useState(Date.now), [from, setFrom] = useState(() => slotStart(Date.now()));
  const [channels, setChannels] = useState<Dict[]>([]), [state, setState] = useState<'loading' | 'ready' | 'error'>('loading');
  const [cursors, setCursors] = useState<string[]>([]), [next, setNext] = useState<string | null>(null), [revision, setRevision] = useState(0);
  const [notice, setNotice] = useState(''), opening = useRef(false), top = useRef<HTMLElement>(null);
  const restart = useCallback(() => { setCursors([]); setRevision(n => n + 1); }, []);
  const favorites = useFavorites(api, useCallback(() => { if (scope === 'favorites') restart(); }, [scope, restart]));
  const cursor = cursors.at(-1);

  useEffect(() => {
    if (!active) return;
    const tick = () => { const time = Date.now(); setNow(time); setFrom(shown => Math.max(shown, slotStart(time))); };
    tick();
    const timer = setInterval(tick, 30_000);
    return () => clearInterval(timer);
  }, [active]);
  useEffect(() => {
    if (typed.trim() === search) return;
    const timer = setTimeout(() => { setSearch(typed.trim()); setCursors([]); }, 300);
    return () => clearTimeout(timer);
  }, [typed, search]);
  useEffect(() => {
    if (!active) return;
    const stop = new AbortController();
    setState('loading');
    const params = new URLSearchParams({search, fromUtcMs: String(from), toUtcMs: String(from + SPAN), perChannel: grid ? '12' : '3', scope: scope === 'favorites' ? 'favorites' : 'all'});
    // A favourite stays in its list also when nothing is listed for it at this time.
    if (scope !== 'with') params.set('listings', 'all');
    if (cursor) params.set('cursor', cursor);
    void api('/guide/channels?' + params, {signal: stop.signal}).then(value => {
      const page = object(value);
      if (!Array.isArray(page.items)) throw Error('invalid-guide');
      setChannels(page.items.map(object).filter(channel => identifier(channel.id)));
      setNext(typeof page.nextCursor === 'string' ? page.nextCursor : null); setState('ready');
    }).catch(() => { if (!stop.signal.aborted) setState('error'); });
    return () => stop.abort();
  }, [api, active, search, from, grid, scope, cursor, revision]);
  useEffect(() => {
    if (!active || state !== 'ready') return;
    const id = new URL(url, location.origin).searchParams.get('focusAiring');
    if (identifier(id)) document.getElementById('guide-airing-' + id)?.focus();
  }, [active, state, url]);

  const openAiring = (id: string) => go('/find?' + new URLSearchParams({group: id, airing: id, fromGuide: '1'}));
  const open = async (show: Dict, channel: Dict) => {
    if (show.timeBlock !== true) { openAiring(text(show.id)); return; }
    // A channel without listings shows two-hour blocks. Picking one makes it a real entry that can be recorded.
    if (opening.current) return;
    opening.current = true; setNotice('Getting this time ready…');
    try {
      const id = object(await api(`/channels/${encodeURIComponent(text(channel.directFeedId))}/time-blocks`, {method: 'POST', body: JSON.stringify({startUtcMs: show.startUtcMs})})).airingId;
      if (!identifier(id)) throw Error('invalid-time-block');
      setNotice(''); openAiring(id);
    } catch (error) {
      setNotice(error instanceof Error && error.message === 'channel-has-listings' ? 'This channel has listings now.' : 'This time could not be opened. Try again.');
      restart();
    } finally { opening.current = false; }
  };
  const openChannel = (channel: Dict) => go('/guide?' + new URLSearchParams({channel: text(channel.id), name: text(channel.name)}));
  const chooseTime = (value: number) => { setFrom(Math.max(slotStart(Date.now()), value)); setCursors([]); };
  const turn = (pages: string[]) => { setCursors(pages); top.current?.scrollIntoView({block: 'start'}); };
  const choices = dayChoices(now), chosen = choices.find(choice => choice.from === from)?.id ?? 'other';
  const one = active ? new URL(url, location.origin).searchParams : null, oneChannel = one?.get('channel');
  if (identifier(oneChannel)) return <ChannelListings key={oneChannel} api={api} mutate={mutate} id={oneChannel} name={one?.get('name') ?? ''} back={() => go('/guide')} open={show => openAiring(text(show.id))} onChanged={onChanged}/>;

  return <section className="core-guide" hidden={!active} ref={top}>
    <h1>TV guide</h1>
    <div className="guide-toolbar">
      <input type="search" aria-label="Find a channel" placeholder="Find a channel" maxLength={120} value={typed} onChange={event => setTyped(event.target.value)}/>
      <select aria-label="Channels to show" value={scope} onChange={event => { const value = event.target.value as Scope; setScope(value); remember('dvr-guide-channels', value); setCursors([]); }}>
        <option value="with">Channels with listings</option><option value="favorites">Favourites</option><option value="all">All channels</option></select>
      <select aria-label="Day" value={chosen} onChange={event => chooseTime(choices.find(choice => choice.id === event.target.value)?.from ?? from)}>
        {choices.map(choice => <option key={choice.id} value={choice.id}>{choice.label}</option>)}
        {chosen === 'other' && <option value="other">{day.format(from)}</option>}</select>
      <div className="guide-scope" role="group" aria-label="Guide layout">{([['List', false], ['Grid', true]] as const).map(([label, value]) =>
        <button type="button" key={label} aria-pressed={grid === value} onClick={() => { setGrid(value); remember('dvr-guide-view', value ? 'grid' : 'list'); }}>{label}</button>)}</div>
    </div>
    <div className="guide-hours">
      <button type="button" disabled={from <= slotStart(now)} onClick={() => chooseTime(from - SPAN / 2)}>← Earlier</button>
      <strong>{day.format(from)} · {clock.format(from)}</strong>
      <button type="button" onClick={() => chooseTime(from + SPAN / 2)}>Later →</button>
    </div>
    <p className="guide-feedback" role="status">{notice || favorites.message}</p>
    {state === 'error' && <p role="alert">The guide could not load. <button type="button" onClick={restart}>Try again</button></p>}
    {state === 'loading' && !channels.length && <p role="status">Loading guide…</p>}
    {state === 'ready' && !channels.length && <div className="core-empty">{search ? <p>No channel is called “{search}”. <button type="button" onClick={() => go('/find?' + new URLSearchParams({search}))}>Search for a show instead</button></p>
      : scope === 'favorites' ? <p>No favourites yet. In the list, choose the star next to a channel.</p>
        : <p>The guide is empty at this time. Is your TV provider added? <button type="button" onClick={() => go('/settings')}>Open settings</button></p>}</div>}
    {state !== 'error' && channels.length > 0 && <div aria-busy={state === 'loading'}>{grid
      ? <GuideGrid channels={channels} from={from} now={now} open={(show, channel) => void open(show, channel)} openChannel={openChannel}/>
      : <GuideList channels={channels} now={now} open={(show, channel) => void open(show, channel)} openChannel={openChannel} isFavorite={favorites.isFavorite} toggleFavorite={channel => void favorites.toggle(channel)}/>}</div>}
    {(cursor || next) && <nav className="core-actions" aria-label="Guide pages">
      <button type="button" disabled={!cursor} onClick={() => turn(cursors.slice(0, -1))}>Previous channels</button>
      <button type="button" disabled={!next} onClick={() => { if (next) turn([...cursors, next]); }}>Next channels</button></nav>}
    <GuideFeedUpdate api={api} active={active} onUpdated={restart} openSettings={() => go('/settings')}/>
  </section>;
}
