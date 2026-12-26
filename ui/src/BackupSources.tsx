import {useEffect, useState} from 'react';
import {identifier, object, text, type Api, type Dict} from './core';

export default function BackupSources({api, airing, feed}: {api: Api; airing: string; feed: string}) {
  const [open,setOpen] = useState(false);
  const [items,setItems] = useState<Dict[]|null>(null);
  const [error,setError] = useState(false);
  useEffect(()=>{
    if (!open) return;
    const abort = new AbortController();
    setItems(null);setError(false);
    void api('/find/airings/'+encodeURIComponent(airing)+'/feeds/'+encodeURIComponent(feed)+'/backups', {signal:abort.signal}).then(value=>{
      const rows = object(value).items;
      if(!Array.isArray(rows) || rows.length>4 || !rows.every(x=>identifier(object(x).id))) throw Error('invalid-plan');
      if(!abort.signal.aborted)setItems(rows.map(object));
    }).catch(()=>{if(!abort.signal.aborted)setError(true);});
    return ()=>abort.abort();
  },[api,airing,feed,open]);
  return <details onToggle={e=>setOpen(e.currentTarget.open)}>
    <summary>What if this version fails?</summary>
    {open && (error ? <p role="alert">This could not load.</p> : items === null ? <p role="status">Loading…</p>
      : items.length === 0 ? <p>There is no other version of this channel, so the DVR keeps trying this one.</p> : <>
        <p>The DVR goes on with one of these, in this order. The order follows from how well they recorded in the past 30 days.</p>
        <ol>{items.map(row => { const errors = Number(row.sourceErrors), recordings = Number(row.recordings);
          return <li key={text(row.id)}><strong>{text(row.name)}</strong>{row.preferred === true && ' · Your choice'}
            {' · '}{recordings > 0 ? `${recordings} recording${recordings === 1 ? '' : 's'}, cut out ${errors === 0 ? 'never' : errors === 1 ? 'once' : errors + ' times'}` : 'not used yet'}</li>; })}</ol></>)}
  </details>;
}
