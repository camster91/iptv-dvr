import { useEffect, useState } from 'react';
import { object, type Api } from './core';

type Stream = { id: string; kind: string; title: string; channel: string; startedMs: number; megabitsPerSecond: number; waitedSeconds: number; buffering: boolean; idle?: boolean; backup?: boolean };
type Buffering = { id: string; atMs: number; kind: string; title: string; channel: string; seconds: number; switched: boolean };
type Report = { limit: number; used: number; streams: Stream[]; buffering: Buffering[] };

const KINDS: Record<string, string> = {
  recording: 'Recording', plex: 'Playing in Plex', check: 'Checking a channel',
};
const time = (ms: number) => new Date(ms).toLocaleString([], { weekday: 'short', hour: 'numeric', minute: '2-digit' });
const seconds = (value: number) => value < 90 ? `${Math.round(value)} seconds` : `${Math.round(value / 60)} minutes`;
const what = (item: { kind: string; title: string; channel: string }) => item.title && item.kind !== 'check' ? item.title : item.channel || KINDS[item.kind] || 'Stream';

function read(value: unknown): Report {
  const report = object(value);
  if (typeof report.limit !== 'number' || typeof report.used !== 'number' || !Array.isArray(report.streams) || !Array.isArray(report.buffering)) throw Error('invalid-streams');
  return report as unknown as Report;
}

export default function Streams({ api }: { api: Api }) {
  const [report, setReport] = useState<Report>(), [error, setError] = useState(false);
  useEffect(() => {
    const abort = new AbortController();
    let timer: number | undefined;
    const load = async () => {
      try { const next = read(await api('/streams', { signal: abort.signal })); if (!abort.signal.aborted) { setReport(next); setError(false); } }
      catch { if (!abort.signal.aborted) setError(true); }
      if (!abort.signal.aborted) timer = window.setTimeout(load, 5000);
    };
    void load();
    return () => { abort.abort(); window.clearTimeout(timer); };
  }, [api]);

  if (!report) return <section><h2>Streaming now</h2><p role="status">{error ? 'The DVR could not say what is streaming.' : 'Loading…'}</p></section>;
  return <section className="my-streams">
    <h2>Streaming now</h2>
    <p>{report.used} of {report.limit} {report.limit === 1 ? 'connection' : 'connections'} in use.
      {report.used >= report.limit && ' Nothing else can start until one ends. Recordings always go first.'}</p>
    {error && <p role="alert">This may be out of date. Trying again.</p>}
    {report.streams.length > 0 && <div className="list">{report.streams.map(item => <div className="list-row" key={item.id}>
      <div><h3>{what(item)}</h3>
        <p>{[item.idle ? 'Kept ready for Plex for a moment' : item.kind === 'check' && !item.channel ? '' : KINDS[item.kind], item.title && item.kind !== 'check' ? item.channel : '', 'since ' + time(item.startedMs), item.backup ? 'from the backup provider' : '',
          item.megabitsPerSecond > 0 ? `${item.megabitsPerSecond} Mbit/s` : ''].filter(Boolean).join(' · ')}</p>
        {item.waitedSeconds >= 2 && <p>Held up for {seconds(item.waitedSeconds)} so far.</p>}</div>
      <span className="badge">{item.buffering ? 'Buffering' : 'OK'}</span></div>)}</div>}
    <h2>Recent buffering</h2>
    {report.buffering.length === 0 ? <p>None noticed.</p> : <div className="list">{report.buffering.map(item => <div className="list-row" key={item.id}>
      <div><h3>{what(item)}</h3><p>{[KINDS[item.kind], item.title ? item.channel : '', time(item.atMs)].filter(Boolean).join(' · ')}</p></div>
      <span className="badge">{seconds(item.seconds)}{item.switched ? ', switched to another copy' : ''}</span></div>)}</div>}
  </section>;
}
