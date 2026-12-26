import {useRef, useState} from 'react';
import {object, text, type Api, type Dict} from './core';

type Mark = {isFavorite: boolean; version: number};
const read = (value: unknown): Mark => {
  const x = object(value);
  if (typeof x.isFavorite !== 'boolean' || !Number.isSafeInteger(x.version)) throw Error('invalid-favorite');
  return {isFavorite: x.isFavorite, version: Number(x.version)};
};

/** The stars in the guide. What was changed here counts over what the last page of channels said. */
export function useFavorites(api: Api, changed: () => void) {
  const [marks, setMarks] = useState(new Map<string, Mark>()), [message, setMessage] = useState('');
  const busy = useRef(false);
  const markOf = (channel: Dict): Mark => {
    const page = {isFavorite: channel.isFavorite === true, version: Number(channel.favoriteVersion)}, own = marks.get(text(channel.id));
    return own && own.version >= page.version ? own : page;
  };
  const toggle = async (channel: Dict) => {
    if (busy.current) return;
    busy.current = true; setMessage('');
    const id = text(channel.id), url = `/guide/channels/${encodeURIComponent(id)}/favorite`, before = markOf(channel);
    const save = (mark: Mark) => setMarks(old => new Map(old).set(id, mark));
    try {
      save(read(await api(url, {method: 'PUT', body: JSON.stringify({isFavorite: !before.isFavorite, expectedVersion: before.version})})));
      changed();
    } catch {
      // The answer may have been lost, or another screen was first: show what is really saved.
      try {
        const now = read(await api(url)); save(now); changed();
        if (now.isFavorite === before.isFavorite) setMessage('The favourite wasn’t saved. Try again.');
      } catch { setMessage('The favourite may not have been saved. Reload the page to check.'); }
    } finally { busy.current = false; }
  };
  return {isFavorite: (channel: Dict) => markOf(channel).isFavorite, toggle, message};
}
