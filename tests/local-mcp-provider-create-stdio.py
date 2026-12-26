"""Native secretless provider creation through official SDK initialize/list/call."""
import asyncio
import json
import sys
import subprocess
from pathlib import Path
import importlib.util

spec = importlib.util.spec_from_file_location('admin', Path(__file__).with_name('local-mcp-provider-admin-stdio.py'))
admin = importlib.util.module_from_spec(spec)
spec.loader.exec_module(admin)
g, s, ACTOR = admin.g, admin.s, admin.ACTOR

def qualify(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    async def protocol():
        from mcp import ClientSession
        from mcp.client.stdio import StdioServerParameters, stdio_client
        params = StdioServerParameters(command=str(s.PYTHON), args=[str(s.SERVER), *s.arguments(host)], env=s.child_env(host))
        with (host.root / 'create-sdk-private.log').open('w', encoding='utf-8') as log:
            async with stdio_client(params, errlog=log) as (read, write):
                async with ClientSession(read, write) as session:
                    await session.initialize()
                    tools = {t.name: t for t in (await session.list_tools()).tools}
                    g.need('create_provider' in tools, 'create-provider-sdk-missing')
                    tool = tools['create_provider']
                    fields = {ACTOR, 'provider_id', 'expected_absent', 'name', 'enabled'}
                    g.need(set(tool.input_schema['properties']) == fields and set(tool.input_schema['required']) == fields
                           and tool.input_schema['additionalProperties'] is False, 'create-provider-schema')
                    g.need(tool.annotations.read_only_hint is False and tool.annotations.destructive_hint is True
                           and tool.annotations.open_world_hint is False and tool.annotations.idempotent_hint is False,
                           'create-provider-annotations')
                    async def call(args, code=None):
                        answer = await session.call_tool('create_provider', args)
                        s.private(answer.model_dump(by_alias=True, mode='json'), host, key)
                        g.need(answer.is_error is (code is not None), 'create-provider-sdk-error')
                        if code: g.need(answer.structured_content == {'code': code}, 'create-provider-code')
                        return answer.structured_content
                    args = {ACTOR: actor, 'provider_id': 'sdk-created', 'expected_absent': True,
                            'name': 'Synthetic provider', 'enabled': False}
                    before = g.snapshot(host)
                    receipt = await call(args)
                    g.need(receipt == {'sourceId': 'sdk-created', 'name': args['name'], 'enabled': False,
                        'version': 1, 'lastImportMs': None, 'playlistConfigured': False,
                        'epgConfigured': False, 'needsSecretProvisioning': True}, 'create-provider-receipt')
                    after = g.snapshot(host)
                    previous = before[0][0]['sources']
                    current = after[0][0]['sources']
                    g.need(len(current) == len(previous) + 1 and
                           [r for r in current if r['id'] != 'sdk-created'] == previous,
                           'create-provider-preserves-all-existing-providers')
                    g.need(admin.without_sources(before) == admin.without_sources(after) and server.counts() == g.ZERO,
                           'create-provider-no-secret-or-network-effects')
                    readback = await session.call_tool('get_provider', {ACTOR: actor, 'provider_id': 'sdk-created'})
                    g.need(not readback.is_error and readback.structured_content == receipt, 'create-provider-readback')
                    checks.append('create-provider-native-sdk-and-readback')
                    await call(args, 'provider-already-exists')
                    for field, value in [('expected_absent', False), ('expected_absent', 1), ('enabled', 0),
                                         ('name', ''), ('provider_id', '../invalid')]:
                        await call(dict(args, **{field: value}), 'invalid-arguments')
                    await call(dict(args, playlist_url='https://invalid.example'), 'invalid-arguments')
                    g.need(g.snapshot(host) == after and server.counts() == g.ZERO, 'create-provider-refusal-no-effects')
                    checks.append('create-provider-strict-refusals')
                    bridge_args=dict(args,provider_id='bridge-created')
                    def bridge(values):
                        process=subprocess.run([str(s.PYTHON),str(s.BRIDGE),*s.arguments(host)],input=json.dumps({'tool':'create_provider','arguments':values}).encode(),stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,env=s.child_env(host),timeout=35)
                        value=json.loads(process.stdout);s.private(value,host,key)
                        return process.returncode,value
                    code,value=bridge(bridge_args)
                    g.need(code==0 and value.get('isError') is False and value['structuredContent']['sourceId']=='bridge-created','provider-create-bridge-success')
                    bridge_read=await session.call_tool('get_provider',{ACTOR:actor,'provider_id':'bridge-created'})
                    g.need(not bridge_read.is_error and bridge_read.structured_content==value['structuredContent'],'provider-create-bridge-readback')
                    code,value=bridge(bridge_args)
                    g.need(code==0 and value.get('isError') is True and value['structuredContent']=={'code':'provider-already-exists'},'provider-create-bridge-conflict')
                    checks.append('provider-create-official-sdk-bridge-parity')

    try: asyncio.run(asyncio.wait_for(protocol(), timeout=90))
    except BaseException as error: raise AssertionError(admin.known(error) or 'create-provider-sdk-failed') from None

if __name__ == '__main__':
    result = g.run_case(Path(sys.argv[1]).resolve(), 'provider-create-sdk', qualify)
    print(json.dumps(result))
    sys.exit(0 if result['passed'] else 1)
