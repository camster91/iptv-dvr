import importlib.util
from copy import deepcopy
from pathlib import Path

spec = importlib.util.spec_from_file_location("dvr_client", Path(__file__).resolve().parents[1] / "tools" / "dvr-mcp" / "client.py")
assert spec is not None and spec.loader is not None
client = importlib.util.module_from_spec(spec)
spec.loader.exec_module(client)

base = {
    "status": "ready", "utcNow": "2026-11-03T00:00:00+00:00", "displayTimezone": "America/Toronto",
    "ingestLimit": 1, "activeLocalIngests": 0, "externalSessions": "unknown", "staleGuide": False,
    "storagePolicyConfigured": True, "seriesAutomationEnabled": False, "seriesAutomationState": "paused-needs-review",
    "legacyRecordingCreationEnabled": False, "recordingCreationMode": "one-off-intent", "issues": [], "plexEnabled": False,
    "activity": {
        "quiescenceState": "open", "activeOperations": 0, "browserPlaybackLeases": 0,
        "unreleasedIngestLeases": 0, "unresolvedFinalizationOutputs": 0,
        "activeJobs": 0, "futureScheduledJobs": 0,
        "machinePlaybackLeases": 0, "machinePlaybackState": "supported",
        "canStop": False, "stopAuthorization": "unavailable",
        "admissionCoverage": "http-and-hosted-producers",
    },
}
finite = sorted(client.IMPORT_FAILURE_CODES | client.AUTOMATIC_GUIDE_REFRESH_CODES)
for code in finite:
    health = dict(base, automaticGuideRefresh={"enabled": True, "intervalHours": 6, "actorConfigured": True,
        "sourceId": "provider_a", "lastSuccessMs": 1, "lastAttemptMs": 2, "nextRetryMs": 3,
        "code": code, "quarantined": code == "machine-command-outcome-unknown"})
    assert client.validate_health_reply({}, 200, health) is health
for malformed in (
    dict(base, automaticGuideRefresh={"enabled": True, "intervalHours": 5, "actorConfigured": True, "sourceId": None, "lastSuccessMs": None, "lastAttemptMs": None, "nextRetryMs": None, "code": "ok", "quarantined": False}),
    dict(base, automaticGuideRefresh={"enabled": True, "intervalHours": 6, "actorConfigured": True, "sourceId": "provider_a", "lastSuccessMs": 5, "lastAttemptMs": 2, "nextRetryMs": None, "code": "ok", "quarantined": False}),
    dict(base, automaticGuideRefresh={"enabled": True, "intervalHours": 6, "actorConfigured": True, "sourceId": "provider_a", "lastSuccessMs": None, "lastAttemptMs": 1, "nextRetryMs": 2, "code": "raw exception", "quarantined": False}),
):
    try:
        client.validate_health_reply({}, 200, malformed)
    except client.SafeError as error:
        assert error.code == "response-invalid"
    else:
        raise AssertionError("malformed automatic refresh health accepted")
for status, code in ((403, "machine-actor-revoked"), (409, "machine-actor-changed")):
    try:
        client.validate_health_reply({}, status, {"code": code})
    except client.SafeError as error:
        assert error.code == code
    else:
        raise AssertionError("machine refusal accepted as health")
valid_health = deepcopy(base)
valid_health["automaticGuideRefresh"] = deepcopy(health["automaticGuideRefresh"])
count_fields = (
    "activeOperations", "browserPlaybackLeases", "unreleasedIngestLeases",
    "unresolvedFinalizationOutputs", "activeJobs", "futureScheduledJobs",
)
activity_accepted = 0
for phase in ("open", "draining", "held"):
    for counts in ((0,) * len(count_fields), tuple(range(1, len(count_fields) + 1))):
        candidate = deepcopy(valid_health)
        candidate["activity"].update(zip(count_fields, counts))
        candidate["activity"]["quiescenceState"] = phase
        for machine_count in (0, 1, 128):
            candidate["activity"]["machinePlaybackLeases"] = machine_count
            assert client.validate_health_reply({}, 200, candidate) is candidate
            activity_accepted += 1
        candidate["activity"].update(machinePlaybackState="unsupported", machinePlaybackLeases=None)
        assert client.validate_health_reply({}, 200, candidate) is candidate
        activity_accepted += 1

invalid_activities = []
for changes in (
    {"canStop": True},
    {"machinePlaybackLeases": None},
    {"machinePlaybackLeases": 0, "machinePlaybackState": "unsupported"},
    {"machinePlaybackLeases": True},
    {"machinePlaybackLeases": False},
    {"machinePlaybackLeases": -1},
    {"machinePlaybackLeases": 0.0},
    {"machinePlaybackLeases": "0"},
    {"machinePlaybackState": "unknown"},
    {"machinePlaybackState": None},
    {"machinePlaybackState": True},
    {"machinePlaybackLeases": True, "machinePlaybackState": "unsupported"},
    {"quiescenceState": "closed"},
    {"extra": 0},
    {"admissionCoverage": "http"},
    {"stopAuthorization": "granted"},
):
    activity = deepcopy(base["activity"])
    activity.update(changes)
    invalid_activities.append(activity)
missing_field = deepcopy(base["activity"])
del missing_field["activeOperations"]
invalid_activities.append(missing_field)
for name in count_fields:
    for value in (True, False, -1):
        activity = deepcopy(base["activity"])
        activity[name] = value
        invalid_activities.append(activity)

activity_rejected = 0
for activity in invalid_activities:
    candidate = deepcopy(valid_health)
    candidate["activity"] = activity
    try:
        client.validate_health_reply({}, 200, candidate)
    except client.SafeError as error:
        assert error.code == "response-invalid"
        activity_rejected += 1
    else:
        raise AssertionError("malformed activity health accepted")

print("automatic refresh health finite cases:", len(finite))
print("activity health accepted cases:", activity_accepted)
print("activity health rejected cases:", activity_rejected)
