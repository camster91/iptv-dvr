import {useEffect,useState} from 'react';
import type {ReactNode} from 'react';
import {identifier,object,text} from './core';
import type {Api,Dict} from './core';

export default function PagedChannels({api,render}:{api:Api;render:(channel:Dict,reload:()=>Promise<void>)=>ReactNode}) {
  const [query,setQuery]=useState(''),[search,setSearch]=useState(''),[after,setAfter]=useState<string|null>(null);
  const [listings,setListings]=useState('all');
  const [previous,setPrevious]=useState<(string|null)[]>([]),[next,setNext]=useState<string|null>(null),[items,setItems]=useState<Dict[]>([]);
  const [loading,setLoading]=useState(true),[error,setError]=useState(false),[revision,setRevision]=useState(0);
  useEffect(()=>{
    const abort=new AbortController();setLoading(true);setError(false);
    const params=new URLSearchParams({search,listings});if(after)params.set('after',after);
    void api('/channels/page?'+params,{signal:abort.signal}).then(value=>{
      if(abort.signal.aborted)return;
      const page=object(value);
      if(!Array.isArray(page.items)||page.items.length>40||!page.items.every(x=>identifier(object(x).id))||!(page.nextCursor===null||identifier(page.nextCursor)))throw Error('invalid-page');
      setItems(page.items.map(object));setNext(page.nextCursor as string|null);
    }).catch(()=>{if(!abort.signal.aborted)setError(true);}).finally(()=>{if(!abort.signal.aborted)setLoading(false);});
    return()=>abort.abort();
  },[api,search,listings,after,revision]);
  const reload=async()=>{setRevision(x=>x+1);};
  return <><form className="core-search" onSubmit={e=>{e.preventDefault();setSearch(query.trim());setAfter(null);setPrevious([]);}}>
    <label>Filter channel mappings<input type="search" maxLength={120} value={query} onChange={e=>setQuery(e.target.value)}/></label><button>Find channels</button></form>
    <label>Guide listings <select value={listings} onChange={e=>{setListings(e.target.value);setAfter(null);setPrevious([]);}}>
      <option value="all">All channels</option><option value="with">With listings</option><option value="without">Without listings</option><option value="conflicts">Conflicting matches</option>
    </select></label>
    {loading?<p role="status">Loading channels…</p>:error?<p role="alert">Could not load channels. <button onClick={reload}>Try again</button></p>:items.length===0?<p>{listings === 'conflicts' ? 'No conflicting matches found.' : 'No matching channels. Check the name or import provider metadata.'}</p>:items.map(x=><div key={`${text(x.id)}:${String(x.version)}`}>{render(x,reload)}</div>)}
    <div className="core-actions"><button disabled={loading||!previous.length} onClick={()=>{setAfter(previous.at(-1)??null);setPrevious(x=>x.slice(0,-1));}}>Previous mappings</button>
      <button disabled={loading||error||!next} onClick={()=>{setPrevious(x=>[...x,after]);setAfter(next);}}>Next mappings</button></div></>;
}
