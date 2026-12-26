import { useCallback, useEffect, useRef, useState } from 'react';
import Home from './Home';
import brandMark from './assets/my-dvr-mark.svg';
import CoreFind from './CoreFind';
import CoreGuide from './CoreGuide';
import CoreLibrary from './CoreLibrary';
import RecordingSourceReview from './RecordingSourceReview';
import ApiCredentials from './ApiCredentials';
import ChannelsPage from './ChannelsPage';
import HistoryPage from './HistoryPage';
import ScheduleOutlook from './ScheduleOutlook';
import CleanupReview from './CleanupReview';
import LeftoverFiles from './LeftoverFiles';
import RecordingFlags from './RecordingFlags';
import SettingsPage from './SettingsPage';
import StatusPage from './StatusPage';
import { BookingsProvider } from './RecordButton';
import type { Api, Mutate } from './core';
import { initialTvMode, useTvNavigation } from './tvNavigation';
import './core.css';
import '@fontsource-variable/inter';
import './my-dvr.css';

const primaryNavigation = [
  { path: 'home', label: 'Home' },
  { path: 'guide', label: 'Guide' },
  { path: 'recordings', label: 'Recordings' },
  { path: 'find', label: 'Search' },
] as const;
const recordingListRoute = /^\/recordings(?:\?|$)/;
const libraryReturnRoute = /^\/(?:recordings|upcoming)(?:\?|$)/;

function canonical(value: string): string {
  const url = new URL(value, location.origin);
  if (url.pathname === '/') return url.search ? `/guide${url.search}` : '/home';
  if (url.pathname === '/tv') return `/guide${url.search}`;
  if (url.pathname === '/schedule') return '/upcoming';
  // Watching happens in Plex now; old links to the player and replays open the matching list instead.
  if (/^\/recordings\/[^/]+\/watch$/.test(url.pathname)) return '/recordings';
  if (url.pathname === '/replays' || url.pathname.startsWith('/live/')) return '/guide';
  return `${url.pathname}${url.search}`;
}
export default function CoreApp({ api, mutate, notify, logout, actor }: {
  actor: string; api: Api; mutate: Mutate; notify: (message: string) => void; logout: () => void;
}) {
  const initial = canonical(location.pathname + location.search);
  const [route, setRoute] = useState(initial), [revision, setRevision] = useState(0);
  const [lastFind, setLastFind] = useState(initial.startsWith('/find') ? initial : '/find');
  const menu = useRef<HTMLDetailsElement>(null);
  const routeRef = useRef(route); routeRef.current = route;
  const go = useCallback((value: string, fromLibrary = false) => {
    if (menu.current) menu.current.open = false;
    const next = canonical(value);
    const previous = routeRef.current;
    const finding = new URL(next, location.origin).pathname === '/find';
    const airingReturn = fromLibrary && libraryReturnRoute.test(previous) ? previous :
      new URL(previous, location.origin).pathname === '/find' ? history.state?.airingReturn : undefined;
    history.pushState(finding && airingReturn ? { dvrPrevious: previous, airingReturn } : { dvrPrevious: previous }, '', next);
    routeRef.current = next; setRoute(next);
    if (next.startsWith('/find')) setLastFind(next);
  }, []);
  useEffect(() => {
    history.replaceState(history.state, '', canonical(location.pathname + location.search));
    const back = () => {
      const next = canonical(location.pathname + location.search);
      routeRef.current = next; setRoute(next); if (next.startsWith('/find')) setLastFind(next);
    };
    addEventListener('popstate', back); return () => removeEventListener('popstate', back);
  }, []);
  const changed = useCallback(() => setRevision(n => n + 1), []);
  const path = new URL(route, location.origin).pathname;
  const reviewFeed = new URL(route,location.origin).searchParams.get('recordingFeed');
  const [tvMode, setTvMode] = useState(initialTvMode);
  useTvNavigation(tvMode, route);
  const tab = path === '/upcoming' ? 'recordings' : path.slice(1);
  const findUrl = path === '/find' ? route : lastFind;
  const hasShow = new URL(findUrl, location.origin).searchParams.has('airing');
  const guideSearch = new URL(route, location.origin).searchParams.get('find');
  const airingReturn = history.state?.airingReturn;
  return <div className={tvMode ? "shell core-shell tv-mode" : "shell core-shell"}><aside className="dvr-rail">
    <a className="skip-link" href="#dvr-main">Skip to content</a>
    <div className="brand"><img src={brandMark} width={28} height={28} alt=""/>My DVR</div>
    <nav aria-label="Main navigation">{primaryNavigation.map(({ path: name, label }) =>
      <button key={name} aria-current={tab === name ? 'page' : undefined}
        onClick={() => go(name === 'find' ? lastFind : `/${name}`)}>{label}</button>)}</nav>
    <time className="my-nav-date" dateTime={new Date().toISOString()}>{new Intl.DateTimeFormat(undefined, {weekday: 'short', month: 'short', day: 'numeric'}).format(Date.now())}</time>
    <details className="dvr-more" ref={menu}>
      <summary aria-label="More pages and settings">More</summary>
      <div className="core-secondary">
      <button onClick={() => go('/upcoming')}>Scheduled</button>
      <button aria-current={tab === 'history' ? 'page' : undefined} onClick={() => go('/history')}>History</button>
      <button aria-current={tab === 'channels' ? 'page' : undefined} onClick={() => go('/channels')}>Channels</button>
      <button aria-current={tab === 'settings' ? 'page' : undefined} onClick={() => go('/settings')}><span className="nav-icon" aria-hidden="true">⚙</span>Settings</button>
      <button aria-current={tab === 'health' ? 'page' : undefined} onClick={() => go('/health')}><span className="nav-icon" aria-hidden="true">◉</span>Is everything OK?</button>
      <button aria-pressed={tvMode} onClick={() => setTvMode(!tvMode)}>TV remote mode</button>
      <button onClick={logout}><span className="nav-icon" aria-hidden="true">↪</span>Sign out of DVR</button>
      </div>
    </details>
  </aside><main id="dvr-main" tabIndex={-1}><BookingsProvider api={api} revision={revision}>
    {path === '/home' && <Home api={api} go={go}/>}
    <CoreGuide api={api} mutate={mutate} go={go} active={path === '/guide'} url={route} onChanged={changed}/>
    {path === '/find' && !new URL(findUrl, location.origin).searchParams.has('group') && typeof airingReturn === 'string' && libraryReturnRoute.test(airingReturn) &&
      <button type="button" onClick={() => go(airingReturn)}>
        {recordingListRoute.test(airingReturn) ? 'Back to recordings' : 'Back to scheduled'}
      </button>}
    <CoreFind api={api} url={findUrl} active={path === '/find'} go={go} mutate={mutate} actor={actor} onChanged={changed}/>
    {(path === '/upcoming' || path === '/recordings') && <nav className="my-section-tabs" aria-label="DVR sections">
      <button aria-current={path === '/recordings' ? 'page' : undefined} onClick={() => go('/recordings')}>Saved</button>
      <button aria-current={path === '/upcoming' ? 'page' : undefined} onClick={() => go('/upcoming')}>Scheduled</button>
    </nav>}
    {path === '/upcoming' && <ScheduleOutlook api={api} revision={revision}/>}
    {path === '/upcoming' && <CoreLibrary key="upcoming" api={api} mutate={mutate} kind="upcoming" url={route} go={go} revision={revision} onChanged={changed}/>}
    {path === '/recordings' && <RecordingFlags api={api} mutate={mutate} onChanged={changed}/>}
    {path === '/recordings' && <LeftoverFiles api={api} mutate={mutate}/>}
    {path === '/recordings' && <CleanupReview api={api} mutate={mutate} onDeleted={changed}/>}
    {path === '/recordings' && <CoreLibrary key="recordings" api={api} mutate={mutate} kind="recordings" url={route} go={go} revision={revision}/>}
    {path === '/settings' && reviewFeed && <RecordingSourceReview key={reviewFeed} id={reviewFeed} api={api} mutate={mutate} back={()=>go('/recordings')}/>}
    {path === '/settings' && !reviewFeed && <>{guideSearch !== null
      ? <button onClick={() => go('/find?' + new URLSearchParams({ search: guideSearch }))}>Back to search</button>
      : hasShow && <button onClick={() => go(lastFind)}>Back to the show</button>}<SettingsPage api={api} mutate={mutate} go={go} notify={notify} section={new URL(route, location.origin).searchParams.get('section') ?? undefined}/>
      <details className="my-advanced-settings"><summary>Access for other programs</summary><ApiCredentials key={actor} api={api} mutate={mutate} actor={actor}/></details></>}
    {path === '/health' && <StatusPage api={api} go={go}/>}
    {path === '/history' && <HistoryPage api={api}/>}
    {path === '/channels' && <ChannelsPage api={api} mutate={mutate}/>}
    {!['/home', '/guide', '/find', '/upcoming', '/recordings', '/settings', '/health', '/history', '/channels'].includes(path) && <><h1>Page unavailable</h1><button onClick={() => go('/guide')}>Open guide</button></>}
  </BookingsProvider></main></div>;
}
