import {useCallback, useEffect, useState} from 'react';
import {object, text, type Api, type Dict, type Mutate} from './core';
import {cleanChannel} from './Home';
import GuideMatches from './GuideMatches';
import PlexChannelList, {ScanNote, usePlexList} from './PlexChannelList';

type Feed = {id: string; name: string; rank: number; pinned: boolean; enabled: boolean; version: number;
  recordings: number; drops: number; hours: number; lastUsedMs: number | null; score: number; retest: string; retestedMs: number | null;
  quality: string; test: string; testProblem: string; testedMs: number | null};
type Station = {guideId: string; name: string; source: string; preferenceVersion: number; feeds: Feed[]};
type Group = {key: string; name: string; providers: number; stations: Station[]};

const day = new Intl.DateTimeFormat(undefined, {month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit'});
const when = (ms: unknown) => typeof ms === 'number' && ms > 0 ? day.format(ms) : '';

function readGroups(value: unknown): Group[] {
  const groups = object(value).groups;
  if (!Array.isArray(groups)) return [];
  return groups.map(object).map(g => ({
    key: text(g.key), name: text(g.name), providers: Number(g.providers) || 1,
    stations: (Array.isArray(g.stations) ? g.stations : []).map(object).map(s => ({
      guideId: text(s.guideId), name: text(s.name), source: text(s.source), preferenceVersion: Number(s.preferenceVersion) || 0,
      feeds: (Array.isArray(s.feeds) ? s.feeds : []).map(object).map(f => ({
        id: text(f.id), name: text(f.name), rank: Number(f.rank), pinned: f.pinned === true, enabled: f.enabled === true,
        version: Number(f.version), recordings: Number(f.recordings) || 0, drops: Number(f.drops) || 0,
        hours: Number(f.hours) || 0, lastUsedMs: typeof f.lastUsedMs === 'number' ? f.lastUsedMs : null, score: Number(f.score) || 0,
        retest: text(f.retest), retestedMs: typeof f.retestedMs === 'number' ? f.retestedMs : null,
        quality: text(f.quality), test: text(f.test), testProblem: text(f.testProblem), testedMs: typeof f.testedMs === 'number' ? f.testedMs : null
      }))
    }))
  }));
}

const FAULTS: Record<string, string> = {
  'not-opening': 'it didn’t open', 'unavailable-card': 'it only showed an “unavailable” screen', 'no-picture': 'there was no picture',
  frozen: 'the picture was frozen', 'no-sound': 'there was no sound', buffering: 'it kept stopping to load',
};

const problem = (error: unknown) => {
  const code = error instanceof Error ? error.message : '';
  if (code === 'master-changed') return 'Something changed while you were looking. The list is refreshed — try again.';
  if (code === 'plex-channel-has-no-guide') return 'This station has no TV guide, so Plex can’t show it.';
  if (code === 'master-feed-unverified') return 'This copy can’t be the main one: the provider lists it under a different station.';
  if (code === 'channel-version-changed' || code === 'channel-source-changed') return 'This copy changed while you were looking. The list is refreshed — try again.';
  if (/review|intent|future|recording-source/.test(code)) return 'This copy is booked for an upcoming recording. Change that recording first.';
  return 'That didn’t work. Try again in a moment.';
};

function History({api, feed}: {api: Api; feed: string}) {
  const [items, setItems] = useState<Dict[] | null>(null);
  useEffect(() => {
    const stop = new AbortController();
    void api(`/channels/${encodeURIComponent(feed)}/feed-history`, {signal: stop.signal})
      .then(value => { const list = object(value).items; setItems(Array.isArray(list) ? list.map(object) : []); })
      .catch(() => { if (!stop.signal.aborted) setItems([]); });
    return () => stop.abort();
  }, [api, feed]);
  if (items === null) return <p role="status">Loading…</p>;
  if (!items.length) return <p>No recordings have used this copy yet.</p>;
  return <ol className="my-feed-history">{items.map((item, i) => {
    const minutes = Math.round(Number(item.playable_seconds) / 60);
    return <li key={i}><span>{when(item.observed_ms)}</span> <strong>{text(item.title) || 'Recording'}</strong>{' '}
      <span>{item.source_error ? `cut out after ${minutes} min` : `${minutes} min recorded`}</span></li>;
  })}</ol>;
}

export default function ChannelsPage({api, mutate}: {api: Api; mutate: Mutate}) {
  const [search, setSearch] = useState('');
  const [groups, setGroups] = useState<Group[] | null>(null);
  const [message, setMessage] = useState('');
  const [busy, setBusy] = useState('');
  const [open, setOpen] = useState('');
  const plex = usePlexList(api, mutate);
  const load = useCallback((term: string, signal?: AbortSignal) =>
    api('/stations?' + new URLSearchParams({search: term}), {signal})
      .then(value => setGroups(readGroups(value)))
      .catch(() => { if (!signal?.aborted) { setGroups([]); setMessage('Channels could not load. Try again in a moment.'); } }), [api]);
  useEffect(() => {
    const stop = new AbortController();
    const timer = setTimeout(() => void load(search.trim(), stop.signal), 250);
    return () => { clearTimeout(timer); stop.abort(); };
  }, [load, search]);
  const act = async (id: string, run: () => Promise<unknown>, done: string) => {
    setBusy(id); setMessage('');
    try { await run(); setMessage(done); }
    catch (error) { setMessage(problem(error)); }
    finally { setBusy(''); await load(search.trim()); }
  };
  const makeMain = (station: Station, feed: Feed, preferred: boolean) => act(feed.id, () =>
    mutate(`/channels/${encodeURIComponent(feed.id)}/master/preference`, {guideId: station.guideId,
      expectedChannelVersion: feed.version, expectedPreferenceVersion: station.preferenceVersion, preferred}, 'PUT'),
    preferred ? `${cleanChannel(feed.name)} is now the main copy.` : 'The DVR will pick the best copy by itself again.');
  const setUse = (feed: Feed, enabled: boolean) => act(feed.id, () =>
    mutate(`/channels/${encodeURIComponent(feed.id)}`, {enabled, expectedVersion: feed.version}, 'PATCH'),
    enabled ? `${cleanChannel(feed.name)} can be used again.` : `${cleanChannel(feed.name)} won’t be used.`);

  return <section className="my-channels" aria-label="Channels">
    <header className="my-section-heading"><h1>Channels</h1></header>
    <p>Each station can have several copies from your providers. The DVR uses the sharpest copy that works well (4K, then Full HD, then HD) and switches to the next one if it cuts out.</p>
    <PlexChannelList plex={plex} busy={busy} act={act}/>
    <ScanNote api={api} mutate={mutate}/>
    <GuideMatches api={api} mutate={mutate}/>
    <h2>Stations and their copies</h2>
    <label>Find a station <input type="search" value={search} onChange={event => setSearch(event.target.value)} placeholder="Station name"/></label>
    {!search && <p className="my-hint">Showing stations you’ve recorded from. Search to see any station.</p>}
    {message && <p role="status">{message}</p>}
    {groups === null && <p role="status">Loading channels…</p>}
    {groups?.length === 0 && <p>No stations found.</p>}
    {groups?.map(group => <article key={group.key} className="my-station-group">
      <h2>{cleanChannel(group.name)}</h2>
      {group.providers > 1 && <p className="my-hint">Available from {group.providers} providers. The DVR only switches between copies from the same provider.</p>}
      {group.stations.map(station => <section key={station.guideId} className="my-station">
        {group.providers > 1 && <h3>{station.source || 'Provider'}</h3>}
        {plex.report?.enabled && <div className="core-actions">{plex.listed(station.guideId)
          ? <><span className="my-badge">In Plex</span><button type="button" disabled={busy !== ''} onClick={() => void act(station.guideId, () => plex.pick(station.guideId, 'remove'), `${cleanChannel(station.name)} is no longer in the Plex list.`)}>Remove from Plex</button></>
          : <button type="button" disabled={busy !== ''} onClick={() => void act(station.guideId, () => plex.pick(station.guideId, 'add'), `${cleanChannel(station.name)} is in the Plex list.`)}>Add to Plex</button>}</div>}
        <ol className="my-copies">{station.feeds.map(feed => {
          const tried = feed.recordings > 0;
          return <li key={feed.id} className={feed.enabled ? '' : 'my-copy-off'}>
            <div className="my-copy-title">
              <strong>{feed.rank}. {cleanChannel(feed.name)}</strong>
              {feed.quality && <span className="my-badge">{feed.quality}</span>}
              {feed.pinned && <span className="my-badge">Main copy</span>}
              {!feed.enabled && <span className="my-badge">Not used</span>}
            </div>
            <p>{tried
              ? `Reliability ${feed.score}% · used for ${feed.recordings} recording${feed.recordings === 1 ? '' : 's'} (${feed.hours} h)` +
                (feed.drops ? ` · cut out ${feed.drops} time${feed.drops === 1 ? '' : 's'}` : '') +
                (feed.lastUsedMs ? ` · last used ${when(feed.lastUsedMs)}` : '')
              : 'Not used for a recording yet'}</p>
            {feed.testedMs && (feed.test === 'good' || feed.test === 'bad') && <p className="my-hint">Tested {when(feed.testedMs)}: {feed.test === 'good' ? 'works well' : FAULTS[feed.testProblem] ?? 'it didn’t work'}</p>}
            {!feed.testedMs && feed.retestedMs && feed.retest !== 'unknown' && <p className="my-hint">Checked overnight {when(feed.retestedMs)}: {feed.retest === 'alive' ? 'working again' : 'still not working'}</p>}
            <div className="core-actions">
              {feed.enabled && !feed.pinned && <button type="button" disabled={busy !== ''} onClick={() => void makeMain(station, feed, true)}>Make main</button>}
              {feed.pinned && <button type="button" disabled={busy !== ''} onClick={() => void makeMain(station, feed, false)}>Let the DVR choose</button>}
              {feed.enabled
                ? <button type="button" disabled={busy !== ''} onClick={() => void setUse(feed, false)}>Never use</button>
                : <button type="button" disabled={busy !== ''} onClick={() => void setUse(feed, true)}>Use again</button>}
              <button type="button" aria-expanded={open === feed.id} onClick={() => setOpen(open === feed.id ? '' : feed.id)}>
                {open === feed.id ? 'Hide history' : 'Last 10 recordings'}</button>
            </div>
            {open === feed.id && <History api={api} feed={feed.id}/>}
          </li>;
        })}</ol>
      </section>)}
    </article>)}
  </section>;
}
