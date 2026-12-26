import { useEffect, useRef, useState } from 'react';
import { object, type Api } from './core';

type State = 'idle' | 'running' | 'complete' | 'partial' | 'failed';
type Update = {
  state: State; finishedMs: number | null; lastImportMs: number | null;
  sourceCount: number; completedCount: number; activeChannels: number | null; previousChannels: number | null;
  addedChannels: number | null; removedChannels: number | null;
};

const count = (value: unknown) => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : null;
function result(raw: unknown): Update {
  const value = object(raw);
  if (!['idle','running','complete','partial','failed'].includes(String(value.state)) ||
      count(value.sourceCount) === null || count(value.completedCount) === null) throw Error('invalid-feed-update');
  return { state: value.state as State, finishedMs: count(value.finishedMs), lastImportMs: count(value.lastImportMs),
    sourceCount: Number(value.sourceCount), completedCount: Number(value.completedCount),
    activeChannels: count(value.activeChannels), previousChannels: count(value.previousChannels),
    addedChannels: count(value.addedChannels), removedChannels: count(value.removedChannels) };
}

const when = (ms: number) => new Intl.DateTimeFormat(undefined, {month:'short',day:'numeric',hour:'numeric',minute:'2-digit'}).format(ms);
function summary(update: Update | null) {
  if (!update) return '';
  if (update.state === 'running') return update.sourceCount > 1
    ? `Updating channels and listings · ${update.completedCount} of ${update.sourceCount} providers done.` : 'Updating channels and listings…';
  if (update.state === 'failed') return update.lastImportMs ? 'The last update failed. These are the listings from before.' : 'The update failed. Check your provider in Settings.';
  const at = update.finishedMs ?? update.lastImportMs;
  if (update.state === 'idle' && !update.lastImportMs || !at) return '';
  const old = update.state === 'idle' && Date.now() - at >= 24 * 60 * 60 * 1000 ? 'The guide may be out of date. ' : '';
  const some = update.state === 'partial' ? `Only ${update.completedCount} of ${update.sourceCount} providers could be updated. ` : '';
  const change = (count: number | null, word: string) => count ? ` ${count.toLocaleString()} channel${count === 1 ? '' : 's'} ${word}.` : '';
  return `${old}${some}Guide updated ${when(at).replace(/\.$/, '')}.${change(update.addedChannels, 'added')}${change(update.removedChannels, 'removed')}`;
}

export default function GuideFeedUpdate({api, active, onUpdated, openSettings}: {
  api: Api; active: boolean; onUpdated: () => void; openSettings: () => void;
}) {
  const [update, setUpdate] = useState<Update | null>(null);
  const [notice, setNotice] = useState(''), [checkOnly,setCheckOnly] = useState(false);
  const [setup,setSetup] = useState(false), [posting,setPosting] = useState(false), [revision,recheck] = useState(0);
  const submitting = useRef(false), request = useRef(0), lastFinish = useRef<number | null | undefined>(undefined);
  const verifyingStart = useRef(false);
  const mounted = useRef(false), refresh = useRef(onUpdated);
  refresh.current = onUpdated;
  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  useEffect(() => {
    if (!active || submitting.current) return;
    const abort = new AbortController();
    const epoch = ++request.current;
    let timer: ReturnType<typeof setTimeout>;
    const read = async () => {
      try {
        const next = result(await api('/guide/refresh',{signal:abort.signal}));
        if (abort.signal.aborted || epoch !== request.current) return;
        const unconfirmed = verifyingStart.current && next.state !== 'running' &&
          (next.state === 'idle' || lastFinish.current === next.finishedMs);
        verifyingStart.current = false;
        setUpdate(next); setNotice(unconfirmed ? 'That update didn’t start. Try again.' : ''); setCheckOnly(false);
        if (next.sourceCount > 0) setSetup(false);
        if ((next.state === 'complete' || next.state === 'partial') && lastFinish.current !== undefined &&
            next.finishedMs !== lastFinish.current) refresh.current();
        lastFinish.current = next.finishedMs;
        if (next.state === 'running') timer = setTimeout(read, 2000);
      } catch {
        if (abort.signal.aborted || epoch !== request.current) return;
        setNotice('Could not check the update.'); setCheckOnly(true);
      }
    };
    void read();
    return () => { abort.abort(); clearTimeout(timer); };
  }, [active,api,revision]);

  const start = async () => {
    if (submitting.current) return;
    if (setup) { openSettings(); return; }
    if (checkOnly) { recheck(v=>v+1); return; }
    submitting.current = true; ++request.current;
    setPosting(true); setNotice(''); setSetup(false);
    try {
      const next = result(await api('/guide/refresh',{method:'POST'}));
      if (!mounted.current) return;
      setUpdate(next);
      // A short import can finish before the next status read.
      if (next.state === 'complete' || next.state === 'partial') refresh.current();
      lastFinish.current = next.finishedMs;
      recheck(v=>v+1);
    } catch (error) {
      if (!mounted.current) return;
      const code = error instanceof Error ? error.message : '';
      if (code === 'no-refreshable-sources') {
        setSetup(true); setNotice('Add your TV provider in Settings first.');
      } else if (code === 'activity-quiescing') {
        setNotice('The DVR is busy with maintenance. Try again in a moment.');
      } else {
        verifyingStart.current = true;
        setNotice('Checking whether the update started…'); setCheckOnly(true); recheck(v=>v+1);
      }
    } finally {
      submitting.current = false;
      if (mounted.current) setPosting(false);
    }
  };

  const running = posting || (!notice && update?.state === 'running');
  const retry = update?.state === 'failed' || update?.state === 'partial';
  const label = setup ? 'Open settings' : checkOnly ? 'Check again' : running ? 'Updating…' : retry ? 'Try again' : 'Update now';
  if (!active) return null;
  return <div className="guide-update"><p role="status" aria-live="polite">{notice || summary(update)}</p>
    <button type="button" disabled={running} onClick={()=>void start()}>{label}</button></div>;
}
