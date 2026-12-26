import {useState} from 'react';
import {Auth} from './SignIn';
import {mutate as send} from './api';
import {object, text, type Mutate} from './core';

const refusals: Record<string, string> = {
  'password-wrong': 'Your current password is wrong.',
  'password-length': 'The new password needs at least 12 characters.',
  'password-code-wrong': 'That code is wrong or too old. Get a new one and try again.',
  'password-rate-limited': 'That was wrong too often. Wait five minutes and try again.',
  'local-sign-in-disabled': 'This DVR signs you in through Cloudflare, so it has no password of its own.',
};
const refusal = (error: unknown) => refusals[text((error as {message?: unknown} | null)?.message)] ?? 'The DVR didn’t confirm that. Reload the page and check.';

/** Settings: another password for this DVR. */
export function PasswordPanel({mutate}: {mutate: Mutate}) {
  const [busy, setBusy] = useState(false), [message, setMessage] = useState(''), [problem, setProblem] = useState('');
  const change = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = event.currentTarget, fields = new FormData(form), password = fields.get('new');
    setMessage(''); setProblem('');
    if (password !== fields.get('again')) { setProblem('The two new passwords aren’t the same.'); return; }
    setBusy(true);
    try { await mutate('/password', {current: fields.get('current'), password}); form.reset(); setMessage('Password changed. Other devices have to sign in again.'); }
    catch (error) { setProblem(refusal(error)); } finally { setBusy(false); }
  };
  return <section className="panel"><details><summary>Password</summary>
    <form onSubmit={event => void change(event)}><fieldset disabled={busy}>
      <label>Current password<input name="current" type="password" autoComplete="current-password" maxLength={256} required/></label>
      <label>New password (at least 12 characters)<input name="new" type="password" autoComplete="new-password" minLength={12} maxLength={256} required/></label>
      <label>New password again<input name="again" type="password" autoComplete="new-password" minLength={12} maxLength={256} required/></label>
      <p className="note">Your other devices are signed out. Access keys you made for assistants stop working and have to be made again. Recordings and series go on.</p>
      <p><button className="primary">{busy ? 'One moment…' : 'Change password'}</button></p>
    </fieldset></form>
    {problem && <p className="error" role="alert">{problem}</p>}
    {message && <p role="status">{message}</p>}
  </details></section>;
}

/** Sign-in page: no e-mail to send a link to, so the proof is a code in a file on the DVR's own computer. */
export function ForgottenPassword({back, done}: {back: (message: string) => void; done: (credentials: {username: string; password: string}) => Promise<void>}) {
  const [file, setFile] = useState(''), [busy, setBusy] = useState(false), [problem, setProblem] = useState('');
  const run = async (work: () => Promise<void>) => {
    setBusy(true); setProblem('');
    try { await work(); } catch (error) { setProblem(refusal(error)); } finally { setBusy(false); }
  };
  const ask = () => run(async () => setFile(text(object(await send('/password/forgotten')).file)));
  const reset = (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const fields = new FormData(event.currentTarget), password = String(fields.get('new') ?? '');
    void run(async () => {
      const username = text(object(await send('/password/reset', {code: fields.get('code'), password})).username);
      try { await done({username, password}); } catch { back(`Password changed. Sign in as ${username}.`); }
    });
  };
  return <Auth title="Forgot your password?" message="The DVR writes a code into a file on the computer it runs on. With that code you choose another password.">
    {file === '' ? <button type="button" className="primary" disabled={busy} onClick={() => void ask()}>{busy ? 'One moment…' : 'Write the code'}</button>
      : <form onSubmit={reset}><fieldset disabled={busy}>
        <p role="status">{/[\\/]/.test(file) ? <>Open this file on this computer: <code style={{overflowWrap: 'anywhere'}}>{file}</code></>
          : <>Open the file <code>{file}</code> in the DVR’s data folder, on the computer it runs on.</>} The code works for 30 minutes.</p>
        <label>Code<input name="code" autoComplete="one-time-code" autoCapitalize="characters" spellCheck={false} maxLength={40} required/></label>
        <label>New password (at least 12 characters)<input name="new" type="password" autoComplete="new-password" minLength={12} maxLength={256} required/></label>
        <button className="primary" type="submit">{busy ? 'One moment…' : 'Change password and sign in'}</button>
        <button type="button" onClick={() => void ask()}>Write a new code</button>
      </fieldset></form>}
    {problem && <p className="error" role="alert">{problem}</p>}
    <button type="button" disabled={busy} onClick={() => back('')}>Back to sign in</button>
  </Auth>;
}
