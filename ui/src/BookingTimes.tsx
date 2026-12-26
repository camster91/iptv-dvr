import {useState} from 'react';
import {object, text, type Dict, type Mutate} from './core';

const refusals: Record<string, string> = {
  'one-ingest-conflict': 'That would overlap another recording, and your provider doesn’t allow enough streams for both.',
  'court-overlap-limit': 'That would overlap too many court shows.',
  'recording-times-over': 'That end time has already passed.',
  'recording-times-fixed': 'This recording has already ended.',
};

/** How long before and after the show a booking records. Once it’s running, only the end can still change. */
export default function BookingTimes({item, mutate, onSaved}: {item: Dict; mutate: Mutate; onSaved: () => void}) {
  const start = Number(item.show_start_ms ?? item.start_ms), end = Number(item.show_end_ms ?? item.end_ms), running = item.state === 'recording';
  const [before, setBefore] = useState(Math.max(0, Math.round((start - Number(item.start_ms)) / 60000)));
  const [after, setAfter] = useState(Math.max(0, Math.round((Number(item.end_ms) - end) / 60000)));
  const [busy, setBusy] = useState(false), [message, setMessage] = useState(''), [problem, setProblem] = useState('');
  const save = async (event: React.FormEvent) => {
    event.preventDefault(); setBusy(true); setMessage(''); setProblem('');
    try {
      const saved = object(await mutate(`/jobs/${encodeURIComponent(text(item.id))}/times`, {minutesBefore: before, minutesAfter: after}, 'PUT'));
      setMessage(saved.shortened === true ? 'Saved. Another recording is close by, so it gets a little less extra time.' : 'Saved.');
      onSaved();
    } catch (error) { setProblem(refusals[error instanceof Error ? error.message : ''] ?? 'That may not have worked. Check the times in Scheduled.'); }
    finally { setBusy(false); }
  };
  return <form className="booking-times" onSubmit={event => void save(event)}><fieldset disabled={busy}>
    <label>Start this many minutes early<input type="number" min={0} max={60} required disabled={running} value={Number.isNaN(before) ? '' : before} onChange={event => setBefore(event.target.valueAsNumber)}/></label>
    <label>Keep going this many minutes after the end<input type="number" min={0} max={180} required value={Number.isNaN(after) ? '' : after} onChange={event => setAfter(event.target.valueAsNumber)}/></label>
    <button className="primary">{busy ? 'Saving…' : 'Save times'}</button></fieldset>
    {message && <p role="status">{message}</p>}{problem && <p role="alert">{problem}</p>}
  </form>;
}
