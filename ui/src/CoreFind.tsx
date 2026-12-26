import './find.css';
import { useEffect, useRef, useState } from 'react';
import AiringPage from './AiringPage';
import {FollowSeriesButton} from './FollowedSeries';
import ProgrammeDetails from './ProgrammeDetails';
import RecordButton from './RecordButton';
import {MoreResults, PageState, usePage} from './findPages';
import { identifier, rows, text, time } from './core';
import type { Api, Mutate } from './core';
import {cleanChannel} from './Home';
import SonarrShows from './SonarrShows';

const nextBroadcast = new Intl.DateTimeFormat(undefined, { weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });

function readRecentSearches(key: string): string[] {
  try {
    const saved: unknown = JSON.parse(sessionStorage.getItem(key) ?? '[]');
    return Array.isArray(saved) ? saved.filter((value): value is string =>
      typeof value === 'string' && value.trim().length > 0 && value.length <= 200).slice(0, 5) : [];
  } catch { return []; }
}

function EmptyProgrammeSearch({ api, search, openSettings }: { api: Api; search: string; openSettings: () => void }) {
  const [updated, setUpdated] = useState<number>();
  useEffect(() => {
    const controller = new AbortController();
    void api('/sources', { signal: controller.signal }).then(value => {
      if (controller.signal.aborted) return;
      const times = rows(value).filter(source => source.enabled === true)
        .map(source => Date.parse(text(source.lastImportAtUtc))).filter(Number.isFinite);
      setUpdated(times.length ? Math.max(...times) : undefined);
    }).catch(() => {});
    return () => controller.abort();
  }, [api]);
  return <div className="core-empty">
    <p>{search ? 'Nothing in the guide matches this search.' : 'Nothing is in the guide yet.'}</p>
    {updated !== undefined && <p>The guide was last updated <time dateTime={new Date(updated).toISOString()}>{nextBroadcast.format(updated)}</time></p>}
    <button type="button" onClick={openSettings}>Update the guide in Settings</button>
  </div>;
}

const filler = /^(sign ?off|local programming|programming|sports|off air|to be announced|tba|paid programming)$|programming$/i;

/** Search: shows, then the times a show is on, then one airing. */
export default function CoreFind({ api, mutate, url, go, active, actor, onChanged }: {
  actor: string; api: Api; mutate: Mutate; url: string; go: (url: string) => void; active: boolean; onChanged: () => void;
}) {
  const params = new URL(url, location.origin).searchParams;
  const search = params.get('search') ?? '', group = params.get('group') ?? '', airing = params.get('airing') ?? '';
  const fromGuide = params.get('fromGuide') === '1';
  const [input, setInput] = useState(search);
  const recentKey = `dvr.recent-programme-searches:${actor}`;
  const [recent, setRecent] = useState(() => readRecentSearches(recentKey));
  const restoreBack = useRef('');
  useEffect(() => { setInput(search); }, [search]);
  const windowParams = new URLSearchParams();
  for (const key of ['fromUtcMs','toUtcMs']) { const value = params.get(key); if (value) windowParams.set(key,value); }
  const windowQuery = windowParams.toString();
  const groups = usePage(api, active && !group ? `/find?search=${encodeURIComponent(search)}&${windowQuery}` : null);
  // All the times a show is on, also when it was opened from one evening of the guide.
  const airings = usePage(api, active && identifier(group) && !airing ? `/find/groups/${encodeURIComponent(group)}/airings?${fromGuide ? '' : windowQuery}` : null);
  const navigate = (values: { group?: string; airing?: string }, guide = fromGuide) => {
    const next = new URLSearchParams(windowParams); next.set('search',search);
    if (guide) next.set('fromGuide', '1');
    for (const [name, value] of Object.entries(values)) if (value) next.set(name, value);
    go(`/find?${next}`);
  };
  const saveRecent = (titles: string[]) => {
    setRecent(titles);
    try {
      if (titles.length) sessionStorage.setItem(recentKey, JSON.stringify(titles));
      else sessionStorage.removeItem(recentKey);
    } catch { /* Searching is available when browser storage is disabled. */ }
  };
  const runSearch = (query: string) => {
    if (query && query.length <= 200) saveRecent([query, ...recent.filter(title =>
      title.toLowerCase() !== query.toLowerCase())].slice(0, 5));
    if (!group && !windowQuery && query === search) groups.retry();
    else go(`/find?${new URLSearchParams({ search: query })}`);
  };
  useEffect(() => {
    if (!active || !restoreBack.current) return;
    const control = document.getElementById('find-' + restoreBack.current);
    if (control) { restoreBack.current = ''; control.focus(); }
  }, [active, group, airing, groups.data.items, airings.data.items]);
  const back = () => {
    if (fromGuide) go('/guide?focusAiring=' + encodeURIComponent(airing || group));
    else if (airing) {restoreBack.current = 'airing-' + airing; navigate({group});}
    else {restoreBack.current = 'group-' + group; navigate({});}
  };
  const listed = airings.data.items, title = text(listed[0]?.title);

  return <section className="core-find" hidden={!active}>
    {!group && <><h1>Search</h1>
    <form className="core-search" onSubmit={event => {
      event.preventDefault();
      runSearch(input.trim());
    }}>
      <label htmlFor="core-search">Find a show</label><input id="core-search" type="search" placeholder="Title of the show" value={input} onChange={event => setInput(event.target.value)} />
      <button className="primary" type="submit">Search</button>
    </form>
    {active && !input.trim() && <SonarrShows api={api} search={runSearch}/>}
    {!input.trim() && recent.length > 0 && <details className="find-recents">
      <summary>Recent searches</summary>
      <div className="core-actions">
        {recent.map(term => <button type="button" key={term} onClick={() => runSearch(term)}>{term}</button>)}
        <button type="button" onClick={() => saveRecent([])}>Clear recent searches</button>
      </div>
    </details>}
    <h2>{search ? <>Results for “{search}”</> : 'Coming up'}</h2><PageState source={groups}/>
      <div className="find-results">{groups.data.items.filter(item => search || (
        // Browse list: skip filler and stale rows; searching still shows everything.
        !(typeof item.nextStartUtcMs === 'number' && item.nextStartUtcMs < Date.now() - 6 * 3600_000) &&
        !(typeof item.airingCount === 'number' && item.airingCount > 40) && !filler.test(text(item.title).trim())
      )).map(item => {
        const name = text(item.title), id = text(item.id);
        const start = typeof item.nextStartUtcMs === 'number' ? new Date(item.nextStartUtcMs) : null;
        const count = Number(item.airingCount);
        return <button type="button" className="find-result" id={'find-group-' + id} key={id} aria-label={name} aria-describedby={`find-meta-${id}`} onClick={() => navigate({ group: id })}>
          <span className="find-result-copy"><strong>{name}</strong>
            <span className="find-result-meta" id={`find-meta-${id}`}>{start && Number.isFinite(start.getTime()) && <span>Next <time dateTime={start.toISOString()}>{nextBroadcast.format(start)}</time></span>}
              {count > 0 && <span>On {count} time{count === 1 ? '' : 's'}</span>}
            </span>
          </span><span className="find-result-action" aria-hidden="true">→</span>
        </button>;
      })}</div>
      {active && groups.data.catalogueVersion && !groups.loading && !groups.error && !groups.data.items.length &&
        <EmptyProgrammeSearch key={search} api={api} search={search}
          openSettings={() => go('/settings?' + new URLSearchParams({ find: search }))}/>}
      <MoreResults source={groups}/></>}
    {group && <button type="button" className="find-back" onClick={back}><span aria-hidden="true">← </span>{fromGuide ? 'Back to guide' : airing ? 'All times' : 'Search results'}</button>}
    {active && group && !airing && <><PageState source={airings}/>
      {title && <h2>{title}</h2>}
      {listed.length > 0 && <div className="series-offer"><FollowSeriesButton key={group} api={api} airing={text(listed[0].id)} title={text(listed[0].title)} go={go} primary onChanged={onChanged}/>
        <p className="note">Records every new episode from now on. Or pick single showings below.</p></div>}
      {airings.data.catalogueVersion && !airings.loading && !airings.error && listed.length === 0 && <p className="core-empty">It isn’t in the guide any more.</p>}
      {listed.map(item => <article className="core-row find-airing" key={text(item.id)}>
        <div><button type="button" className="find-airing-open" id={'find-airing-' + text(item.id)} onClick={() => navigate({ group, airing: text(item.id) })}>{time(item.startUtcMs, item.endUtcMs)}</button>
          <p className="note">{cleanChannel(text(item.stationName))}</p><ProgrammeDetails programme={item} compact/></div>
        <RecordButton api={api} mutate={mutate} airing={text(item.id)} label={Number(item.startUtcMs) <= Date.now() ? 'Record the rest' : 'Record'} onChanged={onChanged}/>
      </article>)}<MoreResults source={airings}/></>}
    {active && identifier(group) && identifier(airing) && <AiringPage key={airing} api={api} mutate={mutate} group={group} airing={airing} givenFeed={params.get('feed') ?? ''} windowQuery={windowQuery} go={go}
      choose={next => navigate({ group: next, airing: next }, false)} otherTimes={() => go('/find?' + new URLSearchParams({ group: airing }))} onChanged={onChanged}/>}
  </section>;
}
