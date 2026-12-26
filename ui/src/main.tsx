import React, { useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import './style.css';
import './forms.css';
import CoreApp from './CoreApp';
import { ForgottenPassword } from './Password';
import { Auth, Login, Setup } from './SignIn';
import { api, ApiError, challenge, mutate } from './api';
import { actorId, object } from './core';
import { accessSuppressionKey, accessIsSuppressed, automaticAccessAllowed, suppressAutomaticAccess, explicitlyContinueAccess } from './accessBootstrap';

/** Decides what to show: first setup, signing in, or the app. */
function App() {
  const [phase, setPhase] = useState<'loading'|'setup'|'login'|'app'|'signout'>('loading');
  const [message, setMessage] = useState(''), [actor, setActor] = useState('');
  const [ssoAvailable, setSsoAvailable] = useState(false);
  const [cloudflareOnly, setCloudflareOnly] = useState(false);
  const [codeRequired, setCodeRequired] = useState(true);
  const [forgotten, setForgotten] = useState(false);
  const canUseCloudflare = useRef(false);
  const cloudflareOnlyRef = useRef(false);
  const live = useRef(false), generation = useRef(0), signingOut = useRef(false);
  // Mutation ownership survives UI generation invalidation until physical settlement.
  const authOwner = useRef<symbol | null>(null), autoAttempted = useRef(false);
  const automaticTicket = useRef<number | null>(null);
  // Logout settlement belongs to its operation, independently of auth generations.
  const logoutOwner = useRef<symbol | null>(null);
  const showLogin = () => { setActor(''); setPhase('login'); };
  const access = async (automatic = false, startupTicket?: number) => {
    if (!live.current || signingOut.current || authOwner.current !== null) return;
    if (automatic) {
      if (startupTicket === undefined || !current(startupTicket)) return;
      if (autoAttempted.current || !automaticAccessAllowed()) { showLogin(); return; }
    }
    const owner = Symbol('access');
    authOwner.current = owner;
    const ticket = automatic ? startupTicket! : ++generation.current;
    if (automatic) { autoAttempted.current = true; automaticTicket.current = ticket; }
    else { automaticTicket.current = null; explicitlyContinueAccess(); }
    try {
      if (!current(ticket) || signingOut.current) return;
      if (automatic && !automaticAccessAllowed()) { showLogin(); return; }
      await mutate('/session/access');
      if (!current(ticket) || signingOut.current) return;
      if (automatic && !automaticAccessAllowed()) { showLogin(); return; }
      await verifySession(ticket, !automatic);
      if (!current(ticket)) return;
    } catch (error) {
      if (!current(ticket)) return;
      showLogin();
      // 404: SSO is not configured; 403: not reached through the trusted public proxy.
      // Neither is a failed verification, so an automatic attempt stays silent.
      const status = error instanceof ApiError ? error.status : 0;
      if (status === 404 || status === 403) {
        canUseCloudflare.current = false;
        setSsoAvailable(false);
        if (!automatic) setMessage('Cloudflare sign-in is unavailable here. Sign in with your DVR username and password.');
      }
      else setMessage(cloudflareOnlyRef.current ? 'Cloudflare sign-in could not be verified. Open the public DVR address and sign in to Cloudflare Access.' : 'Cloudflare sign-in could not be verified. You can use local sign-in or explicitly try again.');
    } finally {
      if (authOwner.current === owner) authOwner.current = null;
      if (automaticTicket.current === ticket) automaticTicket.current = null;
    }
  };
  const current = (ticket: number) => live.current && generation.current === ticket;
  const verifySession = async (ticket: number, explicit = false) => {
    if (!current(ticket)) return;
    const value = object(await api('/session'));
    if (!current(ticket)) return;
    if (Object.keys(value).length !== 1 || !actorId(value.userId)) throw Error('invalid-session-identity');
    if (!explicit && accessIsSuppressed()) { showLogin(); return; }
    if (automaticTicket.current === ticket && !automaticAccessAllowed()) { showLogin(); return; }
    setActor(value.userId); setMessage(''); setPhase('app');
  };
  useEffect(() => {
    live.current = true;
    const ticket = ++generation.current;
    const storageChanged = (event: StorageEvent) => {
      if (!live.current || (event.key !== accessSuppressionKey && event.key !== null) || (event.key !== null && event.newValue === null)) return;
      // Ignore sessionStorage events and accept synthetic-unavailable storage
      // conservatively. Native cross-tab localStorage events identify their area.
      try { if (event.storageArea !== window.localStorage) return; } catch { /* Fail closed. */ }
      ++generation.current;
      automaticTicket.current = null;
      setActor('');
      // No DELETE and no mutation unlock: an in-flight owner still owns its request.
      if (!signingOut.current) {
        setMessage(canUseCloudflare.current ? 'Signed out of DVR in another tab. Your Cloudflare session may remain active.' : 'Signed out of DVR in another tab.');
        setPhase('login');
      }
    };
    window.addEventListener('storage', storageChanged);
    void (async () => {
      try {
        if (!current(ticket)) return;
        const { accessAvailable: canUseSso, cloudflareOnly: requiresCloudflare } = await challenge();
        if (!current(ticket)) return;
        cloudflareOnlyRef.current = requiresCloudflare;
        setCloudflareOnly(requiresCloudflare);
        canUseCloudflare.current = canUseSso;
        setSsoAvailable(canUseSso);
        const setup = await api('/setup');
        if (!current(ticket)) return;
        if (setup.setupRequired) { setCodeRequired(setup.codeRequired !== false); setPhase('setup'); return; }
        try {
          if (!current(ticket)) return;
          // Health is protected; only GET /session establishes SSO eligibility.
          await verifySession(ticket);
          if (!current(ticket)) return;
        } catch (error) {
          if (!current(ticket)) return;
          if (canUseSso && error instanceof ApiError && error.status === 401 && !autoAttempted.current && automaticAccessAllowed()) {
            await access(true, ticket);
            if (!current(ticket)) return;
          } else showLogin();
        }
      } catch {
        if (current(ticket)) setMessage('The DVR is not responding.');
      }
    })();
    return () => { window.removeEventListener('storage', storageChanged); live.current = false; logoutOwner.current = null; ++generation.current; };
  }, []);
  const login = async (credentials: { username: FormDataEntryValue | null; password: FormDataEntryValue | null }) => {
    if (!live.current || signingOut.current) return;
    if (authOwner.current !== null) throw new Error('sign-in-busy');
    const owner = Symbol('local-login');
    authOwner.current = owner;
    const ticket = ++generation.current;
    automaticTicket.current = null;
    // Clear at explicit admission, never after an asynchronous response: a
    // newer sibling logout marker must survive this login's settlement.
    explicitlyContinueAccess();
    try {
      await mutate('/session', credentials);
      if (!current(ticket)) return;
      await verifySession(ticket, true);
      if (!current(ticket)) return;
    } finally {
      if (authOwner.current === owner) authOwner.current = null;
    }
  };
  const logout = () => {
    if (!live.current || signingOut.current) return;
    signingOut.current = true;
    const owner = Symbol('logout');
    logoutOwner.current = owner;
    const ownsLogout = () => live.current && logoutOwner.current === owner;
    // Persist synchronously before initiating DELETE.
    const durable = suppressAutomaticAccess();
    ++generation.current;
    automaticTicket.current = null;
    const persistenceWarning = 'You may still be signed in. Reload the page to check.';
    setActor(''); setMessage(durable ? '' : persistenceWarning); setPhase('signout');
    void mutate('/session', undefined, 'DELETE').then(() => {
      if (!ownsLogout()) return;
      logoutOwner.current = null;
      signingOut.current = false;
      setMessage(durable ? (ssoAvailable ? 'Signed out of DVR. Your Cloudflare session may remain active.' : 'Signed out of DVR.') : persistenceWarning); setPhase('login');
    }).catch(() => {
      if (ownsLogout()) setMessage('You may still be signed in. Reload the page to check.');
    });
  };
  if (phase === 'loading') return <Auth title="Opening your DVR" message={message || 'One moment…'} />;
  if (phase === 'signout') return <Auth title="Signing out" message={message || 'One moment…'} />;
  if (phase === 'setup') return <Setup codeRequired={codeRequired} done={async credentials => {
    if (!live.current) return;
    history.replaceState(null, '', '/settings');
    try {
      await login(credentials);
    } catch {
      if (!live.current) return;
      setMessage('Your DVR account was created. Sign in to finish setting up your provider.');
      showLogin();
    }
  }} />;
  if (phase === 'login' && cloudflareOnly) return <Auth title="Cloudflare Access" message={message || (ssoAvailable ? 'Continue with your Cloudflare sign-in.' : 'Open the public DVR address to sign in through Cloudflare Access.')}>
    {ssoAvailable && <button className="primary" type="button" onClick={()=>void access()}>Continue with Cloudflare</button>}
  </Auth>;
  if (phase === 'login' && forgotten) return <ForgottenPassword back={value => { setForgotten(false); setMessage(value); }} done={async credentials => { await login(credentials); setForgotten(false); }}/>;
  if (phase === 'login') return <Login forgotten={() => setForgotten(true)} done={login} access={ssoAvailable ? () => access() : undefined} message={message} />;
  const notify = (value: string) => { if (live.current && !signingOut.current) setMessage(value); };
  return <><CoreApp key={actor} actor={actor} api={api} mutate={mutate} logout={logout} notify={notify}/>{message && <div className="toast" role="status" onClick={() => setMessage('')}>{message}</div>}</>;
}

createRoot(document.getElementById('root')!).render(<React.StrictMode><App/></React.StrictMode>);
