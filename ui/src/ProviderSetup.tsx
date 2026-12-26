import { useEffect, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import {guideFor, linksFromLogin} from './providerLinks';
import './provider-setup.css';

type Source = { id: string; name: string; enabled: boolean; playlistConfigured: boolean; epgConfigured: boolean };
type Props = {
  api: (path: string) => Promise<unknown>;
  mutate: (path: string, body?: unknown) => Promise<unknown>;
  onImported: () => Promise<unknown>;
  openGuide: () => void;
};
function source(value: unknown): Source | null {
  if (!value || typeof value !== 'object') return null;
  const x = value as Record<string, unknown>;
  return typeof x.id === 'string' && x.id.trim() && typeof x.name === 'string' &&
    typeof x.enabled === 'boolean' && typeof x.playlistConfigured === 'boolean' && typeof x.epgConfigured === 'boolean'
    ? { id: x.id, name: x.name, enabled: x.enabled, playlistConfigured: x.playlistConfigured, epgConfigured: x.epgConfigured } : null;
}
function sources(value: unknown): Source[] {
  if (!value || typeof value !== 'object' || !Array.isArray((value as { items?: unknown }).items)) throw new Error('invalid-list');
  return ((value as { items: unknown[] }).items).map(x => {
    const result = source(x);
    if (!result) throw new Error('invalid-list');
    return result;
  });
}
function knownRefusal(error: unknown): boolean {
  if (!error || typeof error !== 'object') return false;
  const x = error as { message?: unknown; uncertain?: unknown };
  if (x.uncertain === true) return false;
  return typeof x.message === 'string' && [
    'session-expired', 'authentication-required', 'csrf-rejected', 'origin-rejected', 'invalid-host',
    'invalid-source-name', 'playlist-clear-and-replace-conflict', 'epg-clear-and-replace-conflict',
    'request-400', 'request-403', 'request-409', 'request-422', 'request-429'
  ].includes(x.message);
}
function importFailureMessage(error: unknown): string {
  const code = error && typeof error === 'object' ? (error as { message?: unknown }).message : undefined;
  const guidance: Record<string, string> = {
    'metadata-too-large': 'Your provider’s channel list or TV guide is too big to load. Ask them for a smaller one, then paste the new link.',
    'guide-programme-limit': 'The TV guide lists more shows than the DVR can hold. Ask your provider for a smaller guide, then paste the new link and try again.',
    'source-auth-rejected': 'Your provider refused access. Check your subscription and saved links, then try again.',
    'metadata-header-timeout': 'Your provider took too long to respond. Try again.',
    'metadata-body-timeout': 'Your provider stopped sending the channel list or guide. Try again.',
    'guide-processing-timeout': 'The guide could not finish within 90 seconds. Try again, or ask your provider for a smaller guide.',
    'source-dns-timeout': 'The provider address could not be resolved in time. Check your connection and try again.',
    'source-dns-empty': 'The provider address could not be resolved. Check your saved links.',
    'source-dns-failed': 'The provider address could not be resolved. Check your connection and saved links.',
    'source-address-not-approved': 'The saved link points to a device at home. If that’s right, allow it under DVR settings, TV provider.',
    'source-tls-failed': 'A secure connection to your provider could not be verified. Contact your provider.',
    'source-connect-failed': 'Could not connect to your provider. Check your connection and try again.',
    'source-http-rejected': 'Your provider refused to send the channel list or guide. Check your saved links or contact your provider.',
    'guide-invalid-xml': 'The TV guide is not valid XMLTV. Check the saved guide link or contact your provider.',
    'guide-incomplete-xml': 'Your provider’s guide ended before the XMLTV file was complete. Try a different XMLTV link or ask your provider for a complete guide.',
    'guide-nearly-empty': 'Your provider’s guide came in nearly empty, so the DVR kept the one it had. It will try again by itself.',
    'playlist-empty': 'No channels were found in the playlist. Check the saved playlist link.',
    'playlist-not-configured': 'Add a playlist link and try again.',
    'epg-not-configured': 'Add a TV guide link and try again.',
    'source-configuration-invalid': 'Check the links supplied by your provider and try again.',
    'import-cancelled': 'Loading was interrupted. Try again.',
    'metadata-read-failed': 'The download was interrupted. Try again.'
  };
  return typeof code === 'string' && Object.prototype.hasOwnProperty.call(guidance, code)
    ? guidance[code]
    : 'Could not load your channel list. Check your provider and saved links, then try again.';
}
function validLink(value: string): boolean {
  try { const url = new URL(value); return ['http:', 'https:'].includes(url.protocol); } catch { return false; }
}
export default function ProviderSetup({ api, mutate, onImported, openGuide }: Props) {
  const callbacks = useRef({ api, mutate, onImported });
  callbacks.current = { api, mutate, onImported };
  const mounted = useRef(false);
  const locked = useRef(false);
  const uncertain = useRef(false);
  const retryId = useRef<string | null>(null);
  const [items, setItems] = useState<Source[]>([]);
  const [loading, setLoading] = useState(true);
  const [loadFailed, setLoadFailed] = useState(false);
  const [selectedId, setSelectedId] = useState('');
  const [name, setName] = useState('My IPTV provider');
  const [enabled, setEnabled] = useState(true);
  const [playlist, setPlaylist] = useState('');
  const [guide, setGuide] = useState('');
  const [replacing, setReplacing] = useState(false), [byLogin, setByLogin] = useState(false), [server, setServer] = useState(''), [username, setUsername] = useState(''), [password, setPassword] = useState('');
  const [clearPlaylist, setClearPlaylist] = useState(false);
  const [clearEpg, setClearEpg] = useState(false);
  const [pending, setPending] = useState(false);
  const [blocked, setBlocked] = useState(false);
  const [retry, setRetry] = useState(false);
  const [message, setMessage] = useState('');
  const [error, setError] = useState(false);
  const [refreshNote, setRefreshNote] = useState('');
  const [guideLoaded, setGuideLoaded] = useState(false);
  const selected = items.find(x => x.id === selectedId);
  const refreshSavedGuide = !!(selected?.enabled && enabled && selected.playlistConfigured && selected.epgConfigured &&
    name.trim() === selected.name && !playlist.trim() && !guide.trim() && !byLogin && !clearPlaylist && !clearEpg);

  useEffect(() => {
    mounted.current = true;
    let active = true;
    void callbacks.current.api('/sources').then(value => {
      const list = sources(value);
      if (!active) return;
      setItems(list);
      // Open the provider that still needs links first, otherwise the first saved one.
      const first = list.find(x => !x.playlistConfigured || !x.epgConfigured) ?? list[0];
      if (first) { setSelectedId(first.id); setName(first.name); setEnabled(first.enabled); }
    }).catch(() => {
      if (active) { setLoadFailed(true); setError(true); setMessage('Could not read saved providers. Reload before adding or editing a provider.'); }
    }).finally(() => { if (active) setLoading(false); });
    return () => { active = false; mounted.current = false; };
  }, []);

  // Saved links stay out of the way until someone wants to change them.
  const linksHidden = !!(selected?.playlistConfigured && selected.epgConfigured && !replacing);
  const editable = () => mounted.current && !locked.current && !uncertain.current && !loading && !loadFailed;
  const feedback = (text: string, failed = false) => { if (mounted.current) { setMessage(text); setError(failed); } };
  const clearSecrets = () => { setPlaylist(''); setGuide(''); setServer(''); setUsername(''); setPassword(''); setByLogin(false); setReplacing(false); };
  const invalidateRetry = () => {
    retryId.current = null; setRetry(false); setMessage(''); setError(false); setRefreshNote(''); setGuideLoaded(false);
  };
  const switchProvider = (id: string) => {
    if (!editable()) return;
    const next = items.find(x => x.id === id);
    setSelectedId(next?.id ?? ''); setName(next?.name ?? 'My IPTV provider'); setEnabled(next?.enabled ?? true);
    clearSecrets(); setClearPlaylist(false); setClearEpg(false); invalidateRetry();
  };
  const begin = () => {
    if (!editable()) return false;
    locked.current = true; setPending(true); setRefreshNote(''); setGuideLoaded(false); return true;
  };
  const finish = () => { locked.current = false; if (mounted.current) setPending(false); };

  const loadChannels = async (id: string) => {
    feedback('Loading channels and the TV guide. This can take a minute…');
    let result: unknown;
    try {
      result = await callbacks.current.mutate(`/sources/${encodeURIComponent(id)}/imports`);
      if (!mounted.current) return;
      const counts = result as { candidateChannels?: unknown; parsedProgrammes?: unknown } | null;
      const validCount = (x: unknown): x is number => typeof x === 'number' && Number.isSafeInteger(x) && x >= 0;
      if (!counts || !validCount(counts.candidateChannels) || !validCount(counts.parsedProgrammes)) throw new Error('invalid-import-result');
      retryId.current = null; setRetry(false);
      setGuideLoaded(Number(counts.parsedProgrammes) > 0);
      feedback(Number(counts.parsedProgrammes) > 0
        ? `Done: ${counts.candidateChannels.toLocaleString()} channels and ${counts.parsedProgrammes.toLocaleString()} shows loaded.`
        : `Loaded ${counts.candidateChannels.toLocaleString()} channels, but the TV guide has no shows in it. Check the guide link.`);
    } catch (failure) {
      if (mounted.current) {
        retryId.current = id; setRetry(true);
        feedback(importFailureMessage(failure), true);
      }
      return;
    }
    // Refresh failures must never turn an accepted import into an import retry.
    const results = await Promise.allSettled([
      Promise.resolve().then(() => callbacks.current.onImported()),
      Promise.resolve().then(() => callbacks.current.api('/sources')).then(sources)
    ]);
    if (!mounted.current) return;
    const refreshed = results[1];
    if (refreshed.status === 'fulfilled') {
      setItems(current => {
        const accepted = current.find(x => x.id === id);
        return accepted && !refreshed.value.some(x => x.id === id) ? [...refreshed.value, accepted] : refreshed.value;
      });
    }
    if (results.some(x => x.status === 'rejected')) setRefreshNote('The channels loaded, but this page could not refresh. Reload it to see them.');
  };

  const save = async (connect: boolean) => {
    if (!begin()) return;
    try {
      const made = byLogin ? linksFromLogin(server, username, password) : null;
      if (byLogin && !made) { feedback('Fill in the server address, the username and the password.', true); return; }
      const p = made?.playlist ?? playlist.trim(), friendlyName = name.trim();
      const g = made?.guide ?? (guide.trim() || (clearEpg || selected?.epgConfigured && !p ? '' : guideFor(p)));
      if (!friendlyName || friendlyName.length > 100) { feedback('Give the provider a name, under More options.', true); return; }
      if ((p && !validLink(p)) || (g && !validLink(g))) { feedback('Enter complete http or https links from your provider.', true); return; }
      if ((clearPlaylist && p) || (clearEpg && g)) { feedback('Either enter a new link or remove the old one, not both.', true); return; }
      if (connect && (clearPlaylist || clearEpg)) { feedback('To remove a link, choose “Save without loading channels” under More options.', true); return; }
      if (connect && ((!p && !selected?.playlistConfigured) || (!g && !selected?.epgConfigured))) {
        feedback('The DVR needs both links. Paste the missing one.', true); return;
      }
      feedback('Saving…');
      let accepted: Source;
      try {
        const result = await callbacks.current.mutate('/sources', {
          id: selectedId || null, name: friendlyName, playlistUrl: p || null, epgUrl: g || null,
          enabled, clearPlaylist, clearEpg
        });
        const saved = source(result);
        if (!saved) throw new Error('unreadable-save');
        accepted = saved;
      } catch (failure) {
        if (!mounted.current) return;
        const code = failure instanceof Error ? failure.message : '';
        if (code === 'source-url-requires-https') {
          feedback('This link starts with http, so it isn’t encrypted. Use an https link if your provider has one. Otherwise allow http links under DVR settings, TV provider.', true);
        } else if (code === 'source-url-private-address-not-approved') {
          feedback('This link points to a device at home. Allow that under DVR settings, TV provider.', true);
        } else if (knownRefusal(failure)) {
          feedback('Provider changes were refused. Check the links and provider name, or sign in again if your session expired. No channels were loaded.', true);
        } else {
          uncertain.current = true; setBlocked(true); clearSecrets(); retryId.current = null; setRetry(false);
          feedback('The DVR didn’t answer, so this may or may not be saved. Reload the page and check. The links you typed have been cleared.', true);
        }
        return;
      }
      if (!mounted.current) return;
      clearSecrets(); setClearPlaylist(false); setClearEpg(false);
      setItems(current => [...current.filter(x => x.id !== accepted.id), accepted]);
      setSelectedId(accepted.id); setName(accepted.name); setEnabled(accepted.enabled);
      retryId.current = null; setRetry(false);
      if (connect && accepted.enabled) await loadChannels(accepted.id);
      else if (connect) feedback('Saved. This provider is switched off, so no channels were loaded.');
      else feedback('Saved. No channels were loaded.');
    } finally { finish(); }
  };
  const refreshProvider = async (id: string) => {
    if (!begin()) return;
    try { await loadChannels(id); } finally { finish(); }
  };
  const submit = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (refreshSavedGuide) void refreshProvider(selectedId);
    else void save(true);
  };
  const retryImport = async () => {
    const id = retryId.current;
    if (id) await refreshProvider(id);
  };

  return <section className="panel provider-setup" aria-labelledby="provider-heading">
    <h2 id="provider-heading">TV provider</h2>
    <p>{refreshSavedGuide ? 'Your links are saved. The guide updates by itself; you can also do it now.' : 'Your provider gave you links, or a server address with a username and password. Either works.'}</p>
    <form onSubmit={submit} autoComplete="off" noValidate>
      <fieldset disabled={pending || blocked || loading || loadFailed}>
        {items.length > 0 && <div className="provider-picker" role="radiogroup" aria-label="Provider">
          {items.map(x => {
            const ready = x.playlistConfigured && x.epgConfigured;
            const state = !ready ? 'Needs links' : x.enabled ? 'On' : 'Off';
            return <button type="button" key={x.id} role="radio" aria-checked={x.id === selectedId}
              data-state={!ready ? 'missing' : x.enabled ? 'on' : 'off'} onClick={() => switchProvider(x.id)}>
              <strong>{x.name}</strong><span>{state}</span></button>;
          })}
          <button type="button" role="radio" aria-checked={selectedId === ''} data-state="new" onClick={() => switchProvider('')}>
            <strong>+ Add provider</strong><span>New</span></button>
        </div>}
        <label className="provider-toggle"><input type="checkbox" checked={enabled}
          onChange={e => { if (editable()) { setEnabled(e.target.checked); invalidateRetry(); } }}/>Use this provider</label>
        {linksHidden ? <p><button type="button" onClick={() => { if (editable()) setReplacing(true); }}>Change the links or login</button></p> : <>
        <div className="provider-how" role="group" aria-label="What your provider gave you">
          <button type="button" aria-pressed={!byLogin} onClick={() => { if (editable()) { setByLogin(false); invalidateRetry(); } }}>Links</button>
          <button type="button" aria-pressed={byLogin} onClick={() => { if (editable()) { setByLogin(true); setPlaylist(''); setGuide(''); invalidateRetry(); } }}>Username and password</button></div>
        {byLogin ? <>
          <label htmlFor="provider-server">Server address</label>
          <input id="provider-server" placeholder="https://tv.example.com:8080" autoComplete="off" spellCheck={false} value={server} onChange={e => { if (editable()) { setServer(e.target.value); invalidateRetry(); } }}/>
          <label htmlFor="provider-username">Provider username</label>
          <input id="provider-username" autoComplete="off" spellCheck={false} value={username} onChange={e => { if (editable()) { setUsername(e.target.value); invalidateRetry(); } }}/>
          <label htmlFor="provider-password">Provider password</label>
          <input id="provider-password" type="password" autoComplete="off" value={password} onChange={e => { if (editable()) { setPassword(e.target.value); invalidateRetry(); } }}/>
        </> : <>
        <label htmlFor="provider-playlist">Playlist link</label>
        <input id="provider-playlist" placeholder={selected?.playlistConfigured ? "Saved. Paste a new one to replace it" : "https://"} type="password" autoComplete="off" spellCheck={false} value={playlist}
          aria-describedby="playlist-state" onChange={e => { if (editable()) { setPlaylist(e.target.value); invalidateRetry(); } }}/>
        <p className="note provider-link-state" id="playlist-state">{selected?.playlistConfigured ? 'Saved. Leave empty to keep it.' : 'Often called M3U. It’s kept on this computer and never shown again.'}</p>
        <label htmlFor="provider-guide">TV guide link</label>
        <input id="provider-guide" placeholder={selected?.epgConfigured ? "Saved. Paste a new one to replace it" : "https://"} type="password" autoComplete="off" spellCheck={false} value={guide}
          aria-describedby="guide-state" onChange={e => { if (editable()) { setGuide(e.target.value); invalidateRetry(); } }}/>
        <p className="note provider-link-state" id="guide-state">{selected?.epgConfigured ? 'Saved. Leave empty to keep it.' : 'Often called XMLTV or EPG. Leave empty if you only have a playlist link with your login in it.'}</p></>}</>}
        <button type="submit" className="primary">{refreshSavedGuide ? 'Update the TV guide now' : enabled ? 'Save and load channels' : 'Save'}</button>
        {retry && <button type="button" onClick={() => void retryImport()}>Try again</button>}
        <details className="provider-advanced">
          <summary>More options</summary>
          <label>Provider name<input value={name} maxLength={100} onChange={e => { if (editable()) { setName(e.target.value); invalidateRetry(); } }}/></label>
          <label><input type="checkbox" checked={clearPlaylist} onChange={e => { if (editable()) { setClearPlaylist(e.target.checked); invalidateRetry(); } }}/>Remove the saved playlist link</label>
          <label><input type="checkbox" checked={clearEpg} onChange={e => { if (editable()) { setClearEpg(e.target.checked); invalidateRetry(); } }}/>Remove the saved TV guide link</label>
          <button type="button" onClick={() => void save(false)}>Save without loading channels</button>
        </details>
      </fieldset>
    </form>
    {loading && <p role="status">Loading…</p>}
    {message && <p className={error ? 'provider-feedback error' : 'provider-feedback'} role={error ? 'alert' : 'status'}>{message}</p>}
    {guideLoaded && <button type="button" onClick={openGuide}>Open TV guide</button>}
    {refreshNote && <p role="status">{refreshNote}</p>}
  </section>;
}
