import {BookedMark} from './RecordButton';
import {identifier, object, text, type Dict} from './core';
import {cleanChannel} from './Home';
import {placement, slotsFrom, SPAN} from './guideTimes';

const clock = new Intl.DateTimeFormat(undefined, {hour: 'numeric', minute: '2-digit'});

export default function GuideGrid({channels, from, now, open, openChannel}: {
  channels: Dict[]; from: number; now: number; open: (show: Dict, channel: Dict) => void; openChannel: (channel: Dict) => void;
}) {
  const to = from + SPAN, nowLine = placement(now, now + 1, from, to);
  return <div className="my-grid-table" role="table" aria-label={`Shows from ${clock.format(from)} to ${clock.format(to)}`}>
    <div className="my-grid-row my-grid-head" role="row">
      <div className="my-grid-channel" role="columnheader">Channel</div>
      <div className="my-grid-times" role="columnheader">{slotsFrom(from).map(slot =>
        <span key={slot} style={{left: `${(slot - from) / SPAN * 100}%`}}>{clock.format(slot)}</span>)}</div>
    </div>
    {channels.map(channel => {
      const shows = (Array.isArray(channel.programmes) ? channel.programmes : []).map(object);
      return <div className="my-grid-row" role="row" key={text(channel.id)}>
        <div className="my-grid-channel" role="rowheader"><button type="button" title={text(channel.name)} onClick={() => openChannel(channel)}>{cleanChannel(text(channel.name))}</button></div>
        <div className="my-grid-cells" role="cell">
          {nowLine && <span className="my-grid-now" style={{left: `${nowLine.left}%`}} aria-hidden="true"/>}
          {shows.map(show => {
            const start = Number(show.startUtcMs), end = Number(show.endUtcMs), place = placement(start, end, from, to), block = show.timeBlock === true;
            if (!place || !block && !identifier(show.id)) return null;
            const live = start <= now && now < end, title = block ? 'No listings' : text(show.title);
            const when = `${clock.format(start)}–${clock.format(end)}`;
            return <button type="button" key={text(show.id)} id={'guide-airing-' + text(show.id)} data-tv-focus={'airing-' + text(show.id)} className="my-grid-show" data-on-now={live} data-short={place.width < 9}
              style={{left: `${place.left}%`, width: `${place.width}%`}} title={[title, text(show.subtitle), when].filter(Boolean).join(' · ')}
              aria-label={`${title}, ${when}${live ? ', on now' : ''}`} onClick={() => open(show, channel)}>
              <strong>{place.clippedStart ? '‹ ' : ''}{title}</strong>
              <span>{clock.format(start)} <BookedMark airing={text(show.id)}/></span>
            </button>;
          })}
          {!shows.length && <p className="my-grid-empty">No listings</p>}
        </div>
      </div>;
    })}
  </div>;
}
