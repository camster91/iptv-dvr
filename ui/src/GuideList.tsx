import type {KeyboardEvent} from 'react';
import {BookedMark} from './RecordButton';
import {object, text, type Dict} from './core';
import {ChannelMark, cleanChannel} from './Home';

const clock = new Intl.DateTimeFormat(undefined, {hour: 'numeric', minute: '2-digit'});

// With a TV remote, left and right stay in the channel's own row.
function moveInRow(event: KeyboardEvent<HTMLButtonElement>) {
  const step = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0;
  if (!step || !event.currentTarget.closest('.tv-mode')) return;
  const buttons = Array.from(event.currentTarget.parentElement?.querySelectorAll<HTMLButtonElement>('.guide-programme') ?? []);
  const neighbour = buttons[buttons.indexOf(event.currentTarget) + step];
  if (neighbour?.getClientRects().length) { event.preventDefault(); neighbour.focus(); }
}

export default function GuideList({channels, now, open, openChannel, isFavorite, toggleFavorite}: {
  channels: Dict[]; now: number; open: (show: Dict, channel: Dict) => void; openChannel: (channel: Dict) => void;
  isFavorite: (channel: Dict) => boolean; toggleFavorite: (channel: Dict) => void;
}) {
  return <div className="guide-channels">{channels.map(channel => {
    const name = text(channel.name), favorite = isFavorite(channel), shows = (Array.isArray(channel.programmes) ? channel.programmes : []).map(object);
    return <article className="guide-channel" key={text(channel.id)}>
      <header><ChannelMark name={name}/><h2><button type="button" className="guide-channel-name" title={name} onClick={() => openChannel(channel)}>{cleanChannel(name)}</button></h2>
        {channel.standalone !== true && <button type="button" className="guide-star" aria-label={`${favorite ? 'Remove' : 'Add'} ${name} ${favorite ? 'from' : 'to'} favourites`}
          aria-pressed={favorite} onClick={() => toggleFavorite(channel)}>{favorite ? '★' : '☆'}</button>}
      </header>
      <div className="guide-programmes">{shows.length ? shows.map(show => {
        const start = Number(show.startUtcMs), end = Number(show.endUtcMs), live = start <= now && now < end, block = show.timeBlock === true, when = `${clock.format(start)}–${clock.format(end)}`;
        return <button type="button" className="guide-programme" id={'guide-airing-' + text(show.id)} key={text(show.id)} data-tv-focus={'airing-' + text(show.id)} data-on-now={live}
          aria-label={[block ? 'No listings' : text(show.title), text(show.subtitle), when, live ? 'on now' : ''].filter(Boolean).join(', ')}
          onKeyDown={moveInRow} onClick={() => open(show, channel)}>
          <span className="note">{live && <span className="guide-live">On now · </span>}{when}</span>
          <strong>{block ? 'No listings' : text(show.title)}</strong>
          {live && <span className="my-airing-progress" aria-hidden="true"><i style={{width: `${(now - start) / (end - start) * 100}%`}}/></span>}
          {text(show.subtitle) && <span>{text(show.subtitle)}</span>}
          {block ? <span className="note">Record this time</span> : <BookedMark airing={text(show.id)}/>}</button>;
      }) : <div className="my-guide-empty-row"><p>No listings at this time.</p></div>}</div>
    </article>;
  })}</div>;
}
