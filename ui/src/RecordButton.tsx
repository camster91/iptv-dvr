import {createContext, useCallback, useContext, useEffect, useState, type ReactNode} from 'react';
import {friendly, identifier, object, text, time, type Api, type Dict, type Mutate} from './core';
import {cleanChannel} from './Home';

type Booking = {id: string; state: string};
const Bookings = createContext<{booked: Map<string, Booking>; reload: () => void}>({booked: new Map(), reload: () => {}});

/** Knows which shows are booked, so every page can mark them the same way. */
export function BookingsProvider({api, revision, children}: {api: Api; revision: number; children: ReactNode}) {
  const [booked, setBooked] = useState(new Map<string, Booking>()), [tick, setTick] = useState(0);
  useEffect(() => {
    let live = true;
    const load = () => void api('/booked').then(value => {
      const items = object(value).items;
      if (live && Array.isArray(items)) setBooked(new Map(items.map(object).map(item => [text(item.airingId), {id: text(item.id), state: text(item.state)}])));
    }).catch(() => { /* The marks are extra. The pages work without them. */ });
    load();
    const timer = setInterval(() => { if (!document.hidden) load(); }, 30_000);
    return () => { live = false; clearInterval(timer); };
  }, [api, tick, revision]);
  const reload = useCallback(() => setTick(n => n + 1), []);
  return <Bookings.Provider value={{booked, reload}}>{children}</Bookings.Provider>;
}

export const useBooked = (airing: string) => useContext(Bookings).booked.get(airing);

/** “Booked” or “Recording” next to a show in a list. */
export function BookedMark({airing}: {airing: string}) {
  const booking = useBooked(airing);
  return booking ? <span className="booked-mark" data-state={booking.state}>{booking.state === 'recording' ? '● Recording' : '● Booked'}</span> : null;
}

export type RecordOptions = {feedId?: string; minutesBefore?: number; minutesAfter?: number};

/** One click books the show. The DVR picks the channel copy and the extra time unless options are given. */
export default function RecordButton({api, mutate, airing, label = 'Record', options, disabled, onRefused, onChanged}: {
  api: Api; mutate: Mutate; airing: string; label?: string; options?: RecordOptions; disabled?: boolean; onRefused?: (code: string) => void; onChanged?: () => void;
}) {
  const booking = useBooked(airing), {reload} = useContext(Bookings);
  const [busy, setBusy] = useState(false), [done, setDone] = useState<Dict | null>(null), [problem, setProblem] = useState(''), [cancelled, setCancelled] = useState(false);
  const [standing, setStanding] = useState<Dict[]>([]);
  const run = async (work: () => Promise<void>) => {
    setBusy(true); setProblem(''); setCancelled(false); setStanding([]);
    try { await work(); } catch (error) {
      const code = error instanceof Error ? error.message : '';
      setProblem(friendly(code)); onRefused?.(code);
      if (code === 'one-ingest-conflict' || code === 'court-overlap-limit') {
        const extra = Object.entries({minutesBefore: options?.minutesBefore, minutesAfter: options?.minutesAfter}).flatMap(([key, value]) => value === undefined ? [] : [`${key}=${value}`]).join('&');
        try { const {items} = object(await api(`/find/airings/${encodeURIComponent(airing)}/in-the-way?${extra}`)); setStanding(Array.isArray(items) ? items.map(object) : []); } catch { /* The reason is enough. */ }
      }
    } finally { setBusy(false); reload(); }
  };
  const record = (insteadOf?: string) => run(async () => {
    const saved = object(await mutate('/record', {airingId: airing, ...options, insteadOf}));
    if (!identifier(saved.jobId)) throw Error('unexpected-answer');
    setDone(saved); onRefused?.(''); onChanged?.();
  });
  const job = booking?.id ?? text(done?.jobId), recording = (booking?.state ?? done?.state) === 'recording';
  const cancel = () => run(async () => {
    await mutate(`/jobs/${encodeURIComponent(job)}/cancel`);
    setDone(null); setCancelled(true); onChanged?.();
  });
  if (job && !cancelled) return <div className="record-button"><p role="status"><strong>{recording ? '● Recording now' : '● Booked'}</strong>
    {done && <> {time(done.startMs, done.endMs)}{text(done.channel) && ` · ${cleanChannel(text(done.channel))}`}</>}</p>
    {!recording && <button type="button" disabled={busy} onClick={() => void cancel()}>Don’t record</button>}
    {problem && <p role="alert">{problem}</p>}</div>;
  return <div className="record-button"><button type="button" className="primary" disabled={busy || disabled} onClick={() => void record()}>{busy ? 'One moment…' : label}</button>
    {cancelled && <p role="status">It won’t be recorded.</p>}{problem && <p role="alert">{problem}</p>}
    {standing.length > 0 && <div role="group" aria-label="Choose which show to record"><p>Rather have this one? The other show is then taken off the list. A series you follow is recorded at a later showing, if there is one.</p>
      <div className="core-actions">{standing.map(item => <button type="button" key={text(item.id)} disabled={busy} onClick={() => void record(text(item.id))}>
        Record this instead of {text(item.title)} ({time(item.startMs, item.endMs)})</button>)}</div></div>}</div>;
}
