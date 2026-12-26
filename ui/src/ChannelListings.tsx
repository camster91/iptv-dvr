import ProgrammeDetails from './ProgrammeDetails';
import RecordButton from './RecordButton';
import {text, time, type Api, type Dict, type Mutate} from './core';
import {MoreResults, PageState, usePage} from './findPages';
import {cleanChannel} from './Home';

/** Everything one channel has coming up. */
export default function ChannelListings({api, mutate, id, name, back, open, onChanged}: {
  api: Api; mutate: Mutate; id: string; name: string; back: () => void; open: (show: Dict) => void; onChanged: () => void;
}) {
  const shows = usePage(api, `/guide/channels/${encodeURIComponent(id)}/programmes`);
  return <section aria-label="Channel" className="core-find">
    <button type="button" className="find-back" onClick={back}><span aria-hidden="true">← </span>Back to guide</button>
    <h2>{cleanChannel(name) || 'Channel'}</h2>
    <PageState source={shows}/>
    {shows.data.catalogueVersion && !shows.loading && !shows.error && !shows.data.items.length && <p>This channel has no listings.</p>}
    {shows.data.items.map(show => <article className="core-row find-airing" key={text(show.id)}>
      <div><button type="button" className="find-airing-open" onClick={() => open(show)}>{text(show.title)}</button>
        <p className="note">{time(show.startUtcMs, show.endUtcMs)}</p><ProgrammeDetails programme={show} compact/></div>
      <RecordButton api={api} mutate={mutate} airing={text(show.id)} label={Number(show.startUtcMs) <= Date.now() ? 'Record the rest' : 'Record'} onChanged={onChanged}/>
    </article>)}
    <MoreResults source={shows}/>
  </section>;
}
