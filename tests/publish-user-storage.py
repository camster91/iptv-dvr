"""Release preparation and rollback against disposable DBs and fake scheduler/network surfaces."""
import importlib.util
import io
import json
import re
import shutil
import sqlite3
import tempfile
import unittest
from contextlib import closing, ExitStack
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
from urllib.parse import urlparse

spec = importlib.util.spec_from_file_location('release',Path(__file__).resolve().parents[1]/'ops/publish-user-dvr.py')
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class ReleaseTests(unittest.TestCase):
    def exercise(self, failure=None):
        with tempfile.TemporaryDirectory(prefix='dvr-release-options-') as folder, ExitStack() as mocks:
            root = Path(folder)
            old, new = 'app-old','app-new'
            state, copied, spool, archive = [root/name for name in ('old-state','new-state','capture','archive')]
            state.mkdir()
            with closing(sqlite3.connect(state/'dvr.sqlite3')) as db:
                db.executescript("""
                CREATE TABLE jobs(state TEXT,start_ms INTEGER);
                CREATE TABLE recordings(id TEXT,status TEXT,deletion_state TEXT,has_media INTEGER,finished_ms INTEGER);
                CREATE TABLE recording_segments(recording_id TEXT);
                CREATE TABLE capture_spools(recording_id TEXT);
                CREATE TABLE playback_leases(ended_ms INTEGER,expires_ms INTEGER);
                """)
            launcher = root/'start.ps1'
            legacy_provider = "(Join-Path $PSScriptRoot 'cloudflare-state/provider-http-network.json')"
            original = (f"$providerHttp = Get-Content -LiteralPath {legacy_provider} -Raw | ConvertFrom-Json\r\n"
                        f"$env:DVR_STATE_ROOT = '{state}'\r\nPush-Location -LiteralPath (Join-Path $PSScriptRoot '{old}')\r\n").encode()
            launcher.write_bytes(original)
            for package in (old,new):
                app = root/package
                (app/'wwwroot/assets').mkdir(parents=True)
                (app/'Dvr.Host.dll').write_bytes(b'host')
                (app/'wwwroot/index.html').write_bytes(b'<script src="/assets/a.js"></script>')
                (app/'wwwroot/assets/a.js').write_bytes(b'fixture')
            settings={'quotaBytes':2*1024**3,'freeSpaceReserveBytes':1024**3,'storageRootApproved':True,
                      'storagePolicyApproved':True,'storageRoot':str(root/'media')}
            running = True
            launches = []
            def environment():
                return dict(re.findall(r"\$env:(\w+) = '([^']*)'",launcher.read_text()))
            owner = SimpleNamespace(pid=4321,environ=environment,children=lambda:[],is_running=lambda:running)
            def current():
                return new if new in launcher.read_text() else old
            def serve(expected):
                self.assertTrue(running)
                self.assertEqual(current(),expected)
                return owner
            def task(action):
                nonlocal running
                running=action=='Start'
                if running: launches.append((current(),environment()['DVR_STATE_ROOT']))
            def copy(command,**unused):
                if failure=='copy': raise RuntimeError('copy failed')
                shutil.copytree(state,copied)
                return '{"databaseIntegrity":"ok"}'
            def opened(request,timeout=0):
                path = urlparse(request if isinstance(request,str) else request.full_url).path
                method = 'GET' if isinstance(request,str) else request.get_method()
                if path == '/':
                    if failure in ('after-start','new-booking','new-viewer') and current()==new:
                        with closing(sqlite3.connect(copied/'dvr.sqlite3')) as db,db:
                            db.execute("INSERT INTO jobs VALUES('scheduled',9999999999999)")
                            if failure=='new-booking': db.execute("INSERT INTO capture_spools VALUES('new')")
                            if failure=='new-viewer': db.execute("INSERT INTO playback_leases VALUES(NULL,9999999999999)")
                        raise RuntimeError('verification failed')
                    return io.BytesIO((root/current()/'wwwroot/index.html').read_bytes())
                if path=='/assets/a.js': return io.BytesIO(b'fixture')
                if path=='/api/v1/settings' and method=='PATCH':
                    settings['quotaBytes']=json.loads(request.data)['quotaBytes']
                values={'/api/v1/session':{'userId':'same-user'},'/api/v1/csrf':{'csrfToken':'fixture'},
                        '/api/v1/settings':settings,'/api/v1/sources':{'items':[]},
                        '/api/v1/activity/quiescence':dict.fromkeys(('activeOperations','browserPlaybackLeases','machinePlaybackLeases',
                            'unreleasedIngestLeases','unresolvedFinalizationOutputs','activeJobs'),0)|{'id':'held'}}
                return io.BytesIO(json.dumps(values[path]).encode())
            for name,value in {'root':root,'launcher':launcher,'home_paths':lambda:(copied,spool,archive),
                               'port_open':lambda port:running,'task_action':task,'serving_process':serve}.items():
                mocks.enter_context(patch.object(release,name,value))
            mocks.enter_context(patch.object(release.urllib.request,'build_opener',return_value=SimpleNamespace(open=opened)))
            mocks.enter_context(patch.object(release.subprocess,'check_output',side_effect=copy))
            if failure:
                with self.assertRaises(RuntimeError): release.deploy(old,new,{},True,True)
            else:
                release.deploy(old,new,{},True,True)
            self.assertTrue(running)
            if failure=='copy':
                self.assertEqual(launcher.read_bytes(),original)
                self.assertEqual(launches,[(old,str(state))])
            else:
                self.assertNotIn(legacy_provider,launcher.read_text())
                self.assertIn(f"(Join-Path '{copied}' 'provider-http-network.json')",launcher.read_text())
                if failure=='after-start':
                    self.assertEqual(launches,[(new,str(copied)),(old,str(copied))])
                else:
                    self.assertEqual(launches,[(new,str(copied))])
                if failure:
                    for path,count in ((state,0),(copied,1)):
                        with closing(sqlite3.connect(path/'dvr.sqlite3')) as db:
                            self.assertEqual(db.execute('SELECT count(*) FROM jobs').fetchone()[0],count)
                else:
                    self.assertEqual(settings['quotaBytes'],512*1024**3)
                    self.assertEqual(environment()['Dvr__CaptureSpoolQuotaBytes'],str(100*1024**3))

    def test_success(self): self.exercise()
    def test_copy_failed(self): self.exercise('copy')
    def test_preserve_authoritative_state_on_rollback(self): self.exercise('after-start')
    def test_preserve_newly_booked_job_and_candidate(self): self.exercise('new-booking')
    def test_new_viewer_retains_candidate(self): self.exercise('new-viewer')
    def test_public_or_foreign_tuner_listener_refused(self):
        foreign=SimpleNamespace(status='LISTEN',laddr=SimpleNamespace(port=18747,ip='0.0.0.0'),pid=77)
        with patch.object(release.psutil,'net_connections',return_value=[foreign]),self.assertRaises(RuntimeError):
            release.check_tuner_port(SimpleNamespace(pid=66),18747)


if __name__=='__main__':
    unittest.main()
