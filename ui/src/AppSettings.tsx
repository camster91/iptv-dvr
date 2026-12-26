import {useEffect, useState} from 'react';
import {object, text, type Api, type Dict, type Mutate} from './core';

type Field = {key: string; title: string; note?: string; kind: 'text' | 'secret' | 'number' | 'switch'; least?: number; most?: number};
const groups: {title: string; fields: Field[]}[] = [
  {title: 'Recording', fields: [
    {key: 'MediaRoot', title: 'Recording folder', kind: 'text', note: 'The full path of a folder the DVR can use. Choose it before your first recording.'},
    {key: 'MaxConcurrentIngests', title: 'Streams your provider allows at once', kind: 'number', least: 1, most: 10, note: 'Watching and recording both count. Your provider can tell you the number.'},
    {key: 'MinutesBefore', title: 'Start this many minutes early', kind: 'number', least: 0, most: 60},
    {key: 'MinutesAfter', title: 'Keep going this many minutes after the end', kind: 'number', least: 0, most: 60, note: 'Shows often start or end a little off. When two recordings need the same stream, the extra time is dropped.'},
    {key: 'RemoveCommercials', title: 'Cut out commercials', kind: 'switch', note: 'Needs Comskip on this computer. The original recording is kept until the copy has been checked.'}]},
  {title: 'TV provider', fields: [
    {key: 'AutomaticGuideRefreshEnabled', title: 'Keep the TV guide up to date by itself', kind: 'switch'},
    {key: 'AllowHttpProviders', title: 'Allow links that start with http', kind: 'switch', note: 'These links aren’t encrypted, so others on the way can see your provider login. Turn this on only if your provider has no https link.'},
    {key: 'AllowHomeNetworkProviders', title: 'Allow a provider in my home network', kind: 'switch', note: 'For a tuner box or a playlist tool on another device at home.'}]},
  {title: 'Plex, Jellyfin or Emby', fields: [
    {key: 'PlexExportRoot', title: 'Library folder', kind: 'text', note: 'Finished recordings are copied here. Add the same folder to a TV library in Plex, Jellyfin or Emby.'},
    {key: 'MediaServerUrl', title: 'Jellyfin or Emby address', kind: 'text', note: 'For example http://localhost:8096. Leave empty if you use Plex.'},
    {key: 'MediaServerKey', title: 'Jellyfin or Emby API key', kind: 'secret', note: 'Made in its dashboard, under API keys. The DVR uses it to say that there is a new recording.'},
    {key: 'PlexServerUrl', title: 'Plex address', kind: 'text', note: 'Leave this alone when Plex runs on this computer.'},
    {key: 'PlexToken', title: 'Plex token', kind: 'secret', note: 'Only needed when Plex runs on another device or the DVR can’t find the token by itself.'},
    {key: 'PlexSeesFolderAs', title: 'What Plex calls that folder', kind: 'text', note: 'Only needed when Plex runs on another device or in Docker and knows the folder by another path.'},
    {key: 'PlexLibraryFolder', title: 'Folder your shows end up in', kind: 'text', note: 'Only needed when something else moves finished shows out of the library folder. Enter the folder that is in your Plex library.'},
    {key: 'PlexTunerPort', title: 'Port for live TV', kind: 'number', least: 0, most: 65535, note: '0 turns it off. With 18747, for example, you can add this device in Plex under Live TV & DVR, or in Jellyfin and Emby as an HDHomeRun tuner.'}]},
  {title: 'Sonarr', fields: [
    {key: 'SonarrUrl', title: 'Sonarr address', kind: 'text', note: 'Optional. The DVR can then record shows Sonarr is still missing.'},
    {key: 'SonarrApiKey', title: 'Sonarr API key', kind: 'secret', note: 'In Sonarr: Settings, General.'}]},
  {title: 'Alerts', fields: [
    {key: 'TelegramBotToken', title: 'Telegram bot token', kind: 'secret', note: 'Write to @BotFather in Telegram to make a bot. It gives you this token.'},
    {key: 'TelegramChatId', title: 'Telegram chat ID', kind: 'text', note: 'Send your new bot a message first. @userinfobot tells you your ID.'},
    {key: 'AlertWebhook', title: 'Discord or other web address', kind: 'secret', note: 'In Discord: channel settings, Integrations, Webhooks. Slack, ntfy and Home Assistant work too.'}]},
  {title: 'This DVR', fields: [
    {key: 'AllowOtherDevices', title: 'Open the DVR from other devices at home', kind: 'switch', note: 'You still sign in with your DVR account. Devices elsewhere are refused, so don’t forward this port on your router.'},
    {key: 'PublicOrigin', title: 'Address for use away from home', kind: 'text', note: 'Optional. A secure https address from Tailscale or a Cloudflare tunnel, such as https://my-pc.tail1234.ts.net. The README explains the steps.'},
    {key: 'TimeZone', title: 'Time zone', kind: 'text', note: 'Leave empty to use the time zone of this computer.'},
    {key: 'BackupFolder', title: 'Backup folder', kind: 'text', note: 'The full path of a folder, best on another drive. Every night the DVR saves its settings, bookings and series there. Recordings aren’t included.'},
    {key: 'CheckForUpdates', title: 'Look for new versions once a day', kind: 'switch', note: 'Asks GitHub which version is the newest. Nothing about you or your DVR is sent, and nothing is installed until you say so.'}]}
];
const titles = Object.fromEntries(groups.flatMap(group => group.fields.map(field => [field.key, field.title])));

function refusal(error: unknown): string {
  const code = error instanceof Error ? error.message : '';
  if (code.startsWith('setting-invalid:')) return `Check “${titles[code.slice(16)] ?? 'your entries'}”. That value can’t be used.`;
  return ({
    'setting-locked': 'That setting was fixed when the DVR was started, so it can’t be changed here.',
    'media-folder-in-use': 'There are recordings in the current folder, so it can’t be changed any more.',
    'plex-folder-overlaps': 'The library folder and the recording folder can’t be inside each other. Choose separate folders.',
    'backup-folder-in-recordings': 'The backup folder can’t be inside the recording folder. Choose another one.',
    'folder-not-writable': 'The DVR can’t save files in that folder. Check the path and who may use it.',
    'port-in-use': 'Another program, or this DVR itself, already uses that port. Choose another number for the live TV port, such as 18750.',
    'restart-recording-now': 'Something is recording or playing. Restart when it has finished.'
  } as Record<string, string>)[code] ?? 'The DVR didn’t confirm that. Reload the page and check.';
}

/** Everything a new owner chooses about this DVR. Most of it takes effect after a restart. */
export default function AppSettings({api, mutate}: {api: Api; mutate: Mutate}) {
  const [data, setData] = useState<Dict | null>(null), [failed, setFailed] = useState(false);
  const [edits, setEdits] = useState<Record<string, string | boolean>>({});
  const [busy, setBusy] = useState(false), [message, setMessage] = useState(''), [problem, setProblem] = useState('');
  useEffect(() => {
    let live = true;
    api('/app-settings').then(value => { if (live) setData(object(value)); }).catch(() => { if (live) setFailed(true); });
    return () => { live = false; };
  }, [api]);
  const items = object(data?.items), found = object(data?.found);
  const saved = (key: string) => object(items[key]).set === true;
  const alerts = saved('AlertWebhook') || saved('TelegramBotToken') && saved('TelegramChatId');
  const run = async (work: () => Promise<void>) => {
    setBusy(true); setMessage(''); setProblem('');
    try { await work(); } catch (error) { setProblem(refusal(error)); } finally { setBusy(false); }
  };
  const save = (event: React.FormEvent) => {
    event.preventDefault();
    void run(async () => {
      const changes = Object.fromEntries(Object.entries(edits).map(([key, value]) => {
        const field = groups.flatMap(group => group.fields).find(one => one.key === key);
        return [key, field?.kind === 'number' && value !== '' ? Number(value) : value];
      }));
      const report = object(await mutate('/app-settings', changes, 'PUT'));
      setData(report); setEdits({}); setMessage(report.restartNeeded === true ? 'Saved. Restart the DVR to use the changes.' : 'Saved.');
    });
  };
  const testAlert = () => void run(async () => {
    const {problem} = object(await mutate('/alerts/test'));
    if (typeof problem === 'string') setProblem(problem); else setMessage('Sent. Check your phone or chat.');
  });
  const restart = () => void run(async () => {
    await mutate('/app-settings/restart');
    setMessage('Restarting…');
    await new Promise(done => setTimeout(done, 4000));
    for (let tries = 0; tries < 60; tries++) {
      try { if ((await fetch('/api/v1/setup', {cache: 'no-store'})).ok) { location.reload(); return; } } catch { /* Not back yet. */ }
      await new Promise(done => setTimeout(done, 1000));
    }
    setMessage(''); setProblem('The DVR hasn’t come back yet. Reload this page in a minute.');
  });
  const input = (field: Field) => {
    const item = object(items[field.key]), id = 'app-' + field.key, locked = item.locked === true, note = id + '-note';
    const saved = item.value == null ? '' : String(item.value), edit = edits[field.key];
    const change = (value: string | boolean) => setEdits(now => ({...now, [field.key]: value}));
    const shared = {id, disabled: locked, 'aria-describedby': field.note || locked ? note : undefined};
    return <div key={field.key}>
      {field.kind === 'switch'
        ? <label><input {...shared} type="checkbox" checked={edit === undefined ? saved === 'true' : edit === true} onChange={event => change(event.target.checked)}/> {field.title}</label>
        : <><label htmlFor={id}>{field.title}</label>
          <input {...shared} type={field.kind === 'secret' ? 'password' : field.kind} autoComplete="off" spellCheck={false} min={field.least} max={field.most}
            placeholder={field.kind === 'secret' && item.set === true ? 'Saved. Type a new one to replace it.' : field.key === 'TimeZone' ? text(data?.timeZone) : undefined}
            value={edit === undefined ? saved : String(edit)} onChange={event => change(event.target.value)}/></>}
      {(field.note || locked) && <p className="note" id={note}>{locked ? 'Fixed when the DVR was started.' : field.note}</p>}
    </div>;
  };
  return <section className="panel"><h2>DVR settings</h2>
    {!data ? <p role="status">{failed ? 'These settings could not load. Reload the page.' : 'Loading…'}</p> : <>
      {(found.ffmpeg !== true || found.ffprobe !== true) && <p className="error" role="alert">ffmpeg isn’t on this computer yet. The DVR can’t record without it. Install ffmpeg, then restart the DVR.</p>}
      <form onSubmit={save}><fieldset disabled={busy}>
        {groups.map(group => <details key={group.title} open={group.title === 'Recording' || undefined}><summary>{group.title}</summary>{group.fields.map(input)}
          {group.title === 'Recording' && found.comskip !== true && <p className="note">Comskip isn’t on this computer, so commercials can’t be cut out yet.</p>}
          {group.title === 'Alerts' && <><p className="note">You get a message when a recording fails or something needs you, and a summary every Sunday morning.</p>
            <p><button type="button" disabled={!alerts || group.fields.some(field => field.key in edits)} onClick={testAlert}>Send a test</button>
              {group.fields.some(field => field.key in edits) && <span className="note"> Save first.</span>}</p></>}
          {group.fields.some(field => field.key === 'PlexToken') && !saved('MediaServerUrl') && <p className="note">{found.plexToken === true ? 'The DVR can sign in to Plex.' : 'The DVR has no Plex token yet, so Plex finds new recordings on its own schedule.'}</p>}</details>)}
        <p className="note">Your settings and account are kept in <span style={{overflowWrap: 'anywhere'}}>{text(data.dataFolder)}</span></p>
        <p><button className="primary" disabled={Object.keys(edits).length === 0}>{busy ? 'One moment…' : 'Save settings'}</button>{' '}
          {data.restartNeeded === true && <button type="button" onClick={restart}>Restart the DVR</button>}</p>
      </fieldset></form></>}
    {problem && <p className="error" role="alert">{problem}</p>}
    {message && <p role="status">{message}</p>}
  </section>;
}
