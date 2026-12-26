"""Strict machine playback argument, receipt and signed refusal validation."""
from copy import deepcopy
import importlib.util
from pathlib import Path

spec = importlib.util.spec_from_file_location(
    'playback_client', Path(__file__).resolve().parents[1] / 'tools/dvr-mcp/client.py')
assert spec is not None and spec.loader is not None
client = importlib.util.module_from_spec(spec)
spec.loader.exec_module(client)

actor = 'Actor.literal'
owner = 'Owner.literal'
create = {client.ACTOR: actor, 'owner_id': owner, 'recording_id': 'Recording.literal'}
owned = {client.ACTOR: actor, 'owner_id': owner, 'lease_id': 'Lease.literal'}
receipt = {
    'id': 'Lease.literal', 'recordingId': 'Recording.literal', 'ownerId': owner,
    'actorUserId': actor, 'actorAuthVersion': 1, 'state': 'active',
    'expiresAtUtc': '2026-11-05T12:30:00.123+00:00',
    'leaseSeconds': 6, 'renewAfterSeconds': 2,
}


def refuses(operation, code='response-invalid'):
    try:
        operation()
    except client.SafeError as error:
        assert error.code == code
    else:
        raise AssertionError('invalid playback contract accepted')


assert len(client.TOOL_ARGUMENTS) == 6
assert len(client.TOOL_ARGUMENTS) + len(client.FULL_TOOL_ARGUMENTS) == 31
for name in sorted(client.PLAYBACK_TOOLS):
    args = create if name == 'create_playback_lease' else owned
    assert client.validate_arguments(name, args, 'full') == args
    refuses(lambda: client.validate_arguments(name, args, 'metadata'), 'unknown-tool')
    for field in args:
        for bad in (None, True, False, 1, '', 'a/b', 'a b', 'a%2Fb', 'a\n', '\ud800'):
            malformed = dict(args, **{field: bad})
            refuses(lambda: client.validate_arguments(name, malformed, 'full'), 'invalid-arguments')
        malformed = dict(args)
        del malformed[field]
        refuses(lambda: client.validate_arguments(name, malformed, 'full'), 'invalid-arguments')
    refuses(lambda: client.validate_arguments(name, dict(args, extra=True), 'full'), 'invalid-arguments')
    for field, maximum in ((client.ACTOR, 256), ('owner_id', 128),
                           ('recording_id' if name == 'create_playback_lease' else 'lease_id', 128)):
        boundary = dict(args, **{field: 'X' * maximum})
        assert client.validate_arguments(name, boundary, 'full') == boundary
        boundary[field] += 'X'
        refuses(lambda: client.validate_arguments(name, boundary, 'full'), 'invalid-arguments')
    states = ('active', 'released', 'expired') if name == 'get_playback_lease' else (
        ('released',) if name == 'release_playback_lease' else ('active',))
    status = 201 if name == 'create_playback_lease' else 200
    for state in states:
        dto = dict(receipt, state=state)
        assert client.validate_playback_reply(name, args, status, dto) is dto
    valid = dict(receipt, state=states[0])
    for field in valid:
        malformed = dict(valid)
        del malformed[field]
        refuses(lambda: client.validate_playback_reply(name, args, status, malformed))
    for field, bad in (
        ('id', ''), ('id', 'a/b'), ('id', 'x' * 129),
        ('recordingId', 'a/b'), ('recordingId', 'x' * 129),
        ('ownerId', owner.swapcase()), ('actorUserId', actor.swapcase()),
        ('actorAuthVersion', True), ('actorAuthVersion', 0),
        ('actorAuthVersion', client.MAX_VERSION + 1),
        ('leaseSeconds', True), ('leaseSeconds', 4), ('leaseSeconds', 3601),
        ('renewAfterSeconds', True), ('renewAfterSeconds', 1), ('renewAfterSeconds', 4),
        ('state', 'unknown'), ('state', True),
        ('expiresAtUtc', None), ('expiresAtUtc', '2026-11-05'),
        ('expiresAtUtc', '2026-11-05T12:30:00'),
        ('expiresAtUtc', '2026-11-05T12:30:00+01:00'),
        ('expiresAtUtc', '2026-02-30T12:30:00Z'),
        ('expiresAtUtc', '2026-11-05T12:30:00.123001Z'),
        ('expiresAtUtc', '2026-11-05T12:30:00.1230001Z'),
    ):
        malformed = dict(valid, **{field: bad})
        refuses(lambda: client.validate_playback_reply(name, args, status, malformed))
    target = 'recordingId' if name == 'create_playback_lease' else 'id'
    malformed = dict(valid, **{target: 'Other.literal'})
    refuses(lambda: client.validate_playback_reply(name, args, status, malformed))
    for field in ('mediaUrl', 'token', 'session', 'extra'):
        malformed = dict(valid, **{field: 'forbidden'})
        refuses(lambda: client.validate_playback_reply(name, args, status, malformed))
    for state in {'active', 'released', 'expired'} - set(states):
        malformed = dict(valid, state=state)
        refuses(lambda: client.validate_playback_reply(name, args, status, malformed))
    refuses(lambda: client.validate_playback_reply(name, args, 200 if status == 201 else 201, valid))
    for stamp in ('2026-11-05T12:30:00Z', '2026-11-05T12:30:00.12Z',
                  '2026-11-05T12:30:00.1230000+00:00'):
        dto = dict(valid, expiresAtUtc=stamp)
        assert client.validate_playback_reply(name, args, status, dto) is dto
    for code, statuses in client.PLAYBACK_PROBLEM_STATUSES.items():
        for failure_status in statuses:
            refuses(lambda: client.validate_playback_reply(name, args, failure_status, {'code': code}), code)
            refuses(lambda: client.validate_playback_reply(name, args, 418, {'code': code}))
    refuses(lambda: client.validate_playback_reply(name, args, 503, {'code': 'untrusted-backend-text'}), 'server-operation-failed')
    refuses(lambda: client.validate_playback_reply(name, args, 503, {'code': 'machine-command-outcome-unknown', 'extra': True}))

assert client.playback_path('get_playback_lease', owned) == (
    '/api/local-mcp/v1/control/playback-leases/Lease.literal'
    '?expectedActorUserId=Actor.literal&ownerId=Owner.literal')
assert client.object_body(client.playback_body('create_playback_lease', create)) == {
    'expectedActorUserId': actor, 'ownerId': owner, 'recordingId': 'Recording.literal'}
assert client.object_body(client.playback_body('renew_playback_lease', owned)) == {
    'expectedActorUserId': actor, 'ownerId': owner}


class Probe(client.Client):
    def __init__(self):
        super().__init__('http://127.0.0.1:18743', 'D:/private-state', 'full')
        self.events = []

    def _credential(self):
        self.events.append('credential')
        return b'x' * 32

    def _csrf(self):
        self.events.append('csrf')
        return 'private-csrf'

    def _signed(self, method, path, raw=b'', csrf=None, *, intent=None):
        self.events.append((method, path, raw, csrf, intent))
        raise client.SafeError('response-authentication-failed')


for name in sorted(client.PLAYBACK_TOOLS):
    probe = Probe()
    args = create if name == 'create_playback_lease' else owned
    refuses(lambda: probe.call(name, args), 'response-authentication-failed')
    requests = [event for event in probe.events if type(event) is tuple]
    assert len(requests) == 1
    method, path, raw, csrf, context = requests[0]
    assert context == (name, args)
    assert path == client.playback_path(name, args)
    if name == 'get_playback_lease':
        assert method == 'GET' and raw == b'' and csrf is None
        assert len(probe.events) == 1
    else:
        assert method == 'POST' and raw == client.playback_body(name, args)
        assert probe.events[:2] == ['credential', 'csrf']
    probe = Probe()
    refuses(lambda: probe.call(name, dict(args, owner_id=True)), 'invalid-arguments')
    assert probe.events == []

print('machine playback strict validation cases passed')
