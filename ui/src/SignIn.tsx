import React, {useRef, useState} from 'react';
import brandMark from './assets/my-dvr-mark.svg';
import {ApiError, mutate} from './api';

export function Auth({title,message,children}:{title:string,message:string,children?:React.ReactNode}) { return <main className="auth"><div className="brand"><img src={brandMark} width={28} height={28} alt=""/>My DVR</div><h1>{title}</h1><p className="muted">{message}</p>{children}</main>; }

export function Setup({done,codeRequired}:{codeRequired:boolean;done:(credentials: Credentials) => Promise<void>}) {
  const [pending,setPending]=useState<'create'|'renew'|null>(null);
  const [error,setError]=useState(''), [notice,setNotice]=useState(''), [code,setCode]=useState('');
  const busy=useRef(false);
  const submit=async(e:React.FormEvent<HTMLFormElement>)=>{
    e.preventDefault();
    if (busy.current) return;
    const form=e.currentTarget, fields=new FormData(form);
    const credentials={username:fields.get('username'),password:fields.get('password')};
    busy.current=true; setPending('create'); setError(''); setNotice('');
    try {
      await mutate('/setup',{...credentials,bootstrapCapability:code.trim()});
      form.reset(); setCode('');
      await done(credentials);
    } catch (failure) {
      if (failure instanceof ApiError && failure.uncertain) setError('Setup may have succeeded. Reload this page before trying again.');
      else if (failure instanceof ApiError && failure.message==='bootstrap-capability-rejected') setError('The setup code is wrong or too old. Request a new code and try again.');
      else if (failure instanceof ApiError && failure.status===429) setError('Too many setup attempts. Wait a few minutes before trying again.');
      else if (failure instanceof ApiError && failure.status===409) setError('Setup is already complete. Reload this page to sign in.');
      else setError(codeRequired?'Could not create your DVR account. Check the username, password and setup code.':'Could not create your DVR account. Check the username and password.');
    } finally { busy.current=false; setPending(null); }
  };
  const renew=async()=>{
    if (busy.current) return;
    busy.current=true; setPending('renew'); setError(''); setNotice('');
    try {
      await mutate('/setup-capability/renew');
      setCode(''); setNotice('New code ready. You’ll find it in the DVR’s log and in setup-capability.txt. It works for 30 minutes.');
    } catch {
      setError('Could not get a new code. Reload this page and try again.');
    } finally { busy.current=false; setPending(null); }
  };
  return <Auth title="Create your DVR account" message="Choose a username and password for this DVR.">
    <form onSubmit={submit}><fieldset disabled={pending!==null}>
      <label>Username<input name="username" autoComplete="username" minLength={3} maxLength={64} required/></label>
      <label>Password (at least 12 characters)<input name="password" type="password" autoComplete="new-password" minLength={12} maxLength={256} required/></label>
      {codeRequired&&<><label>Setup code<input name="capability" type="password" autoComplete="off" aria-describedby="setup-code-help" value={code} onChange={event=>setCode(event.target.value)} required/></label>
      <p className="note" id="setup-code-help">The code shows that this DVR is yours. You’ll find it in the DVR’s log, or in <code>setup-capability.txt</code> in its data folder. If it’s too old, request a new one below.</p></>}
      {error&&<p className="error" role="alert">{error}</p>}
      <p role="status" hidden={!notice}>{notice}</p>
      <button className="primary" type="submit">{pending==='create'?'Creating account…':'Create account and continue'}</button>
      {codeRequired&&<button type="button" onClick={()=>void renew()}>{pending==='renew'?'Requesting code…':'Request new setup code'}</button>}
    </fieldset></form>
  </Auth>;
}

type Credentials = {username: FormDataEntryValue | null; password: FormDataEntryValue | null};

export function Login({done, access, forgotten, message}: {forgotten: () => void; done: (credentials: Credentials) => Promise<void>; access?: () => Promise<void>; message: string}) {
  const [error, setError] = useState(''), [pending, setPending] = useState(false);
  const submit = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = event.currentTarget, fields = new FormData(form);
    setPending(true); setError('');
    try { await done({username: fields.get('username'), password: fields.get('password')}); form.reset(); }
    catch (failure) {
      setError(failure instanceof ApiError && failure.uncertain ? 'The DVR didn’t answer. Reload the page and try again.'
        : failure instanceof Error && failure.message === 'sign-in-busy' ? 'Another sign-in is in progress. Wait a moment and try again.' : 'That username or password is wrong.');
    } finally { setPending(false); }
  };
  return <Auth title="Welcome back" message={message || 'Sign in with your DVR username and password.'}>
    {access && <button type="button" disabled={pending} onClick={() => void access()}>Continue with Cloudflare</button>}
    <form onSubmit={submit}><fieldset disabled={pending}>
      <label>Username<input name="username" autoComplete="username" required/></label>
      <label>Password<input name="password" type="password" autoComplete="current-password" required/></label>
      {error && <p className="error" role="alert">{error}</p>}
      <button className="primary" type="submit">{pending ? 'Signing in…' : 'Sign in'}</button>
      <button type="button" onClick={forgotten}>Forgot your password?</button>
    </fieldset></form></Auth>;
}
