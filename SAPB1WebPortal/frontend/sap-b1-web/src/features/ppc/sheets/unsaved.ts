import { useEffect, useRef } from 'react';

/**
 * Unsaved-changes guard for the sheet forms. While any sheet has unsaved changes it asks before the page is refreshed or closed (browser prompt),
 * before the Back / Forward buttons leave the form, before an in-app link leaves it, and (through confirmLeaveSheet) before another work order tab is opened.
 * Saving clears it. It never saves or submits anything by itself.
 */
export const UNSAVED_MESSAGE = 'You have unsaved changes on this sheet. Leave without saving?';
const dirty = new Set<symbol>();
let installed = false;
let restoring = false;

export const hasUnsavedSheet = () => dirty.size > 0;
/** True when it is fine to leave: nothing unsaved, or the person agreed to discard it. */
export const confirmLeaveSheet = () => dirty.size === 0 || window.confirm(UNSAVED_MESSAGE);

function install() {
  if (installed) return;
  installed = true;
  // refresh, close the tab or window, type another address
  window.addEventListener('beforeunload', (e) => { if (dirty.size > 0) { e.preventDefault(); e.returnValue = ''; } });
  // Back / Forward: runs before the router sees the change; when the person stays, the history step is undone
  window.addEventListener('popstate', (e) => {
    if (restoring) { restoring = false; e.stopImmediatePropagation(); return; }
    if (dirty.size > 0 && !window.confirm(UNSAVED_MESSAGE)) { e.stopImmediatePropagation(); restoring = true; window.history.go(window.history.state?.idx > 0 ? 1 : 1); }
  }, true);
  // links inside the app (menu, breadcrumbs, other pages)
  document.addEventListener('click', (e) => {
    if (dirty.size === 0 || e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey) return;
    const a = (e.target as HTMLElement | null)?.closest?.('a[href]') as HTMLAnchorElement | null;
    if (!a || a.target === '_blank' || a.origin !== window.location.origin || a.href === window.location.href) return;
    if (!window.confirm(UNSAVED_MESSAGE)) { e.preventDefault(); e.stopPropagation(); }
  }, true);
}

/** Registers the sheet as having unsaved changes while `isDirty` is true. */
export function useUnsavedGuard(isDirty: boolean) {
  const id = useRef(Symbol('sheet'));
  useEffect(() => {
    install();
    const key = id.current;
    if (isDirty) dirty.add(key); else dirty.delete(key);
    return () => { dirty.delete(key); };
  }, [isDirty]);
}
