import {useState} from 'react';
import {object, text, type Api, type Dict, type Mutate} from './core';
import {size} from './ScheduleOutlook';
import {count, day, list, moment, momentStop, useReport} from './report';

const refusals: Record<string, string> = {
  'invalid-source-name': 'Give it a name of up to 100 characters.',
  'backup-provider-streams-invalid': 'Choose between 1 and 4 streams.',
  'backup-provider-same-account': 'That’s the same account as your main provider. A backup needs its own subscription.',
  'playlist-not-configured': 'Paste the playlist link from the backup provider.',
  'backup-guide-limit': 'That’s the most backup guides one provider can have. Remove one first.',
  'provider-not-found': 'Connect your main provider first.',
};
const refusal = (error: unknown) => {
  const problem = object(error);
  if (problem.uncertain === true) return 'The DVR didn’t answer, so this may or may not be saved. Reload the page and check.';
  return refusals[text((error as {message?: unknown} | null)?.message)] ?? 'That wasn’t saved. Check the link and try again.';
};

const downloads: Record<string, string> = {
  'source-auth-rejected': 'It refused access. Check the link and the subscription.',
  'source-http-rejected': 'It refused to send the file.',
  'playlist-empty': 'Its list has no channels in it.',
  'guide-invalid-xml': 'It isn’t a TV guide file the DVR can read.',
  'guide-incomplete-xml': 'The file was cut short.',
  'guide-nearly-empty': 'It came in nearly empty.',
  'metadata-too-large': 'The file is too big to load.',
};
const downloadProblem = (code: unknown) => downloads[text(code)] ?? 'It couldn’t be loaded.';

const backupProblems: Record<string, string> = {
  'backup-folder-missing': 'The backup folder can’t be found. Is the drive connected?',
  'backup-no-room': 'There’s too little room for that.',
  'backup-database-damaged': 'The DVR’s records have a fault, so no backup was made. Restore an earlier one.',
  'backup-other-account': 'That backup was made on another computer or by another user, so its saved links can’t be read here.',
  'backup-unreadable': 'That backup can’t be used. Choose another one.',
  'backup-not-found': 'That backup isn’t there any more. Reload the page.',
  'restart-recording-now': 'Something is recording or playing. Restore when it has finished.',
};

/** Settings page: copies of the settings and database, by hand or every night, and going back to one. */
export function OwnBackupsPanel({api, mutate}: {api: Api; mutate: Mutate}) {
  const {data, setData, failed} = useReport(api, '/own-backups', 60000);
  const [busy, setBusy] = useState(false), [message, setMessage] = useState('');
  const items = list(data?.items);
  const problem = (code: unknown) => backupProblems[text(code)] ?? 'The backup wasn’t made. Check the folder and try again.';
  const now = async () => {
    setBusy(true); setMessage('Making a backup…');
    try { setData(object(await mutate('/own-backups'))); setMessage('Backup made.'); }
    catch (error) { setMessage(problem((error as {message?: unknown} | null)?.message)); }
    finally { setBusy(false); }
  };
  const restore = async (item: Dict) => {
    if (!confirm(`Go back to the backup of ${moment(item.madeMs)}?\n\nSettings, bookings and series become what they were then. No recordings are deleted, but ones made since then won’t be listed in the DVR. A backup of how things are now is made first, so you can undo this. The DVR then restarts.`)) return;
    setBusy(true); setMessage('Restoring. This can take a few minutes…');
    try { await mutate('/own-backups/restore', {name: text(item.name)}); }
    catch (error) {
      const code = text((error as {message?: unknown} | null)?.message);
      setMessage(backupProblems[code] ?? 'The DVR didn’t confirm that. Reload the page and check.'); setBusy(false); return;
    }
    setMessage('Restarting…');
    await new Promise(done => setTimeout(done, 4000));
    for (let tries = 0; tries < 90; tries++) {
      try { if ((await fetch('/api/v1/setup', {cache: 'no-store'})).ok) { location.reload(); return; } } catch { /* Not back yet. */ }
      await new Promise(done => setTimeout(done, 1000));
    }
    setMessage('The DVR hasn’t come back yet. Reload this page in a minute.'); setBusy(false);
  };
  return <section className="panel"><details><summary>Backups{items.length ? ` (${items.length})` : ''}</summary>
    {!data ? <p role="status">{failed ? 'This could not load. Reload the page.' : 'Loading…'}</p> : <>
      {!data.folder ? <p className="note">One click saves your settings, bookings and series, so you can go back to them later. The last {Number(data.keptByHand)} are kept on this computer. For a backup every night, on another drive, choose a backup folder under DVR settings, This DVR. Recordings aren’t included.</p>
        : <p className="note">Settings, bookings and series are saved in <span style={{overflowWrap: 'anywhere'}}>{text(data.folder)}</span>{items.length ? ' every night' : ''}. {items.length ? '' : 'The first backup is made tonight. '}The last {Number(data.kept)} days are kept. Recordings aren’t included.</p>}
        {data.folder && data.folderFound !== true ? <p className="error">{backupProblems['backup-folder-missing']}</p> : !!data.error && <p className="error">The last backup failed. {problem(data.error)}</p>}
        {typeof data.restoredMs === 'number' && <p>Last restored {momentStop(data.restoredMs)}</p>}
        {items.length > 0 && <ul>{items.map(item => <li key={text(item.name)}>{moment(item.madeMs)} · {size(item.bytes)}{' '}
          <button type="button" disabled={busy} onClick={() => void restore(item)}>Restore</button></li>)}</ul>}
        <p><button type="button" className="primary" disabled={busy || !!data.folder && data.folderFound !== true} onClick={() => void now()}>Back up now</button></p></>}
    {message && <p role="status">{message}</p>}
  </details></section>;
}

export function BackupProviderPanel({api, mutate}: {api: Api; mutate: Mutate}) {
  const {data, setData, failed} = useReport(api, '/backup-provider');
  const [busy, setBusy] = useState(false), [message, setMessage] = useState('');
  const run = async (work: () => Promise<unknown>, done: string) => {
    setBusy(true); setMessage('');
    try { setData(object(await work())); setMessage(done); return true; } catch (error) { setMessage(refusal(error)); return false; } finally { setBusy(false); }
  };
  const save = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = event.currentTarget, values = new FormData(form), link = String(values.get('link') ?? '').trim();
    if (await run(() => mutate('/backup-provider', {name: String(values.get('name') ?? '').trim(), playlistUrl: link || null, streams: Number(values.get('streams'))}, 'PUT'), 'Backup provider saved.'))
      { const input = form.elements.namedItem('link'); if (input instanceof HTMLInputElement) input.value = ''; }
  };
  const known = data?.configured === true;
  return <section className="panel"><details><summary>Backup provider{known ? ': ' + text(data?.name) : ' (optional)'}</summary>
    <p className="note">A second TV subscription, used only when no copy of a channel from your main provider works. It has its own stream limit.</p>
    {!data ? <p role="status">{failed ? 'This could not load. Reload the page.' : 'Loading…'}</p> : <>
      {known && <p>{data.error ? downloadProblem(data.error) + ' ' : ''}{typeof data.checkedMs === 'number' ? `${count(data.channels, 'channel')}, checked ${momentStop(data.checkedMs)}` : data.error ? '' : 'Its channel list loads within a few minutes.'}
        {typeof data.expiresMs === 'number' && ` Paid up to ${day(data.expiresMs)}.`}{Number(data.uses) > 0 && ` Used ${count(data.uses, 'time')}, last on ${momentStop(data.lastUsedMs)}`}</p>}
      <form key={text(data.name) + data.streams} onSubmit={event => void save(event)}>
        <label htmlFor="spare-name">Name</label><input id="spare-name" name="name" required maxLength={100} defaultValue={text(data.name)}/>
        <label htmlFor="spare-link">Playlist link</label><input id="spare-link" name="link" type="password" autoComplete="off" required={!known} placeholder={known ? 'Saved. Leave empty to keep it' : 'https://'}/>
        <label htmlFor="spare-streams">Streams it allows at once</label><select id="spare-streams" name="streams" defaultValue={String(data.streams ?? 1)}>{[1, 2, 3, 4].map(n => <option key={n}>{n}</option>)}</select>
        <p><button className="primary" disabled={busy}>Save backup provider</button>{' '}
          {known && <button type="button" disabled={busy} onClick={() => { if (confirm('Stop using this backup provider? Its saved link is removed. Recordings stay.')) void run(() => mutate('/backup-provider', undefined, 'DELETE'), 'Backup provider removed.'); }}>Remove</button>}</p>
      </form></>}
    {message && <p role="status">{message}</p>}
  </details></section>;
}

export function BackupGuidesPanel({api, mutate}: {api: Api; mutate: Mutate}) {
  const {data, setData, failed} = useReport(api, '/backup-guides');
  const sources = list(useReport(api, '/sources').data?.items);
  const [busy, setBusy] = useState(false), [message, setMessage] = useState('');
  const items = list(data?.items);
  const run = async (work: () => Promise<unknown>, done: string) => {
    setBusy(true); setMessage('');
    try { setData(object(await work())); setMessage(done); return true; } catch (error) { setMessage(refusal(error)); return false; } finally { setBusy(false); }
  };
  const add = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = event.currentTarget, values = new FormData(form);
    if (await run(() => mutate('/backup-guides', {sourceId: String(values.get('source')), name: String(values.get('name')).trim(), url: String(values.get('link')).trim()}), 'Backup guide added. It’s used from the next guide update.')) form.reset();
  };
  return <section className="panel"><details><summary>Backup TV guides{items.length ? ` (${items.length})` : ' (optional)'}</summary>
    <p className="note">Extra guides fill in shows your provider’s guide is missing and correct wrong times. If the main guide stops working, these take over.</p>
    {!data ? <p role="status">{failed ? 'This could not load. Reload the page.' : 'Loading…'}</p> : <>
      {items.length > 0 && <ul>{items.map(item => <li key={text(item.id)}><strong>{text(item.name)}</strong> · {item.error ? downloadProblem(item.error) : typeof item.lastOkMs === 'number'
        ? `matches ${count(item.stations, 'station')}, filled in ${count(item.filled, 'show')}, updated ${moment(item.lastOkMs)}` : 'waiting for the next guide update'}{' '}
        <button type="button" disabled={busy} onClick={() => { if (confirm(`Stop using “${text(item.name)}”?`)) void run(() => mutate('/backup-guides/' + encodeURIComponent(text(item.id)), undefined, 'DELETE'), 'Backup guide removed.'); }}>Remove</button></li>)}</ul>}
      {sources.length === 0 ? <p>Connect your main provider first.</p> : <form onSubmit={event => void add(event)}>
        {sources.length === 1 ? <input type="hidden" name="source" value={text(sources[0].id)}/> : <><label htmlFor="guide-source">For</label>
          <select id="guide-source" name="source">{sources.map(item => <option key={text(item.id)} value={text(item.id)}>{text(item.name)}</option>)}</select></>}
        <label htmlFor="guide-name">Name</label><input id="guide-name" name="name" required maxLength={100}/>
        <label htmlFor="guide-link">TV guide link</label><input id="guide-link" name="link" type="password" autoComplete="off" required placeholder="https://"/>
        <p><button className="primary" disabled={busy}>Add backup guide</button></p>
      </form>}</>}
    {message && <p role="status">{message}</p>}
  </details></section>;
}
