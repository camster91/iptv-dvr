import { useEffect, useRef } from 'react';

const selector = 'button:not(:disabled), a[href], summary, input:not(:disabled), select:not(:disabled), textarea:not(:disabled), video[controls]';

export function initialTvMode() {
  if (location.pathname === '/tv') return true;
  try { return sessionStorage.getItem('dvr-tv-navigation') === 'on'; }
  catch { return false; }
}

function controls() {
  const root = document.querySelector('dialog[open]') ?? document.querySelector('.core-shell');
  return Array.from(root?.querySelectorAll<HTMLElement>(selector) ?? []).filter(item =>
    item.tabIndex >= 0 && item.getClientRects().length > 0 && !item.classList.contains('skip-link'));
}

function nameOf(item: HTMLElement) {
  if (item.dataset.tvFocus) return 'row:' + item.dataset.tvFocus;
  return item.getAttribute('aria-label') || item.textContent?.trim() || item.id;
}

export function useTvNavigation(enabled: boolean, route: string) {
  const remembered = useRef(new Map<string, string>());
  useEffect(() => {
    try {
      if (enabled) sessionStorage.setItem('dvr-tv-navigation', 'on');
      else sessionStorage.removeItem('dvr-tv-navigation');
    } catch { /* Session storage can be unavailable on TV browsers. */ }
    if (!enabled) return;

    const initial = controls();
    const restore = remembered.current.get(route);
    let observer: MutationObserver | undefined;
    const preferred = initial.find(item => restore && nameOf(item) === restore) ??
      initial.find(item => item.closest('main') && !item.closest('nav')) ?? initial[0];
    preferred?.focus();

    // Returning lists can mount, hide while revalidating, then replace their rows.
    // Keep the saved row eligible for restoration until the viewer takes control.
    const stopRestore = () => { observer?.disconnect(); observer = undefined; };
    if (restore) {
      const shell = document.querySelector('.core-shell');
      if (shell) {
        observer = new MutationObserver(() => {
          const active = document.activeElement;
          if (active instanceof HTMLElement && active.getClientRects().length && nameOf(active) === restore) return;
          controls().find(item => nameOf(item) === restore)?.focus();
        });
        observer.observe(shell, {subtree:true, childList:true, attributes:true, attributeFilter:['hidden','disabled','class','open']});
      }
    }
    const remember = (event: FocusEvent) => {
      if (event.target instanceof HTMLElement && event.target.matches(selector)) {
        const name = nameOf(event.target);
        if (observer && name !== restore) stopRestore();
        remembered.current.set(route, name);
      }
    };
    function move(event: KeyboardEvent) {
      const target = event.target;
      if (event.defaultPrevented || (target instanceof HTMLElement && target.matches('input,textarea,select,[contenteditable=true]') && event.key === 'Backspace')) return;
      if (event.key === 'BrowserBack' || event.key === 'Backspace' || event.key === 'GoBack') {
        if (document.fullscreenElement || document.querySelector('dialog[open]')) return;
        const profile = document.querySelector<HTMLDetailsElement>('.dvr-more[open]');
        if (profile) {
          event.preventDefault();
          profile.open = false;
          profile.querySelector('summary')?.focus();
        } else if (typeof history.state?.dvrPrevious === 'string') {
          event.preventDefault();
          history.back();
        }
        return;
      }
      stopRestore();
      const keys: Record<string, [number, number]> = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] };
      const direction = keys[event.key];
      if (!direction || event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
      const active = document.activeElement;
      // Enter opens the native picker. The arrows belong to it while it is open.
      if (active instanceof HTMLSelectElement && (active.multiple || active.size > 1 || !direction[1] ||
        (CSS.supports('selector(select:open)') && active.matches(':open')))) return;
      // Leave text editing, timeline seeking, and native media controls to the browser.
      if (active instanceof HTMLElement && (active.matches('textarea, [contenteditable=true]') ||
        direction[0] && active.matches('input:not([type=button]):not([type=checkbox]):not([type=radio]), video'))) return;
      if (active instanceof HTMLElement && event.key === 'ArrowDown' && active.matches('.guide-filters > summary')) {
        const target = document.querySelector<HTMLElement>('.core-guide:not([hidden]) .guide-programme');
        if (target?.getClientRects().length) { event.preventDefault(); target.focus(); return; }
      }
      const nav = direction[0] && active instanceof HTMLElement ? active.closest('.dvr-rail nav') : null;
      const items = controls().filter(item => !nav || nav.contains(item));
      if (!(active instanceof HTMLElement) || !items.includes(active)) {
        if (items[0]) { event.preventDefault(); items[0].focus(); }
        return;
      }
      const from = active.getBoundingClientRect(), [dx, dy] = direction;
      let best: HTMLElement | undefined, score = Infinity;
      for (const item of items) {
        if (item === active) continue;
        const rect = item.getBoundingClientRect();
        const x = (rect.left + rect.right - from.left - from.right) / 2;
        const y = (rect.top + rect.bottom - from.top - from.bottom) / 2;
        const forward = x * dx + y * dy;
        if (forward <= 1) continue;
        const side = Math.abs(x * dy + y * dx);
        const measure = forward + 4 * side;
        if (measure < score) { best = item; score = measure; }
      }
      if (best) { event.preventDefault(); best.focus(); }
      else if (nav || active instanceof HTMLSelectElement) event.preventDefault();
    }
    document.addEventListener('pointerdown', stopRestore, true);
    document.addEventListener('keydown', move);
    document.addEventListener('focusin', remember);
    return () => {
      stopRestore();
      document.removeEventListener('pointerdown', stopRestore, true);
      document.removeEventListener('keydown', move);
      document.removeEventListener('focusin', remember);
    };
  }, [enabled, route]);
}
