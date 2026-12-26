import {useState} from 'react';
import AppSettings from './AppSettings';
import {BackupGuidesPanel, BackupProviderPanel, OwnBackupsPanel} from './BackupPanels';
import {HelperSwitches} from './Care';
import ChannelEditor from './ChannelEditor';
import PagedChannels from './PagedChannels';
import {PasswordPanel} from './Password';
import ProviderSetup from './ProviderSetup';
import SetupChecklist from './SetupChecklist';
import StoragePanel from './StoragePanel';
import {UpdatePanel} from './Updates';
import type {Api, Mutate} from './core';

/** First what every DVR needs, in the order a new owner does it. Then the choices, then the extras. */
export default function SettingsPage({api, mutate, go, section, notify}: {
  api: Api; mutate: Mutate; go: (path: string) => void; section?: string; notify: (message: string) => void;
}) {
  const [revision, setRevision] = useState(0), [channelsOpen, setChannelsOpen] = useState(false);
  const changed = () => setRevision(n => n + 1);
  return <><h1>Settings</h1><div className="settings">
    <SetupChecklist api={api} revision={revision}/>
    <ProviderSetup api={api} mutate={mutate} openGuide={() => go('/guide')} onImported={async () => changed()}/>
    <StoragePanel api={api} mutate={mutate} focus={section === 'storage'} onSaved={changed}/>
    <AppSettings api={api} mutate={mutate}/>
    <HelperSwitches api={api} mutate={mutate}/>
    <PasswordPanel mutate={mutate}/>
    <UpdatePanel api={api} mutate={mutate} focus={section === 'updates'}/>
    <h2>Extras</h2>
    <OwnBackupsPanel api={api} mutate={mutate}/>
    <BackupProviderPanel api={api} mutate={mutate}/>
    <BackupGuidesPanel key={'guides-' + revision} api={api} mutate={mutate}/>
    <section className="panel"><details onToggle={event => setChannelsOpen(event.currentTarget.open)}><summary>Channel and guide matching</summary>
      <p className="note">Stop using one version of a channel, or fix a channel that shows the wrong guide.</p>
      {channelsOpen && <PagedChannels key={revision} api={api} render={(channel, reload) => <ChannelEditor api={api} mutate={mutate} channel={channel} reload={reload} notify={notify}/>}/>}
    </details></section>
  </div></>;
}
