import {useState} from 'react';
import {CareStatus, EverythingOk} from './Care';
import Streams from './Streams';
import {NewVersion} from './Updates';
import {object, text, type Api, type Dict} from './core';

/** Is everything OK? The answer first, then what is streaming and what the DVR looks after. */
export default function StatusPage({api, go}: {api: Api; go: (path: string) => void}) {
  return <><h1>Is everything OK?</h1>
    <EverythingOk api={api} go={go}/><NewVersion api={api} go={go}/><Streams api={api}/><CareStatus api={api}/><WeeklyNote api={api}/>
    <p><button type="button" onClick={() => go('/history')}>What went wrong lately</button> <button type="button" onClick={() => go('/settings')}>Open settings</button></p></>;
}

function WeeklyNote({api}: {api: Api}) {
  const [note, setNote] = useState<Dict | null>(null);
  const load = () => void api('/health/weekly-note').then(value => setNote(object(value))).catch(() => setNote({text: 'The weekly summary could not load.'}));
  return <details className="my-weekly-note" onToggle={event => { if (event.currentTarget.open && !note) load(); }}>
    <summary>Weekly summary</summary>
    {!note ? <p>Loading…</p> : <><pre style={{whiteSpace: 'pre-wrap'}}>{text(note.text)}</pre>
      <p className="note">{note.sent !== true ? 'This isn’t being sent to you. Turn on alerts in Settings to get it every Sunday morning.'
        : `Sent to you every Sunday morning.${typeof note.lastSentMs === 'number' ? ` Last sent ${new Date(note.lastSentMs).toLocaleString()}.` : ''}`}</p></>}
  </details>;
}
