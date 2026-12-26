"""Sequential frozen-package HTTP/official-SDK qualification with owned cleanup."""
import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

REPO = Path(__file__).resolve().parents[1]
def load(name):
    spec = importlib.util.spec_from_file_location(name.replace('-', '_'), REPO/'tests'/f'{name}.py')
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module
core = load('core-flow-live')
owned = load('access-sso-real-browser')
TESTS = '''local-mcp-http local-mcp-metadata-http local-mcp-control-http local-mcp-control-guards
local-mcp-control-writes-http local-mcp-library-fault-http local-mcp-storage-control-http
local-mcp-recording-intents-http local-mcp-recording-intent-fault-http local-mcp-channel-control-http
local-mcp-channel-page-budget-http local-mcp-full-refresh-fence-http local-mcp-provider-refresh-http
local-mcp-provider-refresh-guards-http local-mcp-provider-refresh-input-http local-mcp-provider-actor-unicode-http
local-mcp-stdio local-mcp-control-stdio local-mcp-recording-intent-stdio local-mcp-channel-stdio
local-mcp-stdio-bounds local-mcp-provider-refresh-stdio local-mcp-provider-admin-http local-mcp-provider-admin-stdio
local-mcp-provider-create-http local-mcp-provider-create-stdio guide-details-http guide-details-history-http
guide-details-stdio guide-channels-http access-sso-http machine-playback-http machine-playback-sdk
activity-media-lifetime-http'''.split()
def manifest(root):
    return {str(p.relative_to(root)): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in sorted(root.rglob('*')) if p.is_file() and '__pycache__' not in p.parts}

def run(args):
    artifact = args.artifact.resolve(strict=True)
    core.need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-must-be-private-scratch')
    frozen = manifest(artifact)
    sdk = manifest(REPO/'tools/dvr-mcp')
    receipt = {'passed': False, 'artifact': str(artifact), 'artifactManifest': frozen,
               'sdkManifest': sdk, 'runs': []}
    output = args.output.resolve()
    core.need(not output.exists(), 'fresh-evidence-required')
    env = {k:v for k,v in os.environ.items() if not k.upper().startswith('PYTHON')}
    env.update(TEMP=str(core.SCRATCH), TMP=str(core.SCRATCH), TMPDIR=str(core.SCRATCH))
    python = REPO/'.tools/dvr-mcp-runtime/Scripts/python.exe'
    def save(): output.write_text(json.dumps(receipt, indent=2), encoding='utf-8')
    save()
    for test in TESTS:
        core.memory_guard()  # A failed guard aborts; no retry fall-through.
        core.need(manifest(artifact) == frozen and manifest(REPO/'tools/dvr-mcp') == sdk, 'frozen-input-changed')
        job = owned.Job()
        result = {'test': test, 'passed': False, 'descendantCleanupVerified': False}
        # Wait for assignment to the Windows Job BEFORE executing any test code.
        bootstrap = "import sys,json,runpy; a=json.loads(sys.stdin.readline()); sys.argv=a; runpy.run_path(a[0],run_name='__main__')"
        process = None
        with tempfile.TemporaryFile() as out, tempfile.TemporaryFile() as err:
            try:
                process = subprocess.Popen([str(python), '-c', bootstrap], stdin=subprocess.PIPE,
                    stdout=out, stderr=err, cwd=REPO, env=env, creationflags=subprocess.CREATE_NO_WINDOW)
                job.assign(process)
                process.communicate(json.dumps([str(REPO/'tests'/f'{test}.py'),str(artifact)]).encode()+b'\n', timeout=args.timeout)
                result['exitCode'] = process.returncode
                size = out.tell()
                core.need(size <= 1024*1024, 'test-output-limit')
                out.seek(0)
                lines = out.read().decode('utf-8').splitlines()
                value = json.loads(lines[-1])
                # Persist finite summaries, never arbitrary stdout, stderr or IDs.
                result['passed'] = process.returncode == 0 and value.get('passed') is True
                result['fixtureCleanupVerified'] = value.get('cleanupVerified')
                if type(value.get('count')) is int: result['count'] = value['count']
                if isinstance(value.get('failure'), str) and value['failure'].replace('-', '').isalnum(): result['failure'] = value['failure'][:120]
            except subprocess.TimeoutExpired:
                result['failure'] = 'test-deadline-exceeded'
            except Exception:
                result['failure'] = 'test-run-or-result-invalid'
            finally:
                try:
                    job.stop()
                    if process is not None: process.wait(timeout=10)
                    result['descendantCleanupVerified'] = True
                except Exception:
                    result['passed'] = False
                    result['failure'] = 'owned-descendant-cleanup-failed'
        receipt['runs'].append(result)
        save()
        print(test, 'PASS' if result['passed'] else 'FAIL', flush=True)
        if not result['passed']: return 1
    core.need(manifest(artifact) == frozen and manifest(REPO/'tools/dvr-mcp') == sdk, 'frozen-input-changed')
    receipt['passed'] = True
    save()
    return 0

if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('artifact', type=Path)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--timeout', type=int, default=240)
    sys.exit(run(parser.parse_args()))
