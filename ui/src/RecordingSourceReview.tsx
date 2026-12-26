import {useEffect, useState} from 'react';
import ChannelEditor from './ChannelEditor';
import {identifier, object, text, type Api, type Dict, type Mutate} from './core';

export default function RecordingSourceReview({id,api,mutate,back}:{id:string;api:Api;mutate:Mutate;back:()=>void}) {
  const [channel,setChannel]=useState<Dict|null>();
  const [error,setError]=useState(false), [notice,setNotice]=useState(''), [revision,setRevision]=useState(0);
  useEffect(()=>{
    const controller=new AbortController();
    setChannel(undefined); setError(false);
    void api('/recordings/'+encodeURIComponent(id)+'/content-review/feed',{signal:controller.signal}).then(value=>{
      if (controller.signal.aborted) return;
      const item=object(object(value).channel);
      setChannel(identifier(item.id)?item:null);
    }).catch(()=>{ if(!controller.signal.aborted) setError(true); });
    return ()=>controller.abort();
  },[api,id,revision]);
  return <section><button onClick={back}>Back to recordings</button><h1>Recording source</h1>
    {error?<p role="alert">The DVR can’t show which channel this came from.</p>:channel===undefined?<p role="status">Loading source…</p>:
      channel===null?<p>The DVR can’t tell which copy of the channel this recording came from.</p>:
      <><p>This recording came from this copy of the channel. If it shows the wrong station, set its TV guide to “No guide”.</p>
        <ChannelEditor key={text(channel.id)+'-'+channel.version} channel={channel} api={api} mutate={mutate} recordingReviewId={id}
          reload={async()=>setRevision(n=>n+1)} notify={setNotice}/></>}
    {notice&&<p role="status">{notice}</p>}</section>;
}
