import { useEffect, useState } from 'react';

export type Api = (path: string, options?: RequestInit) => Promise<unknown>;
export type Mutate = (path: string, body?: unknown, method?: string) => Promise<unknown>;
export type Dict = Record<string, unknown>;
export const object = (x: unknown): Dict => x !== null && typeof x === 'object' && !Array.isArray(x) ? x as Dict : {};
export const text = (x: unknown): string => typeof x === 'string' ? x : '';
export const identifier = (x: unknown): x is string => typeof x === 'string' && /^[A-Za-z0-9_-]{1,128}$/.test(x);
export function rows(x: unknown): Dict[] {
  const items = object(x).items;
  if (!Array.isArray(items) || items.length > 1000) throw Error('invalid-list');
  return items.map(item => { const value = object(item); if (!identifier(value.id)) throw Error('invalid-list'); return value; });
}
export function time(start: unknown, end: unknown): string {
  if (typeof start !== 'number' || typeof end !== 'number') return 'Time unavailable';
  const date = new Intl.DateTimeFormat(undefined, { weekday: 'short', month: 'short', day: 'numeric' });
  const clock = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' });
  return `${date.format(start)} · ${clock.format(start)}–${clock.format(end)}`;
}
/** Why the DVR didn't book something, in words that say what to do. */
export const friendly = (code: unknown): string => {
  const value = text(code);
  if (value === 'storage-policy-not-configured') return 'Set the recording space in Settings first.';
  if (value === 'dvr-quota-exceeded') return 'The DVR has used all the space it may use. Delete some recordings, or give it more in Settings.';
  if (value === 'free-space-reserve-reached') return 'The disk is too full. Make some room, then try again.';
  if (/storage/.test(value)) return 'The recording folder can’t be used right now. Check that the disk is connected.';
  if (value === 'airing-already-booked') return 'This episode is already booked or recorded.';
  if (value === 'court-overlap-limit') return 'As many court shows as you allow are already booked at this time.';
  if (value === 'one-ingest-conflict') return 'Too much is on at once: your provider doesn’t allow another stream at this time.';
  if (value === 'booking-not-in-the-way') return 'That recording has changed or is about to start. Press Record again to see what you can choose now.';
  if (value === 'ingest-ownership-unverified') return 'The DVR is finishing another recording. Try again in a few minutes.';
  if (value === 'provider-guide-station-mismatch') return 'The provider lists this channel under a different station.';
  if (value === 'guide-stale-or-not-imported') return 'The TV guide is too old. Update it in Settings first.';
  if (/ended|window|over/.test(value)) return 'This showing is over.';
  if (/not-found|unavailable/.test(value)) return 'This showing isn’t in the guide any more. Look for another one.';
  return 'That didn’t work. Reload the page and try again.';
};
export const actorId = (value: unknown): value is string => typeof value === 'string' &&
  /^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.test(value) &&
  /[1-9a-f]/i.test(value);
export function useRows(api: Api, path: string, revision = 0) {
  const [page, setPage] = useState<{ path: string; items: Dict[]; nextCursor: string | null } | null>(null);
  const [error, setError] = useState('');
  const [tick, setTick] = useState(0);
  useEffect(() => {
    const controller = new AbortController(); let live = true, loading = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const load = async () => {
      if (!live || loading) return;
      if (timer !== undefined) clearTimeout(timer);
      if (document.hidden) return;
      loading = true;
      try {
        const value = await api(path, { signal: controller.signal });
        const items = rows(value);
        const cursor = object(value).nextCursor;
        if (cursor != null && (typeof cursor !== 'string' || !/^[A-Za-z0-9_.-]{1,192}$/.test(cursor)))
          throw Error('invalid-list-cursor');
        if (live) { setPage({ path, items, nextCursor: cursor ?? null }); setError(''); }
      } catch {
        if (live) setError('Could not refresh this list. Try again.');
      } finally {
        loading = false;
        if (live && !document.hidden) timer = setTimeout(() => void load(), 3000);
      }
    }; // Pause polling while hidden; refresh immediately on return.
    const visibility = () => {
      if (timer !== undefined) clearTimeout(timer);
      if (!document.hidden) void load();
    };
    setError('');
    void load();
    document.addEventListener('visibilitychange', visibility);
    return () => {
      live = false; controller.abort();
      if (timer !== undefined) clearTimeout(timer);
      document.removeEventListener('visibilitychange', visibility);
    }; // Dispose this polling instance on unmount.
  }, [api, path, tick, revision]);
  const currentPage = page?.path === path ? page : null;
  return { data: currentPage?.items ?? null, nextCursor: currentPage?.nextCursor ?? null, error, reload: () => setTick(x => x + 1) };
}
