import {useCallback, useEffect, useState} from 'react';
import {object, text, type Api, type Mutate} from './core';
import {cleanChannel} from './Home';

type Choice = {guideKey: string; guideName: string; reason: string; sure: boolean};
type Match = {channelId: string; channelName: string; sourceName: string; choices: Choice[]};
type Accepted = {channelId: string; channelName: string; guideName: string; applied: boolean};
type Review = {unguided: number; matched: number; sure: number; needsGuideUpdate: boolean; items: Match[]; accepted: Accepted[]};

const list = (value: unknown) => Array.isArray(value) ? value.map(object) : [];
function read(value: unknown): Review {
  const x = object(value);
  return {
    unguided: Number(x.unguided) || 0, matched: Number(x.matched) || 0, sure: Number(x.sure) || 0, needsGuideUpdate: x.needsGuideUpdate === true,
    items: list(x.items).map(i => ({channelId: text(i.channelId), channelName: text(i.channelName), sourceName: text(i.sourceName),
      choices: list(i.choices).map(c => ({guideKey: text(c.guideKey), guideName: text(c.guideName), reason: text(c.reason), sure: c.sure === true}))})),
    accepted: list(x.accepted).map(i => ({channelId: text(i.channelId), channelName: text(i.channelName), guideName: text(i.guideName), applied: i.applied === true}))
  };
}

const problem = (error: unknown) => {
  const code = error instanceof Error ? error.message : '';
  if (code === 'channel-has-bookings') return 'This channel has a recording booked. Cancel it or wait until it’s done, then change the guide.';
  if (code === 'guide-listing-not-found') return 'That guide entry is gone. The list is refreshed.';
  return 'That didn’t work. Try again in a moment.';
};

// Channels the provider sent without TV listings, with the guide entry that looks right for each.
export default function GuideMatches({api, mutate}: {api: Api; mutate: Mutate}) {
  const [review, setReview] = useState<Review | null>(null);
  const [failed, setFailed] = useState(false);
  const [message, setMessage] = useState('');
  const [busy, setBusy] = useState(false);
  const load = useCallback((signal?: AbortSignal) => api('/guide/matches', {signal})
    .then(value => { setReview(read(value)); setFailed(false); })
    .catch(() => { if (!signal?.aborted) setFailed(true); }), [api]);
  useEffect(() => { const stop = new AbortController(); void load(stop.signal); return () => stop.abort(); }, [load]);
  const act = async (run: () => Promise<unknown>, done: (result: unknown) => string) => {
    setBusy(true); setMessage('');
    try { setMessage(done(await run())); } catch (error) { setMessage(problem(error)); }
    await load(); setBusy(false);
  };
  if (failed) return <p role="status">The guide match list could not load. <button type="button" onClick={() => void load()}>Try again</button></p>;
  if (!review || (!review.unguided && !review.accepted.length)) return null;
  const arrives = (applied: boolean) => applied ? 'The listings are in the guide now.' : 'The listings arrive with the next guide update.';
  const path = (id: string) => '/guide/matches/' + encodeURIComponent(id);
  return <details className="my-guide-matches">
    <summary>Channels without TV listings ({review.unguided.toLocaleString()}){review.matched > 0 && ` · ${review.matched.toLocaleString()} possible match${review.matched === 1 ? '' : 'es'}`}</summary>
    <p>The DVR looks for guide entries with the same name, call sign or channel number. Nothing changes until you accept a match.</p>
    {message && <p role="status">{message}</p>}
    {review.needsGuideUpdate && <p>Update the guide once so the DVR can look for matches.</p>}
    {!review.needsGuideUpdate && review.unguided > 0 && review.items.length === 0 && <p>No matches found for the rest. You can still record them by time: open the guide, choose All channels and pick a time.</p>}
    {review.sure > 1 && <button type="button" className="primary" disabled={busy} onClick={() => void act(() => mutate('/guide/matches/accept-sure'), result => {
      const count = Number(object(result).accepted) || 0;
      return `${count} channel${count === 1 ? '' : 's'} matched. New listings arrive with the next guide update.`;
    })}>Accept all {review.sure} sure matches</button>}
    <ul>{review.items.map(item => <li key={item.channelId}>
      <strong>{cleanChannel(item.channelName)}</strong> <span className="my-hint">{item.sourceName}</span>
      <p>{item.choices[0].guideName} <span className="my-badge">{item.choices[0].sure ? 'Sure' : 'Check this'}</span> <span className="my-hint">{item.choices[0].reason}</span></p>
      <div className="core-actions">{item.choices.map((choice, i) => <button key={choice.guideKey} type="button" disabled={busy}
        aria-label={`Use the ${choice.guideName} listings for ${cleanChannel(item.channelName)}`}
        onClick={() => void act(() => mutate(path(item.channelId), {guideKey: choice.guideKey}, 'PUT'), result => `${cleanChannel(item.channelName)} now uses the ${choice.guideName} listings. ${arrives(object(result).applied === true)}`)}>
        {i === 0 ? 'Use these listings' : `Use ${choice.guideName}${item.choices.some((other, j) => j !== i && other.guideName === choice.guideName) ? ` (${choice.guideKey})` : ''} instead`}</button>)}
        <button type="button" disabled={busy} onClick={() => void act(() => mutate(path(item.channelId) + '/dismiss'), () => `${cleanChannel(item.channelName)} won’t be suggested again.`)}>None of these</button>
      </div>
    </li>)}</ul>
    {review.matched > review.items.length && <p className="my-hint">Showing the first {review.items.length}. More appear as you go through them.</p>}
    {review.accepted.length > 0 && <details><summary>Accepted matches ({review.accepted.length})</summary><ul>{review.accepted.map(item => <li key={item.channelId}>
      <strong>{cleanChannel(item.channelName)}</strong> uses {item.guideName}{!item.applied && ' from the next guide update'}{' '}
      <button type="button" disabled={busy} onClick={() => void act(() => mutate(path(item.channelId), undefined, 'DELETE'), () => `${cleanChannel(item.channelName)} is back to how the provider sent it.`)}>Undo</button>
    </li>)}</ul></details>}
  </details>;
}
