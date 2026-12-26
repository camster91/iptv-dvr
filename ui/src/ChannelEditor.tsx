import {useState} from 'react';
import type {FormEvent} from 'react';
import MasterChannel from './MasterChannel';
import {object, text, type Api, type Dict, type Mutate} from './core';

export default function ChannelEditor({channel, api, mutate, reload, notify, recordingReviewId}: {
  channel: Dict;
  api: Api;
  mutate: Mutate;
  reload: () => Promise<void>;
  notify: (message: string) => void;
  recordingReviewId?: string;
}) {
  const originalMode = text(channel.guide_override_state) || 'provider';
  const [mode, setMode] = useState(originalMode);
  const [guideKey, setGuideKey] = useState(text(channel.guide_key));
  const [enabled, setEnabled] = useState(Boolean(channel.enabled));
  const [pending, setPending] = useState(false);
  const guideChanged = mode !== originalMode || (mode === 'manual' && guideKey.trim() !== channel.guide_key);
  const changed = guideChanged || enabled !== Boolean(channel.enabled);

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!changed || pending) return;
    setPending(true);
    try {
      const result = object(await mutate('/channels/' + encodeURIComponent(text(channel.id)), {
        enabled, expectedVersion: channel.version, recordingReviewId,
        guideKey: guideChanged && mode === 'manual' ? guideKey.trim() : null,
        clearGuideKey: guideChanged && mode === 'cleared',
        restoreProviderGuide: guideChanged && mode === 'provider'
      }, 'PATCH'));
      if (result.id !== channel.id || result.version !== Number(channel.version) + 1 ||
          result.guide_override_state !== mode || Boolean(result.enabled) !== enabled)
        throw new Error('channel-update-unconfirmed');
      notify('Channel updated.');
    } catch (error) {
      const failure = object(error);
      notify(object(failure.problem).code === 'recording-source-changed' ? 'The recording source changed. Review the latest source before saving.' : object(failure.problem).code === 'channel-version-changed'
        ? 'The channel changed since you opened it. Review its latest settings before saving.'
        : 'That may not have saved. Check the channel and try again.');
    } finally {
      await reload();
      setPending(false);
    }
  }

  return <form className="channel-editor" onSubmit={save}><fieldset disabled={pending}>
    <div><h3>{text(channel.name)}</h3>
      {channel.guide_conflict===1 && <p role="status">The provider uses this guide ID for two different stations, so the DVR won’t record from this copy of the channel.</p>}
      <label>TV guide<select value={mode} onChange={e=>setMode(e.target.value)}>
        <option value="provider">Use provider guide</option><option value="manual">Use a different guide ID</option>
        <option value="cleared">No guide</option>
      </select></label>
      {mode === 'manual' && <label>Guide ID<input required value={guideKey} onChange={e=>setGuideKey(e.target.value)}/></label>}
      {mode === 'provider' && <p>{channel.suggested_guide_key ? 'Provider guide ID: ' + text(channel.suggested_guide_key) : 'The provider supplied no guide ID.'}</p>}
      <label><input type="checkbox" checked={enabled} onChange={e=>setEnabled(e.target.checked)}/> Enabled for recording</label>
      {!recordingReviewId && <MasterChannel channel={channel} api={api} mutate={mutate} reload={reload} notify={notify} dirty={changed}
        onAssign={key=>{setMode(key?'manual':'cleared');setGuideKey(key);}}/>}
    </div><button disabled={!changed || (mode === 'manual' && !guideKey.trim())}>{pending ? 'Saving…' : 'Save channel'}</button>
  </fieldset></form>;
}
