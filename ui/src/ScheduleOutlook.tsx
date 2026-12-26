import {useEffect, useState} from 'react';
import {object, text, type Api, type Dict} from './core';

const clock = new Intl.DateTimeFormat(undefined, {weekday: 'short', hour: 'numeric', minute: '2-digit'});
const span = (start: unknown, end: unknown) => `${clock.format(Number(start))} – ${clock.format(Number(end))}`;
export function size(bytes: unknown) {
  const value = Number(bytes);
  if (!Number.isFinite(value) || value < 0) return '—';
  const gb = value / 1024 ** 3;
  if (gb < 0.1) return `${Math.ceil(value / 1024 ** 2)} MB`;
  return gb >= 1000 ? `${(gb / 1024).toFixed(1)} TB` : gb >= 10 ? `${Math.round(gb)} GB` : `${gb.toFixed(1)} GB`;
}

// Overlap warnings and room on disk, shown above the Scheduled list.
export default function ScheduleOutlook({api, revision}: {api: Api; revision: number}) {
  const [data, setData] = useState<Dict | null>(null);
  useEffect(() => {
    const stop = new AbortController();
    void api('/schedule/outlook', {signal: stop.signal}).then(value => setData(object(value))).catch(() => { if (!stop.signal.aborted) setData({}); });
    return () => stop.abort();
  }, [api, revision]);
  if (!data) return null;
  const clashes = Array.isArray(data.clashes) ? data.clashes.map(object) : [];
  const notBooked = Array.isArray(data.notBooked) ? data.notBooked.map(object) : [];
  const disk = object(data.disk);
  const limit = Number(data.streamLimit) || 1;
  const courts = Number(data.courtLimit) || 0;
  const over = clashes.filter(c => c.level === 'over');
  const court = clashes.filter(c => c.level === 'court');
  const overlap = clashes.filter(c => c.level === 'overlap');
  const titles = (c: Dict) => (Array.isArray(c.jobs) ? c.jobs.map(object) : []).map(j => text(j.title)).join(', ');
  return <section className="my-outlook" aria-label="Next 7 days">
    {(over.length > 0 || notBooked.length > 0) && <div role="alert" className="my-outlook-warn">
      <strong>Some shows can’t all be recorded.</strong>
      <p>The DVR can record {limit} show{limit === 1 ? '' : 's'} at a time{courts > 0 && courts < limit ? `, with no more than ${courts} court show${courts === 1 ? '' : 's'} together` : ''}.</p>
      <ul>{over.map((c, i) => <li key={'o' + i}>{span(c.startMs, c.endMs)}: {Number(c.count)} at once — {titles(c)}</li>)}
        {notBooked.map(j => <li key={text(j.id)}>{text(j.title)} ({span(j.startMs, j.endMs)}) wasn’t booked because of a clash</li>)}</ul>
    </div>}
    {court.length > 0 && <div role="status" className="my-outlook-warn"><strong>Too many court shows overlap.</strong>
      <ul>{court.map((c, i) => <li key={i}>{span(c.startMs, c.endMs)}: {titles(c)}</li>)}</ul></div>}
    {overlap.length > 0 && <details className="my-outlook-note"><summary>{overlap.length} time{overlap.length === 1 ? '' : 's'} with more than one recording at once</summary>
      <p>These will record, but each one uses a stream from your provider, so live TV may not play then.</p>
      <ul>{overlap.map((c, i) => <li key={i}>{span(c.startMs, c.endMs)}: {titles(c)}</li>)}</ul>
    </details>}
    {disk.usedBytes !== undefined && <p className="my-outlook-disk">
      Recordings use {size(disk.usedBytes)}{disk.freeBytes != null && `, ${size(disk.freeBytes)} free on the drive`}.{' '}
      {Number(disk.upcomingHours) > 0 && <>The next 7 days need about {size(disk.neededBytes)} ({String(disk.upcomingHours)} h). </>}
      {disk.enough === false && <strong>That’s more than the room left ({size(disk.roomBytes)}). Delete some recordings, or let recordings use more space in Settings.</strong>}
      {disk.enough === true && disk.hoursOfRoom != null && <>Room for about {String(disk.hoursOfRoom)} more {Number(disk.hoursOfRoom) === 1 ? 'hour' : 'hours'}.</>}
    </p>}
  </section>;
}
