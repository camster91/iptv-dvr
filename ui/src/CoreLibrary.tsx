import BookingTimes from './BookingTimes';
import FollowedSeries from './FollowedSeries';
import { Fragment, useEffect, useRef, useState } from 'react';
import { cleanChannel } from './Home';
import { identifier, object, text, time, useRows } from './core';
import type { Api, Dict, Mutate } from './core';

const recordingFilters = {
  all: 'All', playable: 'Ready', partial: 'Partial', failed: 'Failed', kept: 'Kept',
  'commercials-removed': 'Commercials removed',
} as const;
type RecordingFilter = keyof typeof recordingFilters;

function hasMedia(item: Dict) {
  return item.has_media === true || item.has_media === 1;
}

function isKept(item: Dict) {
  return item.keep_flag === true || item.keep_flag === 1;
}

function isPlayable(item: Dict) {
  return hasMedia(item) && ['complete', 'partial', 'growing'].includes(text(item.status)) && item.deletion_state === 'none';
}

function matchesFilter(item: Dict, filter: RecordingFilter) {
  if (filter === 'playable') return isPlayable(item);
  if (filter === 'partial') return item.status === 'partial';
  if (filter === 'failed') return item.status === 'failed';
  if (filter === 'kept') return isKept(item);
  if (filter === 'commercials-removed') return isPlayable(item) && item.commercial_state === 'published';
  return true;
}

const recordingDate = new Intl.DateTimeFormat(undefined, { month: 'short', day: 'numeric', year: 'numeric', hour: 'numeric', minute: '2-digit' });

function capturedDuration(seconds: unknown) {
  if (typeof seconds !== 'number' || !Number.isFinite(seconds) || seconds <= 0) return '';
  const total = Math.round(seconds);
  const minutes = Math.floor(total / 60), remainder = total % 60;
  if (minutes >= 60) return `${Math.floor(minutes / 60)} hr ${minutes % 60} min`;
  if (!minutes) return `${remainder} sec`;
  return remainder ? `${minutes} min ${remainder} sec` : `${minutes} min`;
}

const emptyFilterText: Record<RecordingFilter, string> = {
  all: 'No recordings yet.',
  playable: 'No playable recordings yet.',
  partial: 'No incomplete recordings.',
  failed: 'No failed recordings.',
  kept: 'No recordings marked as kept.',
  'commercials-removed': 'No recordings have a cut copy yet.',
};

const schedulePriority = ['recording', 'finalizing', 'scheduled'];
function scheduleOrder(a: Dict, b: Dict) {
  const aPriority = schedulePriority.indexOf(text(a.state)), bPriority = schedulePriority.indexOf(text(b.state));
  const rank = aPriority < 0 ? schedulePriority.length : aPriority;
  const otherRank = bPriority < 0 ? schedulePriority.length : bPriority;
  const dateOrder = Number(a.start_ms) - Number(b.start_ms);
  return rank - otherRank || (aPriority < 0 ? -dateOrder : dateOrder);
}

export default function CoreLibrary({ api, mutate, kind, url, go, revision, onChanged }: {
  api: Api; mutate: Mutate; kind: 'upcoming' | 'recordings'; url: string;
  go: (url: string, fromLibrary?: boolean) => void; revision: number; onChanged?: () => void;
}) {
  const [paging, setPaging] = useState<{ url: string; cursors: string[] }>({ url, cursors: [] });
  const cursors = paging.url === url ? paging.cursors : [];
  const setCursors = (next: string[]) => setPaging({ url, cursors: next });
  const upcoming = kind === 'upcoming';
  const params = new URL(url, location.origin).searchParams;
  const requestedFilter = params.get('filter') ?? '';
  const filter = Object.hasOwn(recordingFilters, requestedFilter) ? requestedFilter as RecordingFilter : 'all';
  const search = (params.get('search') ?? '').slice(0, 120).trim();
  const [draft, setDraft] = useState({ term: search, value: search });
  const searchInput = useRef<HTMLInputElement>(null);
  const query = new URLSearchParams();
  if (!upcoming) {
    query.set('filter', filter);
    if (search) query.set('search', search);
  }
  const cursor = cursors.at(-1);
  if (cursor) query.set('cursor', cursor);
  const historyView = upcoming && params.get('history') === '1';
  if (upcoming && !historyView) query.set('view', 'active');
  const endpoint = upcoming ? '/jobs' : '/recordings';
  const list = useRows(api, query.size ? `${endpoint}?${query}` : endpoint, revision);
  const updateLibrary = (nextFilter: RecordingFilter, nextSearch: string) => {
    const next = new URLSearchParams();
    next.set('tools', '1');
    if (nextSearch) next.set('search', nextSearch);
    if (nextFilter !== 'all') next.set('filter', nextFilter);
    const url = next.size ? `/recordings?${next}` : '/recordings';
    setPaging({ url, cursors: [] });
    go(url);
  };
  const locked = useRef(new Set<string>()), live = useRef(false);
  const libraryHeading = useRef<HTMLHeadingElement>(null);
  const [libraryNotice, setLibraryNotice] = useState('');
  const [pending, setPending] = useState<string[]>([]), [feedback, setFeedback] = useState<Record<string, string>>({});
  useEffect(() => { live.current = true; return () => { live.current = false; }; }, []);
  const openPlex = async (id: string) => {
    if (locked.current.has(id)) return;
    const from = window.location.href;
    locked.current.add(id); setPending([...locked.current]);
    try {
      const { guideUrl } = object(await api(`/recordings/${encodeURIComponent(id)}/plex-live`, { cache: 'no-store' }));
      if (!live.current || window.location.href !== from) return;
      if (typeof guideUrl === 'string' && /^https:\/\/app\.plex\.tv\/desktop\/#!\/live-tv(?:\/[a-f0-9]{40}\/tv\.plex\.providers\.epg\.xmltv%3a\d{1,19})?$/i.test(guideUrl)) {
        window.location.assign(guideUrl);
      } else {
        setFeedback(previous => ({ ...previous, [id]: 'This recording is no longer available on Plex Live TV.' }));
        list.reload();
      }
    } catch {
      if (live.current) setFeedback(previous => ({ ...previous, [id]: 'Couldn’t check Plex Live TV. Try again.' }));
    } finally {
      locked.current.delete(id);
      if (live.current) setPending([...locked.current]);
    }
  };
  const act = async (id: string, path: string, success: string, method: 'POST' | 'DELETE' = 'POST') => {
    if (locked.current.has(id)) return;
    locked.current.add(id); setPending([...locked.current]);
    setFeedback(previous => ({ ...previous, [id]: '' }));
    const leaves = method === 'DELETE' || path.endsWith('/cancel'); // The row goes, so its own message would go with it.
    if (leaves) setLibraryNotice('');
    try {
      await mutate(path, undefined, method);
      if (!live.current) return;
      if (leaves) {
        setLibraryNotice(success); onChanged?.();
        if (document.activeElement === document.body || document.getElementById('library-' + id)?.contains(document.activeElement))
          libraryHeading.current?.focus();
      } else {
        setFeedback(previous => ({ ...previous, [id]: success }));
      }
    } catch {
      if (live.current) setFeedback(previous => ({ ...previous, [id]: method === 'DELETE' ? 'Could not confirm removal. Stop playing it, wait a moment, then try again.' : 'That may not have worked. Check the recording before trying again.' }));
    } finally {
      locked.current.delete(id);
      if (live.current) { setPending([...locked.current]); list.reload(); }
    }
  };
  const [expanded, setExpanded] = useState<string[]>([]);
  const paginated = cursors.length > 0 || list.nextCursor !== null;
  const attentionStates = ['failed', 'partial', 'missed', 'blocked', 'conflict'];
  const needsAttention = (item: Dict) => attentionStates.includes(text(item.status)) && !hasMedia(item);
  const scheduledAll = upcoming ? list.data?.filter(item => historyView ||
    ['scheduled','recording','finalizing'].includes(text(item.state))).sort(scheduleOrder) : undefined;
  // Scheduled: one row per show (next airing first) unless the show is expanded.
  const extraAirings = new Map<string, number>();
  const visible = upcoming ? (historyView ? scheduledAll : scheduledAll?.filter(item => {
    const key = text(item.title).toLowerCase(), seen = extraAirings.has(key);
    extraAirings.set(key, seen ? (extraAirings.get(key) ?? 0) + 1 : 0);
    return !seen || expanded.includes(key) || text(item.state) !== 'scheduled';
  })) : list.data?.filter(item => matchesFilter(item, filter))
    .sort((a, b) => Number(needsAttention(a)) - Number(needsAttention(b)));
  const firstAttention = upcoming ? -1 : visible?.findIndex(needsAttention) ?? -1;
  const showSearch = params.get('tools') === '1' || Boolean(search) || filter !== 'all';
  return <section className="core-library">
    <header className="library-header"><h1 ref={libraryHeading} tabIndex={-1}>{historyView ? 'Recording history' : upcoming ? 'Scheduled' : 'Saved recordings'}</h1>
      {!upcoming && !showSearch && <button className="library-utility" onClick={() => go('/recordings?tools=1')}>Search</button>}
      {!upcoming && showSearch && <button className="library-utility" onClick={() => go('/recordings')}>Back to saved</button>}
    </header>
    {libraryNotice && <p className="core-intent" role="status">{libraryNotice}</p>}
    {upcoming && params.get('series')==='1' && <FollowedSeries api={api} go={go} initiallyOpen/>}
    {!upcoming && showSearch && <div className="library-tools">
      <form className="library-search" role="search" aria-label="Search recordings" onSubmit={event => {
        event.preventDefault();
        const term = String(new FormData(event.currentTarget).get('search') ?? '').trim();
        setDraft({ term, value: term });
        updateLibrary(filter, term);
      }}>
        <label htmlFor="recording-search">Search recordings</label>
        <div>
          <input id="recording-search" name="search" type="search" ref={searchInput} maxLength={120}
            value={draft.term === search ? draft.value : search} onChange={event => setDraft({ term: search, value: event.target.value })}
            placeholder="Programme, episode or channel" />
          <button type="submit">Search library</button>
          {search && <button type="button" onClick={() => {
            setDraft({ term: '', value: '' }); updateLibrary(filter, ''); searchInput.current?.focus();
          }}>Clear search</button>}
        </div>
      </form>
      <label className="library-status-filter">Status
        <select value={filter} onChange={event => updateLibrary(event.target.value as RecordingFilter, search)}>
          {Object.entries(recordingFilters).map(([value,label]) => <option key={value} value={value}>{label}</option>)}
        </select>
      </label>
    </div>}
    {list.error && <p role="alert">{list.error} <button onClick={list.reload}>Try again</button></p>}
    {list.data === null && !list.error && <p role="status">Loading…</p>}
    {visible?.length === 0 && <div className="core-empty">
      <p role="status">{cursor ? 'No recordings on this page.' : upcoming ? 'No upcoming recordings.' :
        search ? 'No recordings match this search and filter.' : emptyFilterText[filter]}</p>
      {!cursor && (upcoming || (!search && filter === 'all')) && <button className="primary" onClick={() => go('/find')}>Find programmes</button>}
    </div>}
    <div className="library-list">{visible?.map((item, index) => {
      const id = text(item.id), state = text(upcoming ? item.state : item.status);
      const media = hasMedia(item), kept = isKept(item), playable = isPlayable(item);
      const removable = !upcoming && ['complete', 'partial', 'failed', 'cancelled', 'missed', 'interrupted'].includes(state)
        && item.deletion_state !== 'deleted';
      const canKeep = !upcoming && (media || kept);
      const futureScheduled = state === 'scheduled' && typeof item.start_ms === 'number' && item.start_ms > Date.now();
      const assemblyQueued = item.reason === 'adjacent-recording-segment-playback';
      const coverageIssue = Number(item.gap_count) > 0 || item.coverage_uncertain === 1 || item.coverage_uncertain === true;
      const title = text(item.title);
      const airingSearch = title.trim().slice(0, 120);
      const canFindAnother = airingSearch && (['failed', 'missed', 'blocked', 'conflict'].includes(state) ||
        (state === 'partial' && (!assemblyQueued || coverageIssue)));
      const labels: Record<string, string> = { scheduled: 'Scheduled', recording: 'Recording now', finalizing: 'Saving recording', complete: 'Complete', partial: Number(item.gap_count) > 0 ? 'Signal was interrupted' : 'Incomplete recording', failed: 'Recording failed', blocked: 'Recording blocked', conflict: 'Recording conflict', cancelled: 'Cancelled', missed: 'Missed airing' };
      const label = !upcoming && assemblyQueued && !coverageIssue ? 'Being put into one file' :
        !upcoming && !media && ['growing', 'scheduled'].includes(state) ? 'Waiting to start' :
        !upcoming && state === 'growing' && media ? 'Recording now' : labels[state] || 'Status needs attention';
      const tone = state === 'failed' ? 'failed' : ['blocked', 'conflict', 'partial', 'missed'].includes(state) ? 'attention' : playable || state === 'recording' ? 'active' : 'neutral';
      const started = typeof item.started_ms === 'number' ? new Date(item.started_ms) : null;
      const duration = upcoming ? '' : capturedDuration(item.captured_seconds);
      const commercialState = !upcoming && playable ? item.commercial_state : undefined;
      const cutDownload = commercialState === 'published' && identifier(id)
        ? `/api/v1/recordings/${encodeURIComponent(id)}/commercial-export` : '';
      const findAnother = canFindAnother && <button data-tv-focus={'find-airing-' + id} type="button" onClick={() => go('/find?' + new URLSearchParams({ search: airingSearch }), true)}>
            Find another airing
          </button>;
      const showKey = title.toLowerCase(), more = upcoming && !historyView ? extraAirings.get(showKey) ?? 0 : 0;
      const gapSeconds = Number(item.gap_seconds ?? item.missing_seconds);
      return <Fragment key={id}>{index === firstAttention && index > 0 && <h2 className="library-section">Needs attention</h2>}
      <article className="library-row" id={'library-' + id} tabIndex={-1} data-attention={needsAttention(item) || undefined}>
        <div className="library-row-details">
        <h2>{title || 'Untitled recording'}</h2>
        <span className="library-status" data-tone={tone}>{label}</span>
        {text(item.episode_subtitle) && <p className="library-episode">{text(item.episode_subtitle)}</p>}
        <div className="library-row-meta">
          {upcoming && text(item.channel_name) && <span>{cleanChannel(text(item.channel_name))}</span>}
          {upcoming ? <span>{time(item.start_ms, item.end_ms)}</span> : started && Number.isFinite(started.getTime()) ? <time dateTime={started.toISOString()}>{recordingDate.format(started)}</time> : null}
          {duration && <span>{duration} saved</span>}
        </div>
        {upcoming && ['failed', 'blocked', 'conflict'].includes(state) && <p>{state === 'failed' && item.reason === 'no-playable-media'
          ? 'No playable video was saved.'
          : 'Check storage and provider settings.'}</p>}
        {!upcoming && state === 'failed' && !media && <p>{item.reason === 'known-provider-slate' ? 'The provider showed its channel-unavailable screen.' : 'This attempt produced no playable video.'}</p>}
        {!upcoming && media && assemblyQueued && <p>Saved video is ready. The DVR finishes the file when nothing is recording.</p>}
        {!upcoming && media && (item.storage_limited === true || item.storage_limited === 1 || item.reason === 'finalization-dvr-quota-exceeded') &&
          <p>{item.storage_limited === true || item.storage_limited === 1
            ? 'The DVR ran out of its recording space partway through, so some minutes are missing.'
            : item.reason === 'finalization-dvr-quota-exceeded'
              ? 'There wasn’t enough recording space to finish the file. The saved video is still here.'
              : null}</p>}
        {!upcoming && (item.feed_fallback_used === true || item.feed_fallback_used === 1) &&
          <p>{item.feed_fallback_saved === true || item.feed_fallback_saved === 1
            ? 'Recorded from a backup copy of the channel.' : 'The DVR tried a backup copy of the channel.'}</p>}
        {!upcoming && Number(item.gap_count) > 0 && <p className="library-gap">{Number.isFinite(gapSeconds) && gapSeconds >= 30
          ? `About ${Math.round(gapSeconds / 60)} min missing or without a picture. The recording was interrupted ${Number(item.gap_count)} time${Number(item.gap_count) === 1 ? '' : 's'}.`
          : `The recording was interrupted ${Number(item.gap_count)} time${Number(item.gap_count) === 1 ? '' : 's'}; some minutes may be missing.`}</p>}
        {more > 0 && <button type="button" className="library-more" onClick={() => setExpanded(x => x.includes(showKey) ? x.filter(k => k !== showKey) : [...x, showKey])}>
          {expanded.includes(showKey) ? 'Show fewer' : `+ ${more} more airing${more === 1 ? '' : 's'} booked`}</button>}
        {!upcoming && assemblyQueued && !coverageIssue && <p className="note">It was recorded in pieces. The DVR joins them by itself as soon as no recording is running or about to start.</p>}
        {!upcoming && item.plex_state === 'delivered' && <p className="note">In your TV library</p>}
        {!upcoming && (item.plex_state === 'copying' || item.plex_state === 'staged') && <p className="note">On its way to your TV library</p>}
        {!upcoming && item.plex_state === 'collision' && <p>Not copied to your TV library: a different file with the same name is already there.</p>}
        {commercialState === 'writing' && <p className="note">Removing commercials…</p>}
        {commercialState === 'published' && <p className="note">Commercial-free copy ready</p>}
        {commercialState === 'marked' && <p className="note">{item.commercial_doubt === 'too-little' ? 'Fewer ads were found than usual, so nothing was cut. The breaks that were found are marked as chapters.'
          : item.commercial_doubt === 'too-much' ? 'More would have been cut than looks right, so nothing was cut. The breaks are marked as chapters.'
          : 'Ad breaks are marked as chapters, so you can skip them.'}</p>}
        {commercialState === 'waiting-storage' && <p>Commercial removal is waiting for space.</p>}
        {commercialState === 'no-cuts' && <p>No ad breaks were found.</p>}
        {(commercialState === 'failed' || commercialState === 'destination-exists') &&
          <p>The ads could not be cut. The full recording is still here.</p>}
        {item.content_review === 'known-provider-slate' && <p>This looks like the provider’s “unavailable” screen, not the show, so it isn’t copied to your TV library.</p>}
        {item.content_review === 'wrong-programme' && <p>Marked as the wrong show, so it isn’t copied to your TV library.</p>}
        {feedback[id] && <p role="status">{feedback[id]}</p>}
        </div>
        <div className="library-row-actions">
          {upcoming && futureScheduled && <button disabled={pending.includes(id)} onClick={() => void act(id, `/jobs/${encodeURIComponent(id)}/cancel`, `${title} won’t be recorded.`)}>Cancel recording</button>}
          {upcoming && state === 'recording' && <button disabled={pending.includes(id)} onClick={() => {
            if (window.confirm('Stop recording now? What was recorded so far is kept.')) void act(id, `/jobs/${encodeURIComponent(id)}/stop`, 'Stopping. What was recorded so far is kept.');
          }}>Stop recording</button>}
          {upcoming && (futureScheduled || state === 'recording') && <div className="library-more">
            <button className="library-utility" type="button" onClick={event => {
              const dialog = event.currentTarget.nextElementSibling;
              if (dialog instanceof HTMLDialogElement) dialog.showModal();
            }}>Change times</button>
            <dialog className="library-manage-dialog" aria-label={'Change times for ' + title}>
              <header><h3>{title}</h3><form method="dialog"><button type="submit">Done</button></form></header>
              <BookingTimes item={item} mutate={mutate} onSaved={list.reload}/>
            </dialog></div>}
          {!upcoming && state === 'growing' && playable && item.plex_live_available === 1 &&
            <div className="library-plex"><button type="button" disabled={pending.includes(id)} onClick={() => void openPlex(id)}>Open Plex Live TV</button>
              <small className="note">Choose DVR Recording in the Plex guide.</small></div>}
          {(upcoming || !playable) && findAnother}
          {(removable || canKeep || cutDownload || (!upcoming && playable)) &&
            <div className="library-more">
              <button className="library-utility" type="button" onClick={event => {
                const dialog = event.currentTarget.nextElementSibling;
                if (dialog instanceof HTMLDialogElement) dialog.showModal();
              }}>Manage</button>
              <dialog className="library-manage-dialog" aria-label={'Manage ' + title}>
                <header><h3>{title || 'Recording'}</h3><form method="dialog"><button type="submit">Done</button></form></header>
                <div>{playable && findAnother}
          {!upcoming && playable && <>
            <button type="button" disabled={pending.includes(id)} onClick={() => {
              const flagged = item.content_review === 'wrong-programme' || item.content_review === 'known-provider-slate';
              void act(id, `/recordings/${encodeURIComponent(id)}/content-review/${flagged ? 'reviewed-ok' : 'wrong-programme'}`,
                flagged ? 'Recording marked correct.' : 'Marked as the wrong show.');
            }}>{item.content_review === 'wrong-programme' || item.content_review === 'known-provider-slate' ? 'Mark recording correct' : 'Wrong show recorded'}</button>
            {item.content_review === 'wrong-programme' && <button type="button" onClick={() => go('/settings?recordingFeed='+encodeURIComponent(id))}>Check which channel this came from</button>}
          </>}
          {cutDownload && <a className="library-download" href={cutDownload} download>Download without commercials</a>}
          {removable && <button type="button" disabled={pending.includes(id)} onClick={event => {
              if (window.confirm('Delete this recording from the DVR? A copy already in your TV library stays there.'))
                { event.currentTarget.closest('dialog')?.close(); void act(id, `/recordings/${encodeURIComponent(id)}`, 'Recording removed.', 'DELETE'); }
            }}>Remove recording</button>}
          {canKeep && <button aria-pressed={kept} aria-description={kept ? 'Never deleted automatically' : 'Never delete this automatically'} disabled={pending.includes(id) || item.deletion_state !== 'none'} onClick={() => void act(id,
            `/recordings/${encodeURIComponent(id)}/${kept ? 'unkeep' : 'keep'}`,
            kept ? 'This recording can be cleaned up automatically again.' : 'The DVR won’t delete this by itself.')}>{kept ? 'Kept' : 'Keep'}</button>}
                </div>
              </dialog>
            </div>}

        </div>
      </article></Fragment>;
    })}</div>
    {paginated && <nav className="core-actions" aria-label={upcoming ? 'Scheduled pages' : 'Recording pages'}>
      <button type="button" disabled={!cursor} onClick={() => setCursors(cursors.slice(0, -1))}>Previous page</button>
      <button type="button" disabled={!list.nextCursor || Boolean(list.error)}
        onClick={() => {
          const next = list.nextCursor;
          if (next) setCursors([...cursors, next]);
        }}>Next page</button>
    </nav>}

    {upcoming && <div className="library-secondary">
      {params.get('series') !== '1' && <button className="library-utility" onClick={() => go('/upcoming?series=1')}>Your series</button>}
      {params.get('series') === '1'
        ? <button className="library-utility" onClick={() => go('/upcoming')}>Back to scheduled</button>
        : <button className="library-utility" onClick={() => go(historyView ? '/upcoming' : '/upcoming?history=1')}>{historyView ? 'Back to scheduled' : 'Recording history'}</button>}
    </div>}
  </section>;
}
