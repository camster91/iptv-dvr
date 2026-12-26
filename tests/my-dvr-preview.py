"""Run an isolated My DVR preview with synthetic provider data and disposable state."""
import importlib.util
import json
import pathlib
import signal
import sys
import threading

fixture_path = pathlib.Path(__file__).with_name('core-find-http.py')
spec = importlib.util.spec_from_file_location('my_dvr_fixture', fixture_path)
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
fixture.ARTIFACT = pathlib.Path(sys.argv[1]).resolve()
if not (fixture.ARTIFACT / 'Dvr.Host.dll').is_file():
    raise SystemExit('Pass the path to a published DVR preview.')

BaseFixture = fixture.Fixture

class PreviewFixture(BaseFixture):
    def __init__(self):
        super().__init__()
        stations = [
            ('coast', 'Coast TV', 'The Coastal Line', 'Coastal Towns'),
            ('river', 'River Life', 'River Valley', 'River Stories'),
            ('bay', 'Bay News', 'City by the Bay', 'State at 9'),
            ('summit', 'Summit TV', 'Mountain Roads', 'High Country'),
            ('lake', 'Lakeside', 'Lakeside Trails', 'Forest Paths'),
        ]
        self.feeds += [(key, key, name) for key, name, _, _ in stations]
        self.airings += [
            airing for key, _, now, upcoming in stations
            for airing in (('one', key, now, -10, 50), ('one', key, upcoming, 40, 30))
        ]

fixture.Fixture = PreviewFixture
case = fixture.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
original_authenticate = fixture.FindHost.authenticate
password = 'My-DVR-preview-only-2026!'
stop = threading.Event()
signal.signal(signal.SIGINT, lambda *_: stop.set())
signal.signal(signal.SIGTERM, lambda *_: stop.set())

def preview_login(host, username, _fixture_password):
    return original_authenticate(host, username, password)

fixture.FindHost.authenticate = preview_login
try:
    case.setUp()
    print(json.dumps({'url': case.host.origin, 'username': 'fixture-admin', 'password': password}), flush=True)
    while case.host.proc.poll() is None and not stop.wait(1):
        pass
finally:
    case.doCleanups()
