import {useCallback, useEffect, useState} from 'react';
import {object, type Api, type Dict} from './core';

// Small helpers for pages that show one report from the DVR.

export const list = (value: unknown): Dict[] => Array.isArray(value) ? value.map(object) : [];
export const day = (ms: unknown) => typeof ms === 'number' ? new Date(ms).toLocaleDateString(undefined, {weekday: 'short', month: 'short', day: 'numeric'}) : '';
export const moment = (ms: unknown) => typeof ms === 'number' ? new Date(ms).toLocaleString(undefined, {weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit'}) : '';
// For the end of a sentence: "p.m." brings its own full stop.
export const momentStop = (ms: unknown) => moment(ms).replace(/\.?$/, '.');
export const count = (n: unknown, one: string, many = one + 's') => `${Number(n) || 0} ${Number(n) === 1 ? one : many}`;

export function useReport(api: Api, path: string, everyMs = 0) {
  const [data, setData] = useState<Dict | null>(null), [failed, setFailed] = useState(false);
  const load = useCallback((signal?: AbortSignal) => api(path, {signal}).then(value => { if (!signal?.aborted) { setData(object(value)); setFailed(false); } })
    .catch(() => { if (!signal?.aborted) setFailed(true); }), [api, path]);
  useEffect(() => {
    const stop = new AbortController();
    void load(stop.signal);
    const timer = everyMs ? window.setInterval(() => void load(stop.signal), everyMs) : undefined;
    return () => { stop.abort(); window.clearInterval(timer); };
  }, [load, everyMs]);
  return {data, setData, failed, load};
}
