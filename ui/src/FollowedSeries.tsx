import {useEffect,useState} from 'react';
import {identifier,object,text,time,type Api,type Dict} from './core';
import {cleanChannel} from './Home';

/** Records the show from now on. Without a feed the DVR picks the station that has it most often. */
export function FollowSeriesButton({api,airing,title,feed,go,primary=false,onChanged}:{api:Api;airing:string;title:string;feed?:string;go:(url:string)=>void;primary?:boolean;onChanged?:()=>void}) {
  const [state,setState]=useState<'idle'|'busy'|'error'>('idle'),[rule,setRule]=useState<Dict|null>(null);
  // Already followed? Then say so instead of offering it again.
  useEffect(()=>{
    let live=true;
    void api('/series-watch').then(value=>{
      const items=object(value).items,name=title.trim().toLowerCase();
      const known=Array.isArray(items)?items.map(object).find(item=>item.mode==='auto'&&text(item.title).trim().toLowerCase()===name):undefined;
      if(live&&known)setRule(current=>current??known);
    }).catch(()=>{});
    return ()=>{live=false;};
  },[api,title]);
  async function follow(){
    setState('busy');
    try{
      const saved=object(await api('/series-watch',{method:'POST',body:JSON.stringify({airingId:airing,feedId:feed||null})}));
      if(!identifier(saved.id))throw Error('unexpected-rule');
      setRule(saved);setState('idle');onChanged?.();
    }catch{setState('error');}
  }
  if(rule)return <p role="status">{Number(rule.booked)>0
    ?`Recording this series. ${Number(rule.booked)} episode${Number(rule.booked)===1?' is':'s are'} booked on ${cleanChannel(text(rule.otherFeedName)||text(rule.feedName))}.`
    :'Recording this series. New episodes are booked as soon as they’re in the guide.'} <button type="button" onClick={()=>go('/upcoming?series=1')}>Series settings</button></p>;
  return <><button type="button" className={primary?'primary':undefined} disabled={state==='busy'} onClick={()=>void follow()}>{state==='busy'?'One moment…':'Record series'}</button>
    {state==='error'&&<p role="alert">That may not have worked. Check your series under Scheduled.</p>}</>;
}

export default function FollowedSeries({api,go,initiallyOpen}:{api:Api;go:(url:string)=>void;initiallyOpen:boolean}) {
  const [open,setOpen]=useState(initiallyOpen),[revision,setRevision]=useState(0),[rows,setRows]=useState<Dict[]|null>(null),[error,setError]=useState(false);
  useEffect(()=>{
    const abort=new AbortController();
    setError(false);setRows(null);
    void api('/series-watch',{signal:abort.signal}).then(v=>{
      const items=object(v).items;
      if(!Array.isArray(items)||!items.every(x=>identifier(object(x).id)))throw Error('invalid-series');
      if(!abort.signal.aborted)setRows(items.map(object));
    }).catch(()=>{if(!abort.signal.aborted)setError(true);});
    return ()=>abort.abort();
  },[api,revision]);
  return <details className="series-panel" open={open} onToggle={e=>setOpen(e.currentTarget.open)}><summary>Your series {rows !== null && <span className="series-count">{rows.length}{rows.some(rule=>rule.mode==='paused') ? ' · '+rows.filter(rule=>rule.mode==='paused').length+' paused' : ''}</span>}</summary>
    {open&&(error?<p role="alert">Could not load followed series. <button onClick={()=>setRevision(n=>n+1)}>Try again</button></p>:
      rows===null?<p role="status">Loading series…</p>:rows.length===0?<p>No series yet. Find a show and choose “Record series”. <button onClick={()=>go('/find')}>Find a show</button></p>:
      <div className="series-list">{rows.map(rule=><Subscription key={text(rule.id)} api={api} go={go} rule={rule} onSaved={saved=>setRows(current=>current?.map(item=>item.id===saved.id?saved:item) ?? null)} refresh={()=>setRevision(n=>n+1)}/>)}</div>)}
  </details>;
}

const minutes=(seconds:unknown)=>Math.round(Number(seconds)/60);

function Subscription({api,go,rule,onSaved,refresh}:{api:Api;go:(url:string)=>void;rule:Dict;onSaved:(saved:Dict)=>void;refresh:()=>void}) {
  const recording=rule.mode==='auto';
  const [pre,setPre]=useState(minutes(rule.prePaddingSeconds)),[post,setPost]=useState(minutes(rule.postPaddingSeconds));
  const [keep,setKeep]=useState(Number(rule.keepLast)),[newOnly,setNewOnly]=useState(rule.newOnly===true),[favourite,setFavourite]=useState(rule.favourite===true);
  const [busy,setBusy]=useState(false),[error,setError]=useState(''),[show,setShow]=useState(false),[matches,setMatches]=useState<Dict[]>([]),[more,setMore]=useState(false);
  const [saved,setSaved]=useState(false),[learned,setLearned]=useState<Dict>({});
  const [removing,setRemoving]=useState(false);
  useEffect(()=>{const stop=new AbortController();
    void api('/padding/suggestion?'+new URLSearchParams({title:text(rule.title)}),{signal:stop.signal}).then(v=>setLearned(object(v))).catch(()=>{});
    return ()=>stop.abort();},[api,rule.title]);
  const url='/series-watch/'+encodeURIComponent(text(rule.id));
  const changed=pre!==minutes(rule.prePaddingSeconds)||post!==minutes(rule.postPaddingSeconds)||keep!==Number(rule.keepLast)||newOnly!==rule.newOnly||favourite!==(rule.favourite===true);
  async function save(mode:'auto'|'paused'){
    setBusy(true);setError('');setSaved(false);
    try{
      const row=object(await api(url,{method:'PUT',body:JSON.stringify({mode,expectedVersion:rule.version,prePaddingSeconds:pre*60,postPaddingSeconds:post*60,keepLast:keep,newOnly,favourite})}));
      if(row.id!==rule.id || row.mode!==mode) throw Error('unconfirmed');
      let fresh:Dict={};
      // Book what's coming up now rather than at the next round. If that fails, the next round still does it.
      if(mode==='auto')try{
        await api(url+'/check',{method:'POST'});
        const items=object(await api('/series-watch')).items;
        if(Array.isArray(items))fresh=items.map(object).find(x=>x.id===rule.id)??{};
      }catch{/* The next round books it. */}
      onSaved({...rule,...row,...fresh});
      setSaved(true);
    }catch(e){setError(text(object(object(e).problem).code)==='series-feed-unavailable'
      ?'This show’s channel is gone or switched off. Follow the show again from another channel.'
      :'That may not have worked. Reload to see what was saved.');}
    finally{setBusy(false);}
  }
  async function remove(cancelBooked:boolean){
    setBusy(true);setError('');
    try{await api(url+'?cancelBooked='+cancelBooked,{method:'DELETE'});refresh();}
    catch{setError('That may not have worked. Reload to check.');setBusy(false);}
  }
  async function load(append=false){
    setBusy(true);setError('');
    try{
      const last=matches.at(-1);
      const cursor=append&&last?'?'+new URLSearchParams({after:String(last.startMs),afterId:text(last.airingId)}):'';
      const page=object(await api(url+'/airings'+cursor));
      if(!Array.isArray(page.items))throw Error('invalid-airings');
      const items=page.items.map(object); setMatches(prev=>append?[...prev,...items]:items);setMore(page.hasMore===true);setShow(true);
    }catch{setError('Could not load the airings.');}
    finally{setBusy(false);}
  }
  const booked=Number(rule.booked);
  return <article className="series-card">
    <header className="series-heading"><div><h3>{text(rule.title)}{rule.favourite===true&&' ★'}</h3><p>{cleanChannel(text(rule.feedName))}</p></div>
      <span className="library-status" data-tone={recording?'active':undefined}>{recording?(booked>0?`Recording · ${booked} booked`:'Recording'):'Paused'}</span>
    </header>
    {Boolean(rule.otherFeedId)&&<p className="note">Not on {cleanChannel(text(rule.feedName))} at the moment, so it’s recorded from {cleanChannel(text(rule.otherFeedName)) || 'another channel'}.</p>}
    {recording&&booked===0&&<p className="note" role="status">Nothing is booked right now. New episodes are booked as soon as they’re in the guide.</p>}
    {!recording&&<p className="note">Nothing new is booked while paused. What is booked already stays in Scheduled.</p>}
    <div className="series-controls">
    <button disabled={busy} onClick={()=>show?setShow(false):void load()}>{show?'Hide airings':'Upcoming airings'}</button>
    <button disabled={busy} onClick={()=>void save(recording?'paused':'auto')}>{recording?'Pause':'Record again'}</button>
    <button disabled={busy} aria-expanded={removing} onClick={()=>setRemoving(x=>!x)}>Remove</button>
    <details className="series-edit"><summary>Options</summary>
    <form onSubmit={e=>{e.preventDefault();void save(recording?'auto':'paused');}}><fieldset disabled={busy}>
      <label><input type="checkbox" checked={favourite} onChange={e=>setFavourite(e.target.checked)}/> Favourite: goes first when shows clash</label>
      {favourite&&<p className="note">Another series then moves to a later showing, or is skipped if it has none. Shows you booked yourself always stay.</p>}
      <label><input type="checkbox" checked={newOnly} onChange={e=>setNewOnly(e.target.checked)}/> Skip episodes the guide marks as repeats</label>
      <label>Keep<select value={keep} onChange={e=>setKeep(Number(e.target.value))}>
        {[...new Set([0,1,2,3,5,10,20,keep])].sort((a,b)=>a-b).map(n=><option key={n} value={n}>{n===0?'All episodes':n===1?'Only the newest episode':`The newest ${n} episodes`}</option>)}
      </select></label>
      {keep>0&&<p className="note">Older ones are deleted, in your TV library as well. Recordings marked Keep always stay.</p>}
      <label>Minutes before<input type="number" min="0" max="60" required value={Number.isNaN(pre)?'':pre} onChange={e=>setPre(e.target.valueAsNumber)}/></label>
      <label>Minutes after<input type="number" min="0" max="60" required value={Number.isNaN(post)?'':post} onChange={e=>setPost(e.target.valueAsNumber)}/></label>
      {Number(learned.postPaddingSeconds)>post*60&&<p className="note">This show ran late in {Number(learned.ranLate)} of its last {Number(learned.recordings)} recordings, so the DVR keeps recording {minutes(learned.postPaddingSeconds)} min after it’s listed to end.</p>}
      <button className="primary" disabled={!changed}>Save</button></fieldset></form>
    </details></div>
    {removing&&<div role="group" aria-label={'Remove '+text(rule.title)}><p>Stop recording this series? What you already recorded stays.</p>
      <button className="danger" disabled={busy} onClick={()=>void remove(true)}>{booked>0?`Remove, and cancel ${booked} booked`:'Remove series'}</button>
      {booked>0&&<button disabled={busy} onClick={()=>void remove(false)}>Remove, but still record those</button>}
      <button disabled={busy} onClick={()=>setRemoving(false)}>Never mind</button></div>}
    {show&&<div>{matches.length===0&&<p>Not in the guide right now.</p>}{matches.map(row=><p key={text(row.airingId)}>
      <button onClick={()=>go('/find?'+new URLSearchParams({group:text(row.airingId),airing:text(row.airingId),feed:text(rule.otherFeedId) || text(rule.feedId),
        fromUtcMs:String(Number(row.startMs)),toUtcMs:String(Number(row.endMs))}))}>
        {time(row.startMs,row.endMs)} · {[row.verified === true && text(row.episodeLabel), text(row.subtitle) || text(rule.title)].filter(Boolean).join(' · ')}
      </button> {row.inPlex===true ? 'Already in Plex, so it’s skipped' : row.verified===true ? null : 'Two episodes share this number, so pick it yourself'}</p>)}
      {more&&<button disabled={busy} onClick={()=>void load(true)}>More airings</button>}</div>}
    {saved && !changed && <p className="note" role="status">Saved.</p>}
    {error&&<p role="alert">{error} <button onClick={refresh}>Reload series</button></p>}
  </article>;
}
