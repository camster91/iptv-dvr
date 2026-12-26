import {useState} from 'react';
import {text, type Api, type Dict, type Mutate} from './core';
import {count, list, moment, useReport} from './report';
import {size} from './ScheduleOutlook';

type Kind = {path: string; file: string; summary: string; explain: string; warning: string; line: (item: Dict) => string};

/** Files the DVR no longer needs. Each one needs its own yes. */
function Leftovers({api, mutate, kind}: {api: Api; mutate: Mutate; kind: Kind}) {
  const {data, load} = useReport(api, kind.path);
  const [busy, setBusy] = useState(false), [message, setMessage] = useState('');
  const items = list(data?.items);
  if (!items.length && !message) return null;
  const remove = async (item: Dict) => {
    const title = text(item.title);
    if (!confirm(`Delete the ${kind.file} of “${title}”?\n\n${kind.warning}`)) return;
    setBusy(true); setMessage('');
    try { await mutate(`${kind.path}/${encodeURIComponent(text(item.id))}/delete`); setMessage(`Deleted the ${kind.file} of ${title}.`); }
    catch { setMessage(`The ${kind.file} of ${title} wasn’t deleted. The list is refreshed.`); }
    finally { setBusy(false); await load(); }
  };
  return <details className="my-cleanup"><summary>{count(items.length, kind.file)} {kind.summary} · {size(data?.totalBytes)} could be freed</summary>
    <p>{kind.explain}</p>
    {message && <p role="status">{message}</p>}
    <ul>{items.map(item => <li key={text(item.id)}><strong>{text(item.title)}</strong> · {kind.line(item)}{' '}
      <button type="button" disabled={busy} onClick={() => void remove(item)}>Delete {kind.file}</button></li>)}</ul></details>;
}

const kinds: Kind[] = [
  {path: '/cleanup/originals', file: 'bigger file', summary: 'kept after making a smaller copy',
    explain: 'Try the smaller copy first. If it plays well, you can delete the bigger file here, one at a time.',
    warning: 'The smaller copy was checked from start to end and stays. The bigger file can’t be brought back.',
    line: item => `${size(item.bytes)}, now ${size(item.smallerBytes)}`},
  {path: '/cleanup/leftovers', file: 'half-made file', summary: 'left after putting a backup back',
    explain: 'The DVR was still putting these together when the backup was made, and doesn’t use them any more. Delete them one at a time if you don’t need them.',
    warning: 'It’s an unfinished copy from before you put a backup back. It can’t be brought back.',
    line: item => `${size(item.bytes)} · ${moment(item.madeMs)}`}
];

export default function LeftoverFiles({api, mutate}: {api: Api; mutate: Mutate}) {
  return <>{kinds.map(kind => <Leftovers key={kind.path} api={api} mutate={mutate} kind={kind}/>)}</>;
}
