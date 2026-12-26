// Durable origin-wide opt-out; never an authentication credential.
export const accessSuppressionKey = 'dvr:access-suppressed:v1';
const probePrefix = 'dvr:access-storage-probe:v1:';

// A late automatic exchange can install a cookie after another tab logs out.
// Persisted logout takes precedence over that cookie until explicit sign-in.
export function accessIsSuppressed(): boolean {
  try { return window.localStorage.getItem(accessSuppressionKey) !== null; }
  catch { return true; }
}

export function automaticAccessAllowed(): boolean {
  try {
    const storage = window.localStorage;
    if (storage.getItem(accessSuppressionKey) !== null) return false;
    const key = probePrefix + crypto.randomUUID();
    try {
      storage.setItem(key, 'available');
      if (storage.getItem(key) !== 'available') return false;
    } finally { storage.removeItem(key); }
    return storage.getItem(key) === null && storage.getItem(accessSuppressionKey) === null;
  } catch { return false; }
}
export function suppressAutomaticAccess(): boolean {
  try {
    const notification = crypto.randomUUID();
    window.localStorage.setItem(accessSuppressionKey, notification);
    return window.localStorage.getItem(accessSuppressionKey) === notification;
  } catch { return false; }
}
// Only an explicit Continue action calls this. A deliberate exchange can proceed
// without storage; subsequent automatic startup still requires a working probe.
export function explicitlyContinueAccess(): void {
  try { window.localStorage.removeItem(accessSuppressionKey); } catch { /* Manual only. */ }
}
