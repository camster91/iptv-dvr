import {useState} from 'react';
import {object, text, type Api, type Dict, type Mutate} from './core';
import {count, day, list, momentStop, useReport} from './report';

// What the DVR notices and looks after on its own: warnings, checks, spares and the switches for them.

/** Things that will cost a recording if nobody acts. Shows nothing when all is well. */
export function Warnings({api}: {api: Api}) {
  const {data} = useReport(api, '/health/warnings', 60000);
  const items = list(data?.warnings);
  if (!items.length) return null;
  return <section aria-label="Warnings" className="list my-care">{items.map(item => <div className="list-row" key={text(item.key)}>
    <p>{text(item.text)}</p><span className="badge warn">{item.urgent === true ? 'Act now' : 'Coming up'}</span></div>)}</section>;
}

const lights: Record<string, [string, string]> = {ok: ['OK', 'good'], look: ['Check', 'warn'], bad: ['Fix', 'bad'], off: ['Not used', '']};
const places: Record<string, string> = {'/settings': 'Open settings', '/upcoming': 'Open scheduled', '/recordings': 'Open recordings', '/channels': 'Open channels'};

/** The answer at the top of the status page: one line each for everything a recording depends on. */
export function EverythingOk({api, go}: {api: Api; go: (path: string) => void}) {
  const {data, failed} = useReport(api, '/health/everything', 30000);
  const state = text(data?.state);
  if (failed) return <p className="ok-answer bad" role="alert">The DVR isn’t answering, so this can’t be checked. Anything shown below may be old.</p>;
  if (!data) return <p className="ok-answer">Checking…</p>;
  const lines = list(data.lines), wrong = lines.filter(line => line.state === 'bad').length;
  return <section aria-label="Is everything OK?">
    <p className={`ok-answer ${lights[state]?.[1] ?? ''}`} role="status">{state === 'bad' ? `No. ${count(wrong, 'thing needs', 'things need')} fixing.`
      : state === 'look' ? 'Mostly. Nothing is urgent, but have a look at the lines marked Check.' : 'Yes, everything is OK.'}</p>
    {text(data.line) && <p className="note">{text(data.line)}</p>}
    <div className="list">{lines.map(line => { const [label, tone] = lights[text(line.state)] ?? lights.off, to = text(line.go);
      return <div className="list-row" key={text(line.id)}><div><h3>{text(line.name)}</h3><p>{text(line.text)}</p>
        {places[to] && line.state !== 'ok' && <button type="button" onClick={() => go(to)}>{places[to]}</button>}</div>
        <span className={`badge ${tone}`}>{label}</span></div>; })}</div>
    {text(data.version) && <p className="note">DVR version {text(data.version)}</p>}
  </section>;
}

/** Status page: the nightly check and copy, restarts, guide reach and station clocks. */
export function CareStatus({api}: {api: Api}) {
  const care = useReport(api, '/health/care', 60000).data;
  const guides = list(useReport(api, '/backup-guides', 60000).data?.guides);
  const clocks = list(useReport(api, '/station-clocks').data?.stations).filter(item => Math.abs(Number(item.offsetSeconds)) >= 60);
  const ads = list(useReport(api, '/ad-settings').data?.shows);
  const restarts = Array.isArray(care?.restarts) ? care.restarts.length : Number(care?.restarts) || 0;
  return <section><h2>Looking after itself</h2><div className="list">
    {care && <div className="list-row"><div><h3>Nightly check and copy</h3><p>{typeof care.lastOkMs === 'number'
      ? `The DVR’s records were last checked and copied ${momentStop(care.lastOkMs)}` : 'Done every night, once nothing is recording. The first one hasn’t run yet.'}
      {restarts > 0 && ` The DVR got stuck and restarted itself ${restarts === 1 ? 'once' : restarts + ' times'} recently.`}</p></div>
      <span className={care.error ? 'badge warn' : 'badge'}>{care.error ? 'Check' : typeof care.lastOkMs === 'number' ? 'OK' : 'Waiting'}</span></div>}
    {guides.map(item => <div className="list-row" key={text(item.sourceId)}><div><h3>TV guide from {text(item.name)}</h3>
      <p>{typeof item.throughMs === 'number' ? `Has shows up to ${day(item.throughMs)}.` : 'Has no upcoming shows.'}
        {Number(item.timesCorrected) > 0 && ` ${count(item.timesCorrected, 'show time was', 'show times were')} corrected using a backup guide.`}</p></div>
      <span className={item.onBackup === true ? 'badge warn' : 'badge'}>{item.onBackup === true ? 'Using backup guide' : 'OK'}</span></div>)}
  </div>
  {clocks.length > 0 && <details><summary>{count(clocks.length, 'station runs', 'stations run')} early or late</summary>
    <p>Learned from past recordings. The DVR records a little extra on these stations so nothing is cut off.</p>
    <ul>{clocks.map((item, index) => { const late = Number(item.offsetSeconds), minutes = Math.max(1, Math.round(Math.abs(late) / 60));
      return <li key={index}>{text(item.name)}: shows start about {count(minutes, 'minute')} {late > 0 ? 'late' : 'early'}</li>; })}</ul></details>}
  {ads.length > 0 && <details><summary>How ads are cut from {count(ads.length, 'show')}</summary>
    <p>Set for each show from how its last recordings came out. The full recording always stays.</p>
    <ul>{ads.map((item, index) => <li key={index}>{text(item.title)}: {item.setting === 'thorough' ? 'looks harder, because ads were left in'
      : item.setting === 'gentle' ? 'cuts carefully, because too much was cut before' : 'normal'}{Number(item.keptPercent) > 0 && `. Usually keeps ${Number(item.keptPercent)}% of the recording`}</li>)}</ul></details>}
  </section>;
}

const switches: [string, string, string][] = [
  ['redo', 'Record it again if it went wrong', 'If a recording is broken, cut short or the wrong show, book the next showing of the same episode. Gives up after three tries.'],
  ['clock', 'Allow for stations that run early or late', 'Learn when shows really start on each station and record a little extra there.'],
  ['sonarr', 'Tell Sonarr what’s recorded', 'Once a full episode is in Plex, Sonarr stops looking for that episode, so it isn’t downloaded as well.'],
  ['shrink', 'Make older recordings smaller', 'Recordings over 30 days old are saved again in a smaller format, one at a time, when nothing is recording. The bigger file is kept until you approve deleting it, so space is only freed after that.'],
  ['chapters', 'Mark ads instead of cutting them out', 'Only while “Cut out commercials” is on. The whole recording stays, and each ad break is a chapter you can skip in Plex, Jellyfin or Emby.'],
  ['daily', 'Send one line every morning', 'A short message after nine: whether all is well, and what was recorded. It goes where your alerts go, and nowhere if you haven’t set those up.'],
];
export function HelperSwitches({api, mutate}: {api: Api; mutate: Mutate}) {
  const {data, setData, failed} = useReport(api, '/helpers');
  const [busy, setBusy] = useState(false), [message, setMessage] = useState('');
  const change = async (key: string, enabled: boolean) => {
    setBusy(true); setMessage('');
    try { setData(object(await mutate('/helpers/' + key, {enabled}, 'PUT'))); setMessage('Saved.'); }
    catch { setMessage('That wasn’t saved. Reload the page and try again.'); }
    finally { setBusy(false); }
  };
  return <section className="panel"><h2>What the DVR does on its own</h2>
    {!data ? <p role="status">{failed ? 'These choices could not load. Reload the page.' : 'Loading…'}</p> : switches.map(([key, title, detail]) => <div key={key}>
      <label><input type="checkbox" checked={data[key] === true} disabled={busy} aria-describedby={'helper-' + key} onChange={event => void change(key, event.target.checked)}/> {title}</label>
      <p className="note" id={'helper-' + key}>{detail}</p></div>)}
    {message && <p role="status">{message}</p>}
  </section>;
}

