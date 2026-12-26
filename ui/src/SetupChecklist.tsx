import {useEffect, useState} from 'react';
import {object, type Api} from './core';

const steps = [
  {name: 'TV provider', next: 'Add your provider’s links.'},
  {name: 'TV guide', next: 'Load the channels and guide from your provider.'},
  {name: 'Recording space', next: 'Choose how much room recordings may use.'}
];

/** Which of the three steps are done, or null while that isn’t known. */
export function useSetup(api: Api, revision = 0) {
  const [done, setDone] = useState<boolean[] | null>(null);
  useEffect(() => {
    let live = true;
    void Promise.all([api('/sources'), api('/find?limit=1'), api('/settings')]).then(([providers, guide, settings]) => {
      const list = object(providers).items, shows = object(guide).items, storage = object(settings);
      if (live && Array.isArray(list) && Array.isArray(shows)) setDone([
        list.some(item => object(item).playlistConfigured === true && object(item).epgConfigured === true),
        shows.length > 0, storage.storageRootApproved === true && storage.storagePolicyApproved === true]);
    }).catch(() => { /* Each part of the page says for itself what could not load. */ });
    return () => { live = false; };
  }, [api, revision]);
  return done;
}

/** What is left to do before the DVR can record. Gone once everything is done. */
export default function SetupChecklist({api, revision = 0, open}: {api: Api; revision?: number; open?: () => void}) {
  const done = useSetup(api, revision);
  if (!done || done.every(Boolean)) return null;
  return <section className="panel setup-checklist" aria-labelledby="setup-checklist-title"><h2 id="setup-checklist-title">{open ? 'Finish setting up' : 'Three steps to your first recording'}</h2>
    <ol>{steps.map((step, i) => <li key={step.name} data-complete={done[i]}>
      <span aria-hidden="true">{done[i] ? '✓' : '○'}</span> <strong>{step.name}</strong><p>{done[i] ? 'Done.' : step.next}</p></li>)}</ol>
    {open && <button type="button" className="primary" onClick={open}>Continue in Settings</button>}
  </section>;
}
