import {useEffect, useState} from 'react';
import {identifier, object, text, type Api, type Dict, type Mutate} from './core';

export default function MasterChannel({channel, api, mutate, onAssign, reload, notify, dirty}: {
  channel: Dict; api: Api; mutate: Mutate; onAssign: (key: string) => void;
  reload: () => Promise<void>; notify: (message: string) => void; dirty: boolean;
}) {
  const [open,setOpen] = useState(false);
  const [search,setSearch] = useState('');
  const [selected,setSelected] = useState('');
  const [assignment,setAssignment] = useState<Dict|null>(null);
  const [busy,setBusy] = useState(false);
  const [error,setError] = useState('');
  const path = '/channels/' + encodeURIComponent(text(channel.id)) + '/master';
  useEffect(() => {
    if (!open) return;
    const controller = new AbortController();
    setAssignment(null); setSelected(''); setError('');
    const timer = setTimeout(async () => {
      try {
        const row = object(await api(path + '?' + new URLSearchParams({search}), {signal: controller.signal}));
        if (!Array.isArray(row.options) || row.options.length>20 ||
            !row.options.every(x=>identifier(object(x).id) && typeof object(x).guideKey==='string') ||
            !Number.isSafeInteger(row.preferenceVersion)) throw Error('invalid-master');
        if (!controller.signal.aborted) setAssignment(row);
      } catch { if (!controller.signal.aborted) setError('Could not load stations.'); }
    },180);
    return () => {clearTimeout(timer); controller.abort();};
  },[open,search,api,path]);
  const options = Array.isArray(assignment?.options) ? assignment.options.map(object) : [];
  async function setPreferred() {
    if (!assignment || !assignment.guideId || dirty || busy) return;
    setBusy(true);
    try {
      const preferred = assignment.preferred!==true;
      const result = object(await mutate(path+'/preference',{
        guideId:assignment.guideId, expectedChannelVersion:channel.version,
        expectedPreferenceVersion:assignment.preferenceVersion, preferred
      },'PUT'));
      if(result.preferred!==preferred) throw Error('unconfirmed');
      notify(preferred?'This copy is used first from now on.':'The DVR picks the best copy again.');
    } catch {notify('That may not have saved. Check the channel and try again.');}
    finally {await reload(); setBusy(false);}
  }
  return <details onToggle={e=>setOpen(e.currentTarget.open)}>
    <summary>Group with another station</summary>
    {open && <>
      <label>Find a station<input type="search" maxLength={120} value={search} onChange={e=>setSearch(e.target.value)}/></label>
      {error ? <p role="alert">{error}</p> : !assignment ? <p role="status">Loading channels…</p> : <>
        {assignment.guideId && <p>{channel.guide_override_state==='manual'
          ? 'Grouped by the guide you chose.'
          : 'Grouped by your provider’s guide.'}</p>}
        {options.length>0 ? <>
          <label>Matching station<select value={selected} onChange={e=>setSelected(e.target.value)}>
            <option value="">Choose a station</option>{options.map(x=><option key={text(x.id)} value={text(x.id)}>{text(x.name)} ({text(x.guideKey)})</option>)}
          </select></label>
          <button type="button" disabled={!selected} onClick={()=>{const row=options.find(x=>x.id===selected);if(row)onAssign(text(row.guideKey));}}>Use this station</button>
        </> : <p>No matching stations.</p>}
        {assignment.guideId && <button type="button" onClick={()=>onAssign('')}>Keep this channel separate</button>}
        {assignment.guideId && channel.guide_override_state==='manual' && channel.suggested_guide_key!==channel.guide_key &&
          <p>The provider lists this copy as a different station, so it’s shown in the guide but never used to record this one.</p>}
        {assignment.canPrefer===true && <button type="button" disabled={busy||dirty} onClick={()=>void setPreferred()}>
          {assignment.preferred===true?'Clear preferred feed':'Prefer this feed'}
        </button>}
      </>}
    </>}
  </details>;
}
