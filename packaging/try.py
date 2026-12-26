"""Starts the DVR in a throwaway folder and goes through the first setup, as a new owner would. Takes under a minute.
Usage: python packaging/try.py <folder with Dvr.Host or Dvr.Host.dll> [port]"""
import http.client
import http.cookiejar
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path


def main():
    folder = Path(sys.argv[1]).resolve()
    port = int(sys.argv[2]) if len(sys.argv) > 2 else free_port()
    program = next((p for p in (folder / 'Dvr.Host.exe', folder / 'Dvr.Host') if p.is_file()), None)
    # A plain build has no program of its own when it was made for another system.
    command = [str(program)] if program else ['dotnet', str(folder / 'Dvr.Host.dll')]
    root = Path(os.path.realpath(tempfile.mkdtemp(prefix='dvr-try-')))
    state, base = root / 'state', f'http://127.0.0.1:{port}'
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith('DVR')}
    env['DVR_STATE_ROOT'] = str(state)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    csrf, restarted = '', False

    def call(path, body=None, method=None, host=None):
        headers = {'Content-Type': 'application/json', 'Idempotency-Key': str(uuid.uuid4())}
        if csrf:
            headers['X-DVR-CSRF'] = csrf
        if host:
            headers['Host'] = host
        if body is not None:
            headers['Origin'] = base
        request = urllib.request.Request(base + path, None if body is None else json.dumps(body).encode(), headers, method=method or ('GET' if body is None else 'POST'))
        try:
            with opener.open(request, timeout=20) as answer:
                status, text = answer.status, answer.read()
        except urllib.error.HTTPError as error:
            status, text = error.code, error.read()
        try:
            return status, json.loads(text) if text else None
        except ValueError:
            return status, text

    def wait():
        for _ in range(120):
            if not restarted and process.poll() is not None:
                raise AssertionError('the DVR stopped by itself')
            try:
                if call('/api/v1/setup')[0] == 200:
                    return
            except OSError:
                pass
            time.sleep(.25)
        raise AssertionError('the DVR did not start')

    away_cookies = {}

    def away(path, body=None, host='dvr.example.test'):
        """The way a tunnel or Tailscale passes on a visitor from outside."""
        headers = {'Host': host, 'X-Forwarded-Proto': 'https', 'X-Forwarded-Host': host, 'X-Forwarded-For': '203.0.113.7', 'Content-Type': 'application/json',
                   'Idempotency-Key': str(uuid.uuid4()), 'Cookie': '; '.join(f'{k}={v}' for k, v in away_cookies.items())}
        if body is not None:
            headers.update({'Origin': f'https://{host}', 'X-DVR-CSRF': away_cookies.get('dvr_csrf', '')})
        line = http.client.HTTPConnection('127.0.0.1', port, timeout=20)
        try:
            line.request('GET' if body is None else 'POST', path, None if body is None else json.dumps(body), headers)
            answer = line.getresponse()
            cookies = answer.headers.get_all('Set-Cookie') or []
            away_cookies.update(cookie.split(';')[0].split('=', 1) for cookie in cookies)
            text = answer.read()
            return answer.status, json.loads(text) if text else None, cookies
        finally:
            line.close()

    def sign_in(password='only for this test'):
        nonlocal csrf
        csrf = ''
        csrf = call('/api/v1/csrf')[1]['csrfToken']
        assert call('/api/v1/session', {'username': 'owner', 'password': password})[0] in (200, 201, 204), 'could not sign in'
        csrf = call('/api/v1/csrf')[1]['csrfToken']

    def check(what, right):
        assert right, what
        print('ok  ', what)

    link = {'name': 'Fixture', 'playlistUrl': 'http://tv.example.test/list', 'epgUrl': None, 'enabled': True, 'clearPlaylist': False, 'clearEpg': False}
    output = open(root / 'output.txt', 'wb')
    process = subprocess.Popen([*command, f'--Dvr:ListenUrl={base}', f'--Dvr:MediaRoot={root / "first"}'], env=env, cwd=root, stdout=output, stderr=output)
    try:
        wait()
        check('starts without any settings', call('/api/v1/setup')[1] == {'setupRequired': True, 'codeRequired': False})
        check('refuses a made-up address', call('/api/v1/setup', host='evil.example')[0] == 400)
        csrf = call('/api/v1/csrf')[1]['csrfToken']
        check('makes the account', call('/api/v1/setup', {'username': 'owner', 'password': 'only for this test'})[0] == 201)
        check('makes only one account', call('/api/v1/setup', {'username': 'other', 'password': 'only for this test'})[0] == 409)
        sign_in()
        status, answer = call('/api/v1/sources', link)
        check('explains why an http link is refused', status == 422 and answer['code'] == 'source-url-requires-https')
        status, answer = call('/api/v1/app-settings', {'MaxConcurrentIngests': 2, 'AllowHttpProviders': True, 'PublicOrigin': 'https://dvr.example.test/'}, 'PUT')
        check('saves settings', status == 200 and answer['restartNeeded'])
        check('restarts when asked', call('/api/v1/app-settings/restart', {})[0] == 200)
        process.wait(30)
        restarted = True
        wait()
        sign_in()
        answer = call('/api/v1/app-settings')[1]
        check('uses the new settings', not answer['restartNeeded'] and answer['items']['MaxConcurrentIngests']['value'] == '2')
        check('accepts the http link now', call('/api/v1/sources', link)[0] == 201)
        check('found ffmpeg', answer['found']['ffmpeg'] and answer['found']['ffprobe'])
        check('changes the password', call('/api/v1/password', {'current': 'only for this test', 'password': 'the second password'})[0] == 200 and call('/api/v1/app-settings')[0] == 200)
        check('writes a code for a forgotten one', call('/api/v1/password/forgotten', {})[1] == {'file': str(state / 'password-reset.txt')})
        code = next(x[6:] for x in (state / 'password-reset.txt').read_text().splitlines() if x.startswith('Code: '))
        check('refuses a made-up code', call('/api/v1/password/reset', {'code': 'AAAAA-AAAAA', 'password': 'the third password'})[0] == 403)
        check('takes the real code', call('/api/v1/password/reset', {'code': code, 'password': 'the third password'})[1] == {'username': 'owner'})
        check('signs everyone out then', call('/api/v1/app-settings')[0] == 401)
        sign_in('the third password')
        check('backs up with one click', len(call('/api/v1/own-backups', {})[1]['items']) == 1)
        check('answers at its address away from home', away('/api/v1/csrf')[0] == 200)
        check('refuses another address', away('/api/v1/csrf', host='evil.example')[0] == 400)
        check('shows nothing there without signing in', away('/api/v1/app-settings')[0] == 401)
        check('never tells a visitor where the code is', away('/api/v1/password/forgotten', {})[1] == {'file': 'password-reset.txt'})
        status, _, cookies = away('/api/v1/session', {'username': 'owner', 'password': 'the third password'})
        check('signs in there with a cookie for https only', status == 200 and any(x.startswith('dvr_session=') and 'secure' in x.lower() and 'httponly' in x.lower() for x in cookies))
        check('works there after signing in', away('/api/v1/app-settings')[0] == 200)
        if (folder / 'wwwroot' / 'index.html').is_file():
            check('shows its pages', call('/')[0] == 200)
        print('The DVR works.')
    except BaseException:
        output.flush()
        print((root / 'output.txt').read_text(errors='replace')[-3000:], file=sys.stderr)
        log = state / 'logs' / 'dvr.log'
        print(log.read_text(errors='replace')[-3000:] if log.is_file() else 'no log', file=sys.stderr)
        raise
    finally:
        stop(process, port)
        output.close()
        for _ in range(20):
            shutil.rmtree(root, ignore_errors=True)
            if not root.exists():
                break
            time.sleep(.5)


def free_port():
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]


def stop(process, port):
    """After its restart the DVR is a process of its own, so it is found by its port, which only this test uses."""
    if process.poll() is None:
        process.kill()
    if os.name == 'nt':
        found = subprocess.run(['powershell', '-NoProfile', '-Command', f'(Get-NetTCPConnection -LocalPort {port} -State Listen -ErrorAction SilentlyContinue).OwningProcess'],
                               capture_output=True, text=True).stdout.split()
    else:
        found = subprocess.run(['pgrep', '-f', f'Dvr:ListenUrl=http://127.0.0.1:{port}'], capture_output=True, text=True).stdout.split()
    for one in {int(pid) for pid in found} - {os.getpid()}:
        try:
            os.kill(one, signal.SIGTERM)
        except OSError:
            pass


if __name__ == '__main__':
    main()
