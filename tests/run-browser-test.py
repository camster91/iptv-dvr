"""Run an isolated browser regression in a Windows Job with a finite deadline."""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

def load(name):
    spec=importlib.util.spec_from_file_location(name.replace('-','_'),Path(__file__).with_name(name+'.py'))
    module=importlib.util.module_from_spec(spec);sys.modules[spec.name]=module;spec.loader.exec_module(module);return module
core=load('core-flow-live');owned=load('access-sso-real-browser')
core.memory_guard()
job=owned.Job();result={'passed':False,'cleanupVerified':False}
bootstrap="process.stdin.once('data',async b=>{const a=JSON.parse(b.toString());process.argv=[process.execPath,...a];await import(require('node:url').pathToFileURL(a[0]).href);});"
with tempfile.TemporaryFile() as out,tempfile.TemporaryFile() as err:
    child=None
    try:
        env=dict(os.environ)
        env.update(TEMP=str(core.SCRATCH),TMP=str(core.SCRATCH),TMPDIR=str(core.SCRATCH))
        child=subprocess.Popen(['node','-e',bootstrap],stdin=subprocess.PIPE,stdout=out,stderr=err,env=env,creationflags=subprocess.CREATE_NO_WINDOW)
        job.assign(child)
        child.communicate(json.dumps([str(Path(sys.argv[1]).resolve()),str(Path(sys.argv[2]).resolve()),*sys.argv[4:]]).encode(),timeout=240)
        result['exitCode']=child.returncode
        assert out.tell()<=1048576,'output-limit'
        out.seek(0);lines=out.read().decode('utf-8').splitlines()
        suite=json.loads(lines[-1]);result['suite']=suite
        checks=suite.get('checks',[])
        result['passed']=child.returncode==0 and bool(checks) and all(x.get('pass') is True for x in checks)
    except Exception:
        result['failure']='browser-run-or-result-failed'
    finally:
        job.stop()
        if child is not None:child.wait(timeout=10)
        result['cleanupVerified']=True
Path(sys.argv[3]).write_text(json.dumps(result,indent=2),encoding='utf-8')
print(json.dumps({'passed':result['passed'],'cleanupVerified':result['cleanupVerified'],
    'checks':len(result.get('suite',{}).get('checks',[])),
    'failures':[x['name'] for x in result.get('suite',{}).get('checks',[]) if not x.get('pass')]}))
sys.exit(0 if result['passed'] else 1)
