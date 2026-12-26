"""Exercise smart guide filters and persistent channel assignment on an isolated host."""
import importlib.util
import sys
from pathlib import Path
from urllib.parse import urlencode

spec = importlib.util.spec_from_file_location('find_fixture', Path(__file__).with_name('core-find-http.py'))
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
fixture.ARTIFACT = Path(sys.argv[1]).resolve()
case = fixture.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
try:
    case.setUp()
    host = case.host

    def channels(scope, search):
        query = urlencode({'listings': scope, 'search': search})
        return host.get('/channels/page?' + query)['items']

    assert host.request('GET', '/channels/page?listings=invalid')[0] == 400
    assert host.request('GET', '/channels/page?listings=all&listings=without')[0] == 400
    assert channels('conflicts', 'Garden Hour') == []
    assert all(channel['guide_conflict'] == 1 for channel in channels('conflicts', ''))
    assert channels('with', 'Past Television') == []
    assert len(channels('without', 'Past Television')) == 1
    selected, = channels('without', 'Garden Hour')
    path = '/channels/' + selected['id']
    assert selected['guide_override_state'] == 'provider' and selected['guide_key'] == 'missing'

    status, toggled = host.request('PATCH', path, {'expectedVersion': selected['version'], 'enabled': not selected['enabled']})
    assert status == 200 and toggled['guide_override_state'] == 'provider'
    status, mapped = host.request('PATCH', path, {'expectedVersion': toggled['version'], 'enabled': True, 'guideKey': 'garden'})
    assert status == 200 and mapped['guide_key'] == 'garden'

    grouped, = channels('with', 'Garden Hour')
    assert grouped['guide_key'] == 'garden' and grouped['guide_override_state'] == 'manual'

    # A manually reassigned guide may claim a different programme. Keep it browseable
    # while refusing to prefer it for an airing.
    altered = host.get(path + '/master')
    assert altered['canPrefer'] is False
    assert host.request('PUT', path+'/master/preference', {
        'guideId': altered['guideId'], 'expectedChannelVersion': grouped['version'],
        'expectedPreferenceVersion': altered['preferenceVersion'], 'preferred': True
    })[0] == 409
    master_id = altered['guideId']
    listing, = host.get('/guide/channels?search=Garden%20Television')['items']
    show_id = listing['programmes'][0]['id']
    mismatched, = host.get('/find/airings/'+show_id+'/feeds/'+grouped['id'])['items']
    assert mismatched['guideOnly']
    selection = {'airingId':show_id,'feedId':grouped['id'],'activateFeed':'true','prePaddingSeconds':0,
                 'postPaddingSeconds':0,'acknowledgeUnverifiedCompatibility':'true','acknowledgeLateStart':'true'}
    assert host.request('GET','/recording-readiness?'+urlencode(selection))[0] == 404
    mapped_row, = host.get('/guide/channels?listings=all&search=Garden%20Hour')['items']
    assert mapped_row['id'] == master_id and mapped_row['channelVersions'] == 2

    # Use two distinct URLs for one station: the second is a safe explicit preference.
    case.fixture.feeds += [('garden','garden-hd','Garden Television HD')]
    assert host.import_source(case.sources['one'])[0] == 200
    physical, = channels('with', 'Garden Television HD')
    assert physical['enabled'] == 1
    pin_path = '/channels/'+physical['id']+'/master'
    pref = host.get(pin_path)
    assert pref['canPrefer'] and pref['guideId'] == master_id
    body = {'guideId':master_id, 'expectedChannelVersion':physical['version'],
            'expectedPreferenceVersion':pref['preferenceVersion'], 'preferred':True}
    assert host.request('PUT',pin_path+'/preference',body)[0] == 200
    assert host.request('PUT',pin_path+'/preference',body)[0] == 409
    assert host.request('PATCH', path, {'expectedVersion': selected['version'], 'enabled': True,
                                        'clearGuideKey': True})[0] == 409
    assert host.request('PATCH', path, {'enabled': True, 'restoreProviderGuide': True,
                                        'guideKey': 'contradiction'})[0] == 422

    def import_again():
        assert host.import_source(case.sources['one'])[0] == 200

    import_again()
    grouped, = channels('with', 'Garden Hour')
    assert grouped['guide_key'] == 'garden' and grouped['guide_override_state'] == 'manual'
    assert host.request('PATCH', path, {'expectedVersion': grouped['version'], 'enabled': True, 'clearGuideKey': True})[0] == 200
    import_again()
    ungrouped, = channels('without', 'Garden Hour')
    assert ungrouped['guide_key'] is None and ungrouped['guide_override_state'] == 'cleared'
    isolated, = host.get('/guide/channels?listings=all&search=Garden%20Hour')['items']
    assert isolated.get('standalone') and isolated['id'] == 'standalone-'+ungrouped['id'] and all(p['timeBlock'] for p in isolated['programmes'])
    assert host.get('/guide/channels?listings=with&search=Garden%20Hour')['items'] == []
    garden, = host.get('/guide/channels?search=Garden%20Television')['items']
    assert garden['id'] == master_id and len(garden['programmes'])
    airing = garden['programmes'][0]['id']
    first = host.get('/find/airings/' + airing + '/feeds?limit=1')
    assert first['items'][0]['id']==physical['id'] and first['items'][0]['isPreferred']
    second = host.get('/find/airings/' + airing + '/feeds?' + urlencode({'limit':1,'cursor':first['nextCursor']}))
    assert second['items'] and second['items'][0]['id'] != physical['id'] and second['nextCursor'] is None
    assert host.get(pin_path)['preferred']
    assert host.request('PATCH', path, {'expectedVersion': ungrouped['version'], 'enabled': True, 'restoreProviderGuide': True})[0] == 200
    case.fixture.feeds = [('regional' if token == 'unguided' else guide, token, name)
                          for guide, token, name in case.fixture.feeds]
    import_again()
    restored, = channels('with', 'Garden Hour')
    assert restored['guide_key'] == 'regional' and restored['guide_override_state'] == 'provider'
    print('Passed live filter, editor, stale-write refusal, manual and cleared persistence, and restored provider updates.')
finally:
    case.doCleanups()
