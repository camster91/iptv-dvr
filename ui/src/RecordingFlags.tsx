import {useState} from 'react';
import {text, type Api, type Dict, type Mutate} from './core';
import {list, moment, useReport} from './report';

// Not about which show it is, only about how well it was saved.
const short = (item: Dict) => ['much-shorter-than-listed', 'picture-stood-still', 'no-sound-for-long', 'file-wont-play'].includes(text(item.code));

/** Recordings page: ones that may be the wrong show or cut short, for the owner to settle. */
export default function RecordingFlags({api, mutate, onChanged}: {api: Api; mutate: Mutate; onChanged: () => void}) {
  const {data, load} = useReport(api, '/recording-checks');
  const [busy, setBusy] = useState(false), [message, setMessage] = useState('');
  const flags = list(data?.flags);
  if (!flags.length && !message) return null;
  const settle = async (item: Dict, wrong: boolean) => {
    const id = encodeURIComponent(text(item.recordingId));
    setBusy(true); setMessage('');
    try {
      if (wrong) await mutate(`/recordings/${id}/content-review/wrong-programme`);
      await mutate(`/recording-checks/${id}/dismiss`);
      setMessage(wrong ? `${text(item.title)} is marked as the wrong show.` : `${text(item.title)} is marked as ${short(item) ? 'fine' : 'right'}.`); onChanged();
    } catch { setMessage('That may not have been saved. Check the list and try again.'); }
    finally { setBusy(false); await load(); }
  };
  return <section aria-label="Recordings to check" className="my-flags">{flags.length > 0 && <h2>Recordings to check</h2>}
    {message && <p role="status">{message}</p>}
    {flags.length > 0 && <div className="list">{flags.map(item => <div className="list-row" key={text(item.recordingId) + text(item.code)}>
      <div><h3>{text(item.title)}</h3><p>{[text(item.text), moment(item.finishedMs)].filter(Boolean).join(' · ')}</p></div>
      <div><button type="button" disabled={busy} onClick={() => void settle(item, false)}>{short(item) ? 'It’s fine' : 'It’s right'}</button>{!short(item) && <>{' '}
        <button type="button" disabled={busy} onClick={() => void settle(item, true)}>Wrong show</button></>}</div></div>)}</div>}
  </section>;
}
