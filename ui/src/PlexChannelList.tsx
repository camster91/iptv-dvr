import {useCallback, useEffect, useState} from 'react';
import {object, text, type Api, type Mutate} from './core';
import {cleanChannel} from './Home';

type Item = {number: number; name: string; guideId: string; why: string; quality: string};
type Report = {enabled: boolean; limit: number; items: Item[]; removed: {guideId: string; name: string}[]};
type Scan = {state: string; finishedMs: number; copies: number; tested: number; good: number; bad: number; noWorkingCopy: string[]};

const GROUPS: [string, string][] = [['added', 'Added by you'], ['top-ca', 'Top Canadian stations'], ['top-us', 'Top American stations'],
  ['top-uk', 'Top British stations'], ['favourite', 'Your favourites'], ['recorded', 'Stations you’ve recorded'], ['watched', 'Most watched']];
const list = (value: unknown) => Array.isArray(value) ? value : [];
const day = (ms: number) => new Date(ms).toLocaleDateString(undefined, {weekday: 'long', month: 'short', day: 'numeric'});

/** What the weekly overnight check found, in a sentence or two. */
export function ScanNote({api, mutate}: {api: Api; mutate: Mutate}) {
  const [scan, setScan] = useState<Scan>(), [message, setMessage] = useState(''), [turn, setTurn] = useState(0);
  const running = scan?.state === 'running';
  useEffect(() => {
    const stop = new AbortController();
    const load = () => void api('/feed-scan', {signal: stop.signal}).then(value => {
      const r = object(value);
      setScan({state: text(r.state), finishedMs: Number(r.finishedMs) || 0, copies: Number(r.copies) || 0, tested: Number(r.tested) || 0,
        good: Number(r.good) || 0, bad: Number(r.bad) || 0, noWorkingCopy: list(r.noWorkingCopy).map(text)});
    }).catch(() => { if (!stop.signal.aborted) setMessage('The channel check result could not load.'); });
    load();
    const timer = running ? window.setInterval(load, 15000) : undefined;
    return () => { stop.abort(); window.clearInterval(timer); };
  }, [api, turn, running]);
  const start = async () => {
    try { await mutate('/feed-scan', {}); setMessage(''); setTurn(n => n + 1); }
    catch { setMessage('The check could not start. Try again in a moment.'); }
  };
  if (!scan) return message ? <p role="alert">{message}</p> : null;
  return <section className="my-scan" aria-label="Weekly channel check">
    <h2>Weekly channel check</h2>
    <p>Once a week, overnight, the DVR opens every copy of the main stations to see if the picture moves, the sound works and how sharp it really is. It waits whenever a recording or Plex needs the connection.</p>
    {running && <p role="status">Checking now: {scan.tested} of {scan.copies} copies done.</p>}
    {scan.state === 'done' && <p>Last check {day(scan.finishedMs)}: {scan.good} copies work, {scan.bad} {scan.bad === 1 ? 'doesn’t' : 'don’t'}.</p>}
    {scan.state === 'never' && <p>It hasn’t run yet.</p>}
    {scan.noWorkingCopy.length > 0 && <p>No working copy found for: {scan.noWorkingCopy.map(cleanChannel).join(', ')}.</p>}
    {!running && <button type="button" onClick={() => void start()}>Check now</button>}
    {message && <p role="alert">{message}</p>}
  </section>;
}

export type PlexList = {report: Report | null; failed: boolean; listed: (guideId: string) => boolean;
  pick: (guideId: string, choice: 'add' | 'remove' | 'auto') => Promise<void>};

export function usePlexList(api: Api, mutate: Mutate): PlexList {
  const [report, setReport] = useState<Report | null>(null), [failed, setFailed] = useState(false);
  const load = useCallback((signal?: AbortSignal) => api('/plex-channels', {signal}).then(value => {
    const r = object(value);
    setReport({enabled: r.enabled === true, limit: Number(r.limit) || 0,
      items: list(r.items).map(object).map(x => ({number: Number(x.number), name: text(x.name), guideId: text(x.guideId), why: text(x.why), quality: text(x.quality)})),
      removed: list(r.removed).map(object).map(x => ({guideId: text(x.guideId), name: text(x.name)}))});
    setFailed(false);
  }).catch(() => { if (!signal?.aborted) setFailed(true); }), [api]);
  useEffect(() => { const stop = new AbortController(); void load(stop.signal); return () => stop.abort(); }, [load]);
  const pick = async (guideId: string, choice: 'add' | 'remove' | 'auto') => {
    await mutate('/plex-channels/' + encodeURIComponent(guideId), {choice}, 'PUT');
    await load();
  };
  return {report, failed, pick, listed: guideId => report?.items.some(x => x.guideId === guideId) ?? false};
}

export default function PlexChannelList({plex, busy, act}: {plex: PlexList; busy: string;
  act: (id: string, run: () => Promise<unknown>, done: string) => Promise<void>}) {
  const {report, failed, pick} = plex;
  if (failed && !report) return <p role="alert">The Plex channel list could not load. Try again in a moment.</p>;
  if (!report) return <p role="status">Loading the Plex channel list…</p>;
  const groups = GROUPS.map(([why, label]) => ({why, label, items: report.items.filter(x => x.why === why)})).filter(x => x.items.length > 0);
  if (!report.enabled) return <p className="my-hint">The DVR can also be a live TV tuner for Plex, Jellyfin or Emby. To use that, enter a port for live TV in Settings.</p>;
  return <section className="my-plex" aria-label="Channels in Plex">
    <h2>Channels in Plex</h2>
    <p>{`Plex gets ${report.items.length} stations (it takes ${report.limit} at most).`} The biggest stations in Canada, the USA and the UK come first, then your own. Only stations with a TV guide are listed.</p>
    <p className="my-hint">After a change, Plex may need a guide refresh before it shows. To add a station, find it below and choose “Add to Plex”.</p>
    {groups.map(group => <details key={group.why}><summary>{group.label} ({group.items.length})</summary>
      <ul className="my-plex-list">{group.items.map(item => <li key={item.guideId}>
        <span>{cleanChannel(item.name)}</span>{item.quality && <span className="my-badge">{item.quality}</span>}
        <button type="button" disabled={busy !== ''} aria-label={`Remove ${cleanChannel(item.name)} from Plex`}
          onClick={() => void act(item.guideId, () => pick(item.guideId, 'remove'), `${cleanChannel(item.name)} is no longer in the Plex list.`)}>Remove</button>
      </li>)}</ul></details>)}
    {report.removed.length > 0 && <details><summary>Removed by you ({report.removed.length})</summary>
      <ul className="my-plex-list">{report.removed.map(item => <li key={item.guideId}><span>{cleanChannel(item.name)}</span>
        <button type="button" disabled={busy !== ''} aria-label={`Put ${cleanChannel(item.name)} back`}
          onClick={() => void act(item.guideId, () => pick(item.guideId, 'auto'), `${cleanChannel(item.name)} can be in the Plex list again.`)}>Put back</button>
      </li>)}</ul></details>}
  </section>;
}
