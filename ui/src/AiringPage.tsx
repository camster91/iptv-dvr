import {useEffect, useState} from 'react';
import BackupSources from './BackupSources';
import {FollowSeriesButton} from './FollowedSeries';
import {cleanChannel} from './Home';
import ProgrammeDetails from './ProgrammeDetails';
import RecordButton, {type RecordOptions} from './RecordButton';
import {object, text, time, type Api, type Dict, type Mutate} from './core';
import {MoreResults, PageState, usePage} from './findPages';

/** Too much is on at once: the same episode at other times, ready to pick. */
function OtherShowings({api, airing, choose}: {api: Api; airing: string; choose: (airing: string) => void}) {
  const [items, setItems] = useState<Dict[] | null>(null);
  useEffect(() => {
    const stop = new AbortController();
    void api(`/find/airings/${encodeURIComponent(airing)}/other-showings`, {signal: stop.signal})
      .then(value => { const found = object(value).items; if (!stop.signal.aborted) setItems(Array.isArray(found) ? found.map(object) : []); }).catch(() => { if (!stop.signal.aborted) setItems([]); });
    return () => stop.abort();
  }, [api, airing]);
  if (!items) return null;
  if (!items.length) return <p className="note">No other showing of this episode fits either.</p>;
  return <div role="group" aria-label="Other showings of this episode"><p>This episode is also on when there’s room:</p>
    <div className="core-actions">{items.map(item => <button type="button" key={text(item.airingId)} onClick={() => choose(text(item.airingId))}>
      {time(item.startUtcMs, item.endUtcMs)} · {cleanChannel(text(item.channel))}</button>)}</div></div>;
}

/** One show at one time: what it is, and the buttons to record it or the whole series. */
export default function AiringPage({api, mutate, group, airing, givenFeed, windowQuery, go, choose, otherTimes, onChanged}: {
  api: Api; mutate: Mutate; group: string; airing: string; givenFeed: string; windowQuery: string; go: (url: string) => void;
  choose: (airing: string) => void; otherTimes: () => void; onChanged: () => void;
}) {
  const details = usePage(api, `/find/groups/${encodeURIComponent(group)}/airings/${encodeURIComponent(airing)}?${windowQuery}`);
  const feeds = usePage(api, `/find/airings/${encodeURIComponent(airing)}/feeds?${windowQuery}`);
  const [picked, setPicked] = useState(givenFeed), [before, setBefore] = useState(''), [after, setAfter] = useState(''), [refused, setRefused] = useState('');
  const show = details.data.items.find(item => item.id === airing);
  const usable = feeds.data.items.filter(item => item.guideOnly !== true);
  const best = usable.find(item => item.isRecommended === true && item.enabled === true) ?? usable.find(item => item.enabled === true) ?? usable[0];
  const feed = usable.find(item => item.id === picked) ?? best;
  const over = typeof show?.endUtcMs === 'number' && show.endUtcMs <= Date.now();
  const live = typeof show?.startUtcMs === 'number' && show.startUtcMs <= Date.now() && !over;
  const minutes = (value: string) => value === '' ? undefined : Number(value);
  const options: RecordOptions = {feedId: feed ? text(feed.id) : undefined, minutesBefore: minutes(before), minutesAfter: minutes(after)};
  return <section className="airing-page" aria-label="Show">
    <PageState source={details}/>
    {!details.loading && !details.error && !show && <p>This show isn’t in the guide any more. <button type="button" onClick={otherTimes}>See when else it’s on</button></p>}
    {show && <>
      <h2>{text(show.title)}</h2>
      <p className="find-airtime">{time(show.startUtcMs, show.endUtcMs)}{live && ' · On now'}</p>
      {feed && <p className="note">{cleanChannel(text(feed.name))}</p>}
      <ProgrammeDetails programme={show}/>
      {over ? <p>This showing is over.</p> : <div className="airing-actions">
        <RecordButton key={airing} api={api} mutate={mutate} airing={airing} label={live ? 'Record the rest' : 'Record'} options={options} disabled={!feed && feeds.loading} onRefused={setRefused} onChanged={onChanged}/>
        <FollowSeriesButton key={airing + text(feed?.id)} api={api} airing={airing} title={text(show.title)} feed={feed ? text(feed.id) : undefined} go={go} onChanged={onChanged}/>
      </div>}
      {(refused === 'one-ingest-conflict' || refused === 'court-overlap-limit') && <OtherShowings key={airing} api={api} airing={airing} choose={choose}/>}
      {/storage|quota|reserve/.test(refused) && <button type="button" onClick={() => go('/settings?section=storage')}>Open settings</button>}
      <p><button type="button" onClick={otherTimes}>Other times</button></p>
      {!over && <details className="recording-adjustments"><summary>Channel version and extra time</summary>
        <fieldset className="find-feed-options"><legend>Channel version</legend><PageState source={feeds}/>
          {!feeds.loading && !feeds.error && usable.length === 0 && <p>No version of this channel can record this show.</p>}
          {usable.map(item => <label className="core-choice" key={text(item.id)} data-selected={item.id === feed?.id}>
            <input type="radio" name="physical-feed" checked={item.id === feed?.id} onChange={() => setPicked(text(item.id))}/>
            <span><strong>{text(item.name)}</strong>{' '}<small>{[item.id === best?.id ? 'Best so far' : '', item.enabled === false ? 'Switched off' : '', text(item.language), text(item.advertisedQuality)].filter(Boolean).join(' · ')}</small></span></label>)}
          <MoreResults source={feeds}/></fieldset>
        {feed && <BackupSources key={text(feed.id)} api={api} airing={airing} feed={text(feed.id)}/>}
        <fieldset><legend>Extra time</legend><p className="note">Leave empty for your usual minutes.</p><div className="review-padding">
          <label>Minutes before<input type="number" min={0} max={60} value={before} onChange={event => setBefore(event.target.value)}/></label>
          <label>Minutes after<input type="number" min={0} max={60} value={after} onChange={event => setAfter(event.target.value)}/></label></div></fieldset>
      </details>}
    </>}
  </section>;
}
