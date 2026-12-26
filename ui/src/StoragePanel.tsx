import {useEffect, useRef, useState} from 'react';
import {object, text, type Api, type Dict, type Mutate} from './core';
import {size} from './ScheduleOutlook';

const GB = 1024 ** 3;
const inGB = (bytes: unknown) => typeof bytes === 'number' && bytes > 0 ? String(Math.round(bytes / GB * 100) / 100) : '';
const toBytes = (amount: string) => {
  const bytes = /^\d+(?:\.\d+)?$/.test(amount) ? Math.round(Number(amount) * GB) : NaN;
  return Number.isSafeInteger(bytes) ? bytes : null;
};

/** What suits most people: leave a tenth of the free room (at most 50 GB) alone and use most of the rest. */
export function suggestion(freeBytes: number): {keep: string; use: string} | null {
  const free = Math.floor(freeBytes / GB), keep = Math.min(50, Math.max(1, Math.floor(free / 10))), use = Math.floor((free - keep) * 0.8);
  return use > keep && use >= 2 ? {keep: String(keep), use: String(use)} : null;
}

export default function StoragePanel({api, mutate, focus, onSaved}: {api: Api; mutate: Mutate; focus: boolean; onSaved: () => void}) {
  const heading = useRef<HTMLHeadingElement>(null), sending = useRef(false);
  const [saved, setSaved] = useState<Dict | null>(null), [failed, setFailed] = useState(false), [suggested, setSuggested] = useState(false);
  const [keep, setKeep] = useState(''), [use, setUse] = useState('');
  const [busy, setBusy] = useState(false), [blocked, setBlocked] = useState(false), [message, setMessage] = useState(''), [problem, setProblem] = useState('');
  useEffect(() => { if (focus && saved) heading.current?.focus(); }, [focus, saved === null]);
  useEffect(() => {
    let live = true;
    api('/settings').then(value => {
      if (!live) return;
      const now = object(value), start = now.quotaBytes == null && typeof now.availableFreeBytes === 'number' ? suggestion(now.availableFreeBytes) : null;
      setSaved(now); setSuggested(start !== null);
      setKeep(start?.keep ?? inGB(now.freeSpaceReserveBytes)); setUse(start?.use ?? inGB(now.quotaBytes));
    }).catch(() => { if (live) setFailed(true); });
    return () => { live = false; };
  }, [api]);
  const root = text(saved?.storageRoot), reserve = toBytes(keep), quota = toBytes(use);
  const sound = reserve !== null && quota !== null && reserve >= GB && quota >= 2 * GB && quota > reserve;
  const approved = saved?.storageRootApproved === true && saved.storagePolicyApproved === true;
  const save = async (event: React.FormEvent) => {
    event.preventDefault();
    if (sending.current || blocked || !root || !sound) return;
    sending.current = true; setBusy(true); setMessage(''); setProblem('');
    let accepted = false;
    try {
      await mutate('/settings', {freeSpaceReserveBytes: reserve, quotaBytes: quota, approveStorageRoot: true, approveStoragePolicy: true, expectedStorageRoot: root}, 'PATCH');
      accepted = true;
      const now = object(await api('/settings')); setSaved(now);
      if (now.storageRoot !== root || now.freeSpaceReserveBytes !== reserve || now.quotaBytes !== quota || now.storageRootApproved !== true || now.storagePolicyApproved !== true) throw Error('something-else-was-saved');
      setSuggested(false); setMessage('Recording space saved.'); onSaved();
    } catch (error) {
      const {status, uncertain} = object(error);
      const refused = !accepted && uncertain !== true && typeof status === 'number' && status >= 400 && status < 500;
      if (!refused) setBlocked(true);
      setProblem(refused ? 'The DVR didn’t accept those amounts. Check them and try again.'
        : accepted ? 'The DVR saved something different from what you entered. Reload the page and check.' : 'The DVR didn’t answer, so this may or may not be saved. Reload the page and check.');
    } finally { sending.current = false; setBusy(false); }
  };
  return <section className="panel"><h2 ref={heading} tabIndex={-1}>Recording space</h2>
    {!saved ? <p role={failed ? 'alert' : 'status'}>{failed ? 'The recording folder could not load. Reload the page.' : 'Loading…'}</p> : <>
      <p>Recordings go in <strong style={{overflowWrap: 'anywhere'}}>{root}</strong>. {typeof saved.availableFreeBytes === 'number' && `${size(saved.availableFreeBytes)} free on that drive.`}
        {approved && typeof saved.usedBytes === 'number' && ` Recordings use ${size(saved.usedBytes)}.`}</p>
      {!approved && <p className="note">You can choose another folder below, under DVR settings, Recording. Do that before you save this.</p>}
      <form onSubmit={save}><fieldset disabled={busy || blocked || !root}>
        <label>Recordings may use up to (GB)<input name="quota" type="number" min="2" step="any" required value={use} onChange={event => setUse(event.target.value)}/></label>
        <label>Always keep this much free on the drive (GB)<input name="reserve" type="number" min="1" step="any" required value={keep} onChange={event => setKeep(event.target.value)}/></label>
        <p className="note">{suggested ? 'These amounts are a suggestion. ' : ''}An hour of TV takes about 2 to 4 GB.{keep && use && !sound ? ' The first amount must be larger than the second.' : ''}</p>
        <button className="primary" disabled={!sound || approved && saved.freeSpaceReserveBytes === reserve && saved.quotaBytes === quota}>{busy ? 'Saving…' : 'Save recording space'}</button>
      </fieldset></form></>}
    {message && <p role="status">{message}</p>}{problem && <p className="error" role="alert">{problem}</p>}
  </section>;
}
