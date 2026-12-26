"""Retained-state rollback coverage for automatic guide refresh.
Usage: python tests/automatic-guide-refresh-rollback.py NEW_ARTIFACT OLD_ARTIFACT
"""
from __future__ import annotations

import base64
from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import re
import sqlite3
import sys
from typing import Any

SPEC = importlib.util.spec_from_file_location("core_find_fixture", Path(__file__).with_name("core-find-http.py"))
assert SPEC is not None and SPEC.loader is not None
m: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(m)

REPO = Path(__file__).resolve().parents[1]
TABLES = (
    "sources", "channels", "guide_airings", "source_guides", "guide_favorites",
    "stream_secrets", "automatic_guide_refresh_status", "automatic_guide_refresh_run", "settings",
    "jobs", "recordings", "ingest_leases",
)
DPAPI_HEADER = bytes.fromhex("01000000d08c9ddf0115d1118c7a00c04fc297eb")
SAFE_CODE = re.compile(r"[a-z][a-z0-9-]{0,79}")
ALLOWED = {
    "artifact-missing", "cleanup-not-verified", "capture-created", "database-outside-owned-root",
    "database-secret-invalid-base64", "database-secret-not-native-dpapi",
    "database-backed-secrets-empty", "fixture-channels-empty", "fixture-favorites-empty",
    "fixture-guide_airings-empty", "fixture-sources-empty", "guide-channels-empty",
    "guide-channels-get-failed", "health-get-failed", "health-refresh-code-changed",
    "health-refresh-code-invalid", "health-refresh-not-quarantined", "health-refresh-source-changed",
    "health-refresh-state-missing", "health-refresh-timestamps-changed", "old-artifact-contacted-provider",
    "old-artifact-mutated-retained-state", "old-favorite-changed", "old-guide-id-changed",
    "owned-actor-missing", "owned-database-missing", "owned-sources-not-retained",
    "refresh-default-not-disabled", "reopen-contacted-provider", "required-retained-tables-missing",
    "seeded-refresh-state-invalid", "source-id-invalid", "usage-invalid",
    "new-default-off-mutated-retained-state", "new-favorite-changed",
}


def need(value: Any, label: str) -> None:
    if not value:
        raise AssertionError(label)


def rows(db_path: Path, sql: str, args: tuple[Any, ...] = ()) -> list[tuple[Any, ...]]:
    need(db_path.is_file(), "owned-database-missing")
    with closing(sqlite3.connect(db_path.resolve().as_uri() + "?mode=ro", uri=True, timeout=5)) as db:
        return db.execute(sql, args).fetchall()


def snapshot(db_path: Path) -> dict[str, list[tuple[Any, ...]]]:
    names = {str(row[0]) for row in rows(db_path, "SELECT name FROM sqlite_master WHERE type='table'")}
    need(set(TABLES) <= names, "required-retained-tables-missing")
    selected = [*TABLES, *( ["catalog_schema"] if "catalog_schema" in names else [])]
    return {name: sorted(rows(db_path, 'SELECT * FROM "' + name + '"'), key=repr) for name in selected}


def guide_channel(host: Any, from_ms: int) -> dict[str, Any]:
    status, body = host.request("GET", "/guide/channels?fromUtcMs=" + str(from_ms) + "&toUtcMs=" + str(from_ms + m.DAY))
    need(status == 200 and isinstance(body, dict) and isinstance(body.get("items"), list), "guide-channels-get-failed")
    value = next((item for item in body["items"] if isinstance(item, dict) and isinstance(item.get("id"), str)), None)
    need(value is not None, "guide-channels-empty")
    return value


def favorite(host: Any, guide_id: str) -> dict[str, Any]:
    status, changed = host.request("PUT", "/guide/channels/" + guide_id + "/favorite", {"isFavorite": True, "expectedVersion": 0})
    need(status == 200 and isinstance(changed, dict), "old-favorite-changed")
    status, current = host.request("GET", "/guide/channels/" + guide_id + "/favorite")
    need(status == 200 and isinstance(current, dict) and current == changed and current.get("isFavorite") is True, "old-favorite-changed")
    return current


def seed(db_path: Path, root: Path, source_ids: tuple[str, str]) -> tuple[str, int, int]:
    need(db_path.resolve().is_relative_to(root.resolve()), "database-outside-owned-root")
    source_rows = rows(db_path, "SELECT id,version FROM sources WHERE id IN (?,?) ORDER BY id", tuple(sorted(source_ids)))
    need(len(source_rows) == 2, "owned-sources-not-retained")
    versions = {str(item[0]): int(item[1]) for item in source_rows}
    actor = rows(db_path, "SELECT id,auth_version FROM users ORDER BY id LIMIT 1")
    need(len(actor) == 1, "owned-actor-missing")
    success_id, unknown_id = source_ids
    need(success_id != unknown_id and success_id in versions and unknown_id in versions, "source-id-invalid")
    actor_id, auth_version = str(actor[0][0]), int(actor[0][1])
    attempt, success, started = 1893455998000, 1893455995000, 1893455999000
    with closing(sqlite3.connect(db_path.resolve(), timeout=5)) as db:
        db.execute("BEGIN IMMEDIATE")
        db.execute("DELETE FROM automatic_guide_refresh_status WHERE source_id IN (?,?)", source_ids)
        db.execute("INSERT INTO automatic_guide_refresh_status(source_id,last_attempt_ms,last_success_ms,next_retry_ms,last_code,quarantined) VALUES(?,?,?,?,?,?)", (success_id, attempt - 1000, success - 1000, attempt + 60000, "ok", 0))
        db.execute("INSERT INTO automatic_guide_refresh_status(source_id,last_attempt_ms,last_success_ms,next_retry_ms,last_code,quarantined) VALUES(?,?,?,?,?,?)", (unknown_id, attempt, success, attempt + 120000, "machine-command-outcome-unknown", 1))
        db.execute("INSERT INTO automatic_guide_refresh_run(id,source_id,source_version,actor_user_id,actor_auth_version,started_ms,last_code) VALUES(1,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET source_id=excluded.source_id,source_version=excluded.source_version,actor_user_id=excluded.actor_user_id,actor_auth_version=excluded.actor_auth_version,started_ms=excluded.started_ms,last_code=excluded.last_code", (unknown_id, versions[unknown_id], actor_id, auth_version, started, "machine-command-outcome-unknown"))
        db.commit()
    seeded = rows(db_path, "SELECT source_id,last_attempt_ms,last_success_ms,last_code,quarantined FROM automatic_guide_refresh_status WHERE source_id=?", (unknown_id,))
    need(seeded == [(unknown_id, attempt, success, "machine-command-outcome-unknown", 1)], "seeded-refresh-state-invalid")
    return unknown_id, attempt, success


def native_dpapi(db_path: Path) -> None:
    secrets = rows(db_path, "SELECT protected_base64 FROM stream_secrets")
    need(secrets, "database-backed-secrets-empty")
    for (encoded,) in secrets:
        try:
            protected = base64.b64decode(encoded, validate=True)
        except Exception as error:
            raise AssertionError("database-secret-invalid-base64") from error
        need(protected[:20] == DPAPI_HEADER, "database-secret-not-native-dpapi")


def health(host: Any, source_id: str, attempt: int, success: int) -> None:
    status, body = host.request("GET", "/health")
    need(status == 200 and isinstance(body, dict), "health-get-failed")
    value = body.get("automaticGuideRefresh")
    need(isinstance(value, dict), "health-refresh-state-missing")
    need(value.get("enabled") is False, "refresh-default-not-disabled")
    need(isinstance(value.get("code"), str) and SAFE_CODE.fullmatch(value["code"]) is not None and value["code"] == "machine-command-outcome-unknown", "health-refresh-code-changed")
    need(value.get("quarantined") is True, "health-refresh-not-quarantined")
    need(value.get("sourceId") == source_id, "health-refresh-source-changed")
    need(value.get("lastAttemptMs") == attempt and value.get("lastSuccessMs") == success, "health-refresh-timestamps-changed")


def cleared_environment() -> tuple[dict[str, str], list[str]]:
    removed: dict[str, str] = {}
    for key in list(os.environ):
        normalized = key.lower().replace("_", "-")
        unsafe = (("fake" in normalized and "secret" in normalized) or ("skip" in normalized and "acl" in normalized) or ("production" in normalized and any(word in normalized for word in ("override", "bypass", "allow", "test"))))
        if unsafe:
            removed[key] = os.environ.pop(key)
    return removed, list(removed)


def run(new_artifact: Path, old_artifact: Path, state: dict[str, Any]) -> list[str]:
    checks: list[str] = state["checks"]
    m.ARTIFACT = new_artifact
    case = m.FindTests("runTest")
    root: Path | None = None
    original_authenticate = m.FindHost.authenticate
    captured: dict[str, str] = {}

    def capture_authenticate(host: Any, username: str, password: str) -> None:
        captured["username"], captured["password"] = username, password
        original_authenticate(host, username, password)

    try:
        m.FindHost.authenticate = capture_authenticate
        case.setUp()
    except Exception:
        case.doCleanups()
        candidate_root = Path(case.temp.name) if hasattr(case, "temp") else None
        state["cleanupVerified"] = candidate_root is not None and not candidate_root.exists() and m.identity.OWNED is None
        captured.clear()
        raise
    finally:
        m.FindHost.authenticate = original_authenticate
    try:
        root = Path(case.temp.name)
        need("username" in captured and "password" in captured, "owned-actor-missing")
        db_path = case.host.db
        source_ids = (case.sources["one"], case.sources["two"])
        for table in ("sources", "channels", "guide_airings"):
            need(rows(db_path, "SELECT COUNT(*) FROM " + table)[0][0] > 0, "fixture-" + table + "-empty")
        channel = guide_channel(case.host, case.from_ms)
        guide_id = str(channel["id"])
        retained_favorite = favorite(case.host, guide_id)
        need(rows(db_path, "SELECT COUNT(*) FROM guide_favorites")[0][0] > 0, "fixture-favorites-empty")
        native_dpapi(db_path)
        need(rows(db_path, "SELECT COUNT(*) FROM jobs") == [(0,)] and rows(db_path, "SELECT COUNT(*) FROM recordings") == [(0,)], "capture-created")
        checks.append("populated-private-fixture")
        provider_counts = case.fixture.counts()
        case.host.stop()
        unknown_id, attempt, success = seed(db_path, root, source_ids)
        baseline = snapshot(db_path)
        checks.append("retained-refresh-state-seeded")

        case.host.artifact = old_artifact
        case.host.start()
        case.host.authenticate(captured["username"], captured["password"])
        need(str(guide_channel(case.host, case.from_ms)["id"]) == guide_id, "old-guide-id-changed")
        status, old_favorite = case.host.request("GET", "/guide/channels/" + guide_id + "/favorite")
        need(status == 200 and old_favorite == retained_favorite, "old-favorite-changed")
        case.host.stop()
        need(snapshot(db_path) == baseline, "old-artifact-mutated-retained-state")
        need(case.fixture.counts() == provider_counts, "old-artifact-contacted-provider")
        checks.append("old-rollback-read-only")

        case.host.artifact = new_artifact
        case.host.start()
        case.host.authenticate(captured["username"], captured["password"])
        health(case.host, unknown_id, attempt, success)
        status, reopened_favorite = case.host.request("GET", "/guide/channels/" + guide_id + "/favorite")
        need(status == 200 and reopened_favorite == retained_favorite, "new-favorite-changed")
        guide_channel(case.host, case.from_ms)
        case.host.stop()
        need(snapshot(db_path) == baseline, "new-default-off-mutated-retained-state")
        need(case.fixture.counts() == provider_counts, "reopen-contacted-provider")
        checks.append("new-default-off-retained")
        return checks
    finally:
        try:
            case.host.stop()
        finally:
            cleanups_ok = case.doCleanups()
            captured.clear()
            state["cleanupVerified"] = cleanups_ok and root is not None and not root.exists() and m.identity.OWNED is None


def failure_label(error: Exception) -> str:
    if isinstance(error, AssertionError) and str(error) in ALLOWED:
        return str(error)
    return type(error).__name__


def main() -> int:
    result: dict[str, Any] = {"passed": False, "checks": [], "cleanupVerified": False}
    removed: dict[str, str] = {}
    try:
        need(len(sys.argv) == 3, "usage-invalid")
        new_artifact, old_artifact = (Path(value).resolve() for value in sys.argv[1:])
        need(all((artifact / "Dvr.Host.dll").is_file() for artifact in (new_artifact, old_artifact)), "artifact-missing")
        removed, _ = cleared_environment()
        result["checks"] = run(new_artifact, old_artifact, result)
        need(result["cleanupVerified"], "cleanup-not-verified")
        result["passed"] = True
        result["checks"].append("cleanup-verified")
    except Exception as error:
        result["checks"].append(failure_label(error))
    finally:
        os.environ.update(removed)
        result["cleanupVerified"] = bool(result["cleanupVerified"] and m.identity.OWNED is None)
    print(json.dumps(result, separators=(",", ":")))
    return 0 if result["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
