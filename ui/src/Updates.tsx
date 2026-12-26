import {useEffect, useRef, useState} from 'react';
import {object, text, type Api, type Dict, type Mutate} from './core';

const refusals: Record<string, string> = {
  'update-by-hand': 'This DVR can’t update itself. The README explains how to do it.',
  'update-not-found': 'That version isn’t there any more. Check again.',
  'update-running': 'An update is already under way.',
  'update-recording-now': 'Something is recording or playing. Update when it has finished.',
  'update-recording-soon': 'A recording starts within 15 minutes. Update when it has finished.',
  'update-no-room': 'There isn’t enough free space on this computer for the update.',
  'update-damaged': 'The download arrived damaged, so it wasn’t used. Try again.',
  'update-download-failed': 'The download didn’t finish. Check the internet connection and try again.',
  'update-folder-not-writable': 'The DVR can’t change the folder it is installed in. Use the installer for this version instead.',
  'update-folder-shared': 'There are many other files in the folder the DVR is installed in. Use the installer for this version instead.',
  'update-check-failed': 'The DVR couldn’t reach GitHub. Check the internet connection and try again.',
};
const refusal = (code: unknown) => refusals[text(code)] ?? 'The update didn’t work. The DVR is still on the version it had.';

function outcome(result: Dict): {text: string; good: boolean} | null {
  const from = text(result.from), to = text(result.to);
  if (typeof result.atMs !== 'number' || Date.now() - result.atMs > 7 * 86400000) return null;
  if (result.state === 'updated') return {good: true, text: `The DVR now runs version ${to}.`};
  if (result.state === 'rolled-back') return {good: false, text: `Version ${to} didn’t work on this computer, so the DVR went back to version ${from} with everything as it was.`};
  return {good: false, text: `Version ${to} couldn’t be installed. The DVR is still on version ${from}.`};
}

function doing(report: Dict): string {
  if (report.step === 'download') return `Downloading… ${typeof report.percent === 'number' ? report.percent : 0}%`;
  if (report.step === 'unpack') return 'Checking the download…';
  return 'Restarting the DVR with the new version. This takes a minute or two. Keep the computer on.';
}

/** Is there a newer version, and if so: one click. If it doesn't work here, the DVR goes back by itself. */
export function UpdatePanel({api, mutate, focus}: {api: Api; mutate: Mutate; focus?: boolean}) {
  const heading = useRef<HTMLHeadingElement>(null);
  const [report, setReport] = useState<Dict | null>(null), [busy, setBusy] = useState(false), [checked, setChecked] = useState(false), [problem, setProblem] = useState('');
  const last = useRef<Dict | null>(null);
  const show = (value: unknown) => { last.current = object(value); setReport(last.current); };
  const running = text(report?.step) !== '', loaded = report !== null;
  useEffect(() => { if (focus && loaded) { heading.current?.focus(); heading.current?.scrollIntoView({block: 'start'}); } }, [focus, loaded]);
  useEffect(() => {
    let live = true;
    api('/app-update').then(value => { if (live) show(value); }).catch(() => { if (live) setProblem('This could not load. Reload the page.'); });
    return () => { live = false; };
  }, [api]);
  useEffect(() => {
    if (!running) return;
    let live = true, asking = false, silent = 0;
    const timer = setInterval(() => {
      if (asking) return;
      asking = true;
      api('/app-update').then(value => { if (live) { silent = 0; setProblem(''); show(value); } }).catch(() => {
        // While it restarts there is nobody to answer. A large library can take minutes to convert.
        if (!live) return;
        setReport({...last.current, step: 'restart'});
        if (++silent === 200) setProblem('The DVR hasn’t come back yet. If this stays, start it again on its own computer.');
      }).finally(() => { asking = false; });
    }, 2000);
    return () => { live = false; clearInterval(timer); };
  }, [api, running]);
  const run = async (path: string, body?: unknown) => {
    setBusy(true); setProblem(''); setChecked(false);
    try { show(await mutate(path, body)); setChecked(true); }
    catch (error) { setProblem(refusal((error as {message?: unknown} | null)?.message)); } finally { setBusy(false); }
  };
  const latest = object(report?.latest), version = text(latest.version), system = text(report?.system), done = report ? outcome(object(report.result)) : null;
  return <section className="panel"><h2 ref={heading} tabIndex={-1}>Updates</h2>
    {report && <p>This is version {text(report.version)}.{version === '' && checked && !running ? ' That is the newest one.' : ''}</p>}
    {report && system === '' && <p className="note">This DVR wasn’t made from a published download, so it doesn’t look for new versions.</p>}
    {done && !running && <p className={done.good ? undefined : 'error'} role="status">{done.text}</p>}
    {running ? <p role="status">{doing(report!)}</p> : version !== '' && <>
      <p><strong>Version {version} is ready.</strong> <a href={text(latest.page)} target="_blank" rel="noreferrer">What’s new</a></p>
      {report?.oneClick === true ? latest.ready === true
        ? <><p><button type="button" className="primary" disabled={busy} onClick={() => void run('/app-update/install', {version})}>Update to version {version}</button></p>
          <p className="note">The DVR is off for a minute or two. Your recordings, settings and bookings stay. If the new version doesn’t work here, the DVR goes back to this one by itself.</p></>
        : <p className="note">Its files are still being added. Check again later.</p>
        : system === 'docker' ? <p>In the folder with compose.yaml, run <code>docker compose pull</code> and then <code>docker compose up -d</code>.</p>
          : system === 'win-x64' ? <p>This DVR can’t replace itself, for example because it runs as a Windows service. Download the new version and follow the steps under “Update” in the README.</p>
            : <p>Download the new version, unpack it and run <code>./install.sh</code> in it. It replaces the old one and keeps your settings.</p>}</>}
    {!running && system !== '' && <p><button type="button" disabled={busy} onClick={() => void run('/app-update/check')}>Check for a new version</button></p>}
    {(problem !== '' || !running && typeof report?.problem === 'string') && <p className="error" role="alert">{problem !== '' ? problem : refusal(report?.problem)}</p>}
  </section>;
}

/** One line on the status page, only when there is something to install. */
export function NewVersion({api, go}: {api: Api; go: (path: string) => void}) {
  const [version, setVersion] = useState('');
  useEffect(() => {
    let live = true;
    api('/app-update').then(value => { if (live) setVersion(text(object(object(value).latest).version)); }).catch(() => undefined);
    return () => { live = false; };
  }, [api]);
  return version === '' ? null : <p>Version {version} is ready. <button type="button" onClick={() => go('/settings?section=updates')}>See the update</button></p>;
}
