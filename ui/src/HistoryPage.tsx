import {useState} from 'react';
import {text, type Api, type Dict} from './core';
import {list, moment, useReport} from './report';

/** What went wrong with recordings, and what the DVR put right by itself. */
export default function HistoryPage({api}: {api: Api}) {
  const {data, failed} = useReport(api, '/history', 60000);
  const [only, setOnly] = useState<'all' | 'problem' | 'fixed'>('all');
  const items = list(data?.items), shown = items.filter(item => only === 'all' || item.kind === only);
  const days = new Map<string, Dict[]>();
  for (const item of shown) {
    const day = new Date(Number(item.atMs)).toLocaleDateString(undefined, {weekday: 'long', month: 'long', day: 'numeric'});
    days.set(day, [...days.get(day) ?? [], item]);
  }
  return <><h1>History</h1><p className="muted">What went wrong with recordings, and what the DVR fixed by itself.</p>
    {!data ? <p role="status">{failed ? 'The history could not load. Reload the page.' : 'Loading…'}</p>
      : items.length === 0 ? <p>Nothing went wrong in the last {Number(data.days)} days.</p> : <>
        <label>Show <select value={only} onChange={event => setOnly(event.target.value as typeof only)}>
          <option value="all">Everything</option><option value="problem">Problems</option><option value="fixed">Fixed by the DVR</option></select></label>
        {shown.length === 0 && <p>{only === 'problem' ? 'No problems left.' : 'Nothing needed fixing.'}</p>}
        {[...days].map(([day, entries]) => <section key={day}><h2>{day}</h2><div className="list">{entries.map(item =>
          <div className="list-row" key={text(item.id)}><div><h3>{text(item.title)}</h3><p>{text(item.text)}</p><p className="note">{moment(item.atMs)}</p></div>
            <span className={item.kind === 'fixed' ? 'badge good' : 'badge warn'}>{item.kind === 'fixed' ? 'Fixed' : 'Problem'}</span></div>)}</div></section>)}
        <p className="note">Goes back {Number(data.days)} days.</p></>}
  </>;
}
