"""Tries the update button for real: installs a new version over an old one, then one that is broken and has to be undone.
Works on a copy in a throwaway folder, with its own stand-in for GitHub. Windows only. Takes a few minutes.
Usage: python packaging/try-update.py <folder of the old version> <iptv-dvr-X.Y.Z-win-x64.zip of the new one> [port]"""
import hashlib
import http.cookiejar
import http.server
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid
import zipfile


def main():
    old, new = pathlib.Path(sys.argv[1]).resolve(), pathlib.Path(sys.argv[2]).resolve()
    port = int(sys.argv[3]) if len(sys.argv) > 3 else 18804
    base, version = f'http://127.0.0.1:{port}', re.fullmatch(r'iptv-dvr-(\d+\.\d+\.\d+)-win-x64\.zip', new.name)[1]
    repository = json.loads((old / 'update.json').read_text())['repository']
    root = pathlib.Path(tempfile.mkdtemp(prefix='iptv-dvr-try-update-'))
    app, state, files = root / 'app', root / 'state', root / 'files'
    shutil.copytree(old, app)
    files.mkdir()
    # What an installer leaves there, and what an owner may add.
    (app / 'unins000.exe').write_text('uninstaller')
    (app / 'Install-Service.ps1').unlink(missing_ok=True)
    offered = {}

    class GitHub(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path == f'/repos/{repository}/releases/latest':
                body = json.dumps(offered).encode()
                self.send_response(200)
                self.send_header('Content-Length', str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
            file = files / self.path.rsplit('/', 1)[1]
            self.send_response(200)
            self.send_header('Content-Length', str(file.stat().st_size))
            self.end_headers()
            with file.open('rb') as stream:
                shutil.copyfileobj(stream, self.wfile)

        def log_message(self, *_):
            pass

    server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), GitHub)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    here = f'http://127.0.0.1:{server.server_port}'

    def offer(wanted, zip_file):
        name = f'iptv-dvr-{wanted}-win-x64.zip'
        if zip_file != files / name:
            shutil.copy(zip_file, files / name)
        with (files / name).open('rb') as stream:
            (files / 'SHA256SUMS').write_text(f"{hashlib.file_digest(stream, 'sha256').hexdigest()}  {name}\n")
        link = f'{here}/{repository}/releases/download/v{wanted}/'
        offered.update(tag_name='v' + wanted, html_url=f'{here}/{repository}/releases/tag/v{wanted}', assets=[
            {'name': x, 'size': (files / x).stat().st_size, 'browser_download_url': link + x} for x in (name, 'SHA256SUMS')])

    environment = {k: v for k, v in os.environ.items() if not k.upper().startswith('DVR')}
    environment.update(DVR_STATE_ROOT=str(state), DVR_MEDIA_ROOT=str(root / 'media'), Dvr__ListenUrl=base, Dvr__UpdateServer=here,
                       DVR_ALLOW_SYNTHETIC_LOOPBACK='true', Dvr__PlexTunerPort='0')
    browser = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    csrf = ''

    def call(path, body=None):
        headers = {'Content-Type': 'application/json', 'Origin': base, 'X-DVR-CSRF': csrf, 'Idempotency-Key': str(uuid.uuid4())}
        request = urllib.request.Request(base + path, None if body is None else json.dumps(body).encode(), headers)
        try:
            with browser.open(request, timeout=20) as answer:
                return answer.status, json.loads(answer.read() or b'null')
        except urllib.error.HTTPError as error:
            return error.code, json.loads(error.read() or b'null')

    def token():
        nonlocal csrf
        csrf = call('/api/v1/csrf')[1]['csrfToken']

    def until(what, seconds, test):
        end = time.time() + seconds
        while time.time() < end:
            try:
                found = test()
                if found:
                    return found
            except (urllib.error.URLError, OSError, ValueError):
                pass
            time.sleep(1)
        raise AssertionError(f'{what} did not happen in {seconds} seconds')

    def check(what, right):
        assert right, f'NOT OK: {what}'
        print('ok:', what, flush=True)

    def report():
        status, answer = call('/api/v1/app-update')
        return answer if status == 200 else None

    def install(wanted):
        """Presses the button and waits for how it ended."""
        assert call('/api/v1/app-update/check', {})[1]['latest']['version'] == wanted
        status, answer = call('/api/v1/app-update/install', {'version': wanted})
        assert status == 200, answer

        def ended():
            now = report()
            if now and now['problem']:
                raise AssertionError(now['problem'])
            return now if now and not now['step'] and now['result'] and now['result']['to'] == wanted else None
        return until('the update', 900, ended)

    try:
        subprocess.Popen([str(app / 'Dvr.Host.exe')], cwd=app, env=environment, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        until('the start', 120, lambda: call('/api/v1/setup')[0] == 200)
        token()
        assert call('/api/v1/setup', {'username': 'owner', 'password': 'only for this test'})[0] == 201
        assert call('/api/v1/session', {'username': 'owner', 'password': 'only for this test'})[0] == 200
        token()
        first = report()
        check(f"version {first['version']} can update itself", first['oneClick'])

        offer(version, new)
        done = install(version)
        check(f'version {version} was installed, with the same account and sign-in', done['version'] == version and done['result']['state'] == 'updated')
        check('what was not part of the app is still there', (app / 'unins000.exe').read_text() == 'uninstaller')
        check('no copies are left behind', {x.name for x in root.iterdir()} - {'media'} == {'app', 'files', 'state'})
        check('it can update itself again', done['oneClick'] and done['latest'] is None)

        # The same version under another number, with a part that doesn't work.
        high = version.rsplit('.', 1)[0] + '.99'
        broken = files / f'iptv-dvr-{high}-win-x64.zip'
        with zipfile.ZipFile(new) as good, zipfile.ZipFile(broken, 'w', zipfile.ZIP_STORED) as bad:
            for item in good.infolist():
                data = good.read(item)
                if item.filename == 'iptv-dvr/Dvr.Host.dll':
                    # Only the number Windows shows is changed; it is stored as text of the same length.
                    was, now = version.encode('utf-16-le'), high.encode('utf-16-le')
                    if len(was) != len(now):
                        raise SystemExit('Give the new version a last number of two digits, such as 0.0.12.')
                    data = data.replace(was, now)
                if item.filename == 'iptv-dvr/Dvr.Core.dll':
                    data = b'this is not a program'
                bad.writestr(item, data)
        offer(high, broken)
        done = install(high)
        check(f'a broken version {high} was undone', done['version'] == version and done['result']['state'] == 'rolled-back')
        check('the account still works', call('/api/v1/app-settings')[0] == 200)
        check('the owner is told', high in json.dumps(call('/api/v1/health/warnings')[1]))
        check('nothing of the broken one is left', {x.name for x in root.iterdir()} - {'media'} == {'app', 'files', 'state'} and (app / 'Dvr.Core.dll').stat().st_size > 1000)
        print('Updating works.')
    except BaseException:
        for log in sorted((state / 'logs').glob('*')):
            print('---', log.name, log.read_text(errors='replace')[-2500:], sep='\n')
        print(sorted(str(x.relative_to(root)) for x in [*root.iterdir(), *(state / 'update').glob('*')]))
        raise
    finally:
        # Only what runs from this throwaway folder.
        subprocess.run(['powershell', '-NoProfile', '-Command', f"Get-Process | Where-Object {{ $_.Path -and $_.Path.StartsWith('{root}\\', [StringComparison]::OrdinalIgnoreCase) }} | Stop-Process -Force"], check=False)
        time.sleep(2)
        server.shutdown()
        shutil.rmtree(root, ignore_errors=True)


main()
