"""Real Settings browser/owned Host test; forwarded HTTPS is synthetic, not TLS."""
import importlib.util,json,os,subprocess
from pathlib import Path
from contextlib import closing
import sqlite3
spec=importlib.util.spec_from_file_location('credential_live_http',Path(__file__).with_name('local-api-credential-http.py'))
http=importlib.util.module_from_spec(spec);spec.loader.exec_module(http)

def browser(host,created):
    env={k:v for k,v in os.environ.items() if not k.upper().startswith('PYTHON')}
    env.update(PLAYWRIGHT_MODULE='',PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH='')
    p=subprocess.Popen(['node',str(Path(__file__).with_name('api-credentials-live-browser.mjs'))],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,env=env)
    try:
        out,err=p.communicate(json.dumps({'origin':host.origin,'dvr_session':host.browser.session,'dvr_csrf':host.browser.csrf}).encode(),timeout=90)
    finally:
        if p.poll() is None:http.core.stop(p)
    http.need(len(out)<=1024 and not err,'real-settings-browser-diagnostics')
    value=json.loads(out)
    http.need(p.returncode==0 and value.get('passed') is True,'real-settings-browser-failed')
    # Independent durable readback of the exact uniquely named browser credential.
    with closing(sqlite3.connect(host.db,timeout=5)) as db:
        rows=db.execute('SELECT scope,revoked_ms FROM api_credentials WHERE name=?',('Real browser reader',)).fetchall()
    http.need(len(rows)==1 and rows[0][0]=='read' and type(rows[0][1]) is int,'real-settings-browser-revoke-not-durable')
    http.check(True,'real-settings-browser-create-once-revoke-readback')
original=http.exercise
http.exercise=lambda host:original(host,desktop_callback=browser)
if __name__=='__main__':raise SystemExit(http.main())
