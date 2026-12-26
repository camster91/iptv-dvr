"""Private Windows HTTP acceptance for per-client read-only API credentials.

Trust model: an authenticated HTTPS browser session creates a credential once and
shows its token once. The token is entered manually into a local CurrentUser-DPAPI
client store; it is never sent again. Requests use the token secret only as an
HMAC key over framed fields, including the credential ID. This fixture never
prints tokens, keys, URLs, cookies, or response bodies.

Implemented HTTP contract (qualified only by private fixtures):
  POST /api/v1/api-credentials {"name": string} -> 201
    {"id", "name", "token", "actorUserId", "actorAuthVersion", "scope":"read"}
  GET  /api/v1/api-credentials -> 200 {"items":[metadata only]}
  POST /api/v1/api-credentials/{id}/revoke -> 204 (idempotent)

Credential transport:
  GET /api/local-mcp/v1/control/{capabilities|health|settings|jobs|recordings}
  X-DVR-API-Credential, X-DVR-API-Time, X-DVR-API-Nonce, X-DVR-API-Signature

Request MAC fields are dvr-api-credential-v1, request, credential-id, method,
raw-target, time-ms, nonce, sha256(body). Response MAC additionally includes
status and sha256(response-body). All fields are UTF-8 length-prefixed u32 BE.
"""
from __future__ import annotations

from http.cookies import SimpleCookie
from contextlib import closing
import hashlib
import base64
import hmac
import http.client
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import sqlite3
import struct
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit

SPEC = importlib.util.spec_from_file_location(
    "local_mcp_http_support", Path(__file__).with_name("local-mcp-http.py"))
assert SPEC is not None and SPEC.loader is not None
support = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(support)
core, need = support.core, support.core.need

PUBLIC_ORIGIN = "https://api-credential-fixture.example.test"
PREFIX = "/api/local-mcp/v1/control"
CHECKS: list[str] = []


def check(value: bool, label: str) -> None:
    need(value, label)
    CHECKS.append(label)


def framed_mac(key: bytes, fields: list[str]) -> str:
    digest = hmac.new(key, digestmod=hashlib.sha256)
    for field in fields:
        encoded = field.encode("utf-8")
        digest.update(struct.pack("!I", len(encoded)))
        digest.update(encoded)
    return digest.hexdigest()


def object_body(raw: bytes) -> dict:
    def unique(pairs):
        result = {}
        for key, value in pairs:
            need(key not in result, "credential-json-duplicate-field")
            result[key] = value
        return result
    try:
        value = json.loads(raw.decode("utf-8"), object_pairs_hook=unique)
    except Exception:
        raise AssertionError("credential-json-invalid") from None
    need(type(value) is dict, "credential-json-object-required")
    return value


class PublicProxy:
    """Ordinary HTTPS proxy simulation; no fabricated sessions or auth state."""
    def __init__(self, local_origin: str):
        parsed = urlsplit(local_origin)
        self.port = parsed.port
        self.local_host = "127.0.0.1:" + str(self.port)
        self.csrf: str | None = None
        self.session: str | None = None

    def request(self, method: str, path: str, payload: dict | None = None,
                extra: dict[str, str] | None = None) -> tuple[int, dict[str, str], bytes]:
        raw = b"" if payload is None else json.dumps(
            payload, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode("utf-8")
        headers = {
            "Host": self.local_host,
            "X-Forwarded-Proto": "https",
            "X-Forwarded-Host": urlsplit(PUBLIC_ORIGIN).netloc,
            "Accept": "application/json",
            "Connection": "close",
        }
        if self.csrf is not None:
            cookies = ["dvr_csrf=" + self.csrf]
            if self.session is not None:
                cookies.append("dvr_session=" + self.session)
            headers["Cookie"] = "; ".join(cookies)
        if method not in ("GET", "HEAD", "OPTIONS"):
            need(self.csrf is not None, "fixture-csrf-required")
            headers.update({"Origin": PUBLIC_ORIGIN, "X-DVR-CSRF": self.csrf,
                            "Content-Type": "application/json"})
        if extra:
            headers.update(extra)
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=20)
        try:
            connection.request(method, path, body=raw, headers=headers)
            response = connection.getresponse()
            body = response.read(262145)
            need(len(body) <= 262144, "credential-response-too-large")
            response_headers = {key.lower(): value for key, value in response.getheaders()}
            for key, value in response.getheaders():
                if key.lower() == "set-cookie":
                    cookie = SimpleCookie()
                    cookie.load(value)
                    if "dvr_csrf" in cookie:
                        self.csrf = cookie["dvr_csrf"].value
                    if "dvr_session" in cookie:
                        self.session = cookie["dvr_session"].value
            return response.status, response_headers, body
        finally:
            connection.close()

    def json(self, method: str, path: str, payload: dict | None = None,
             extra: dict[str, str] | None = None) -> tuple[int, dict]:
        status, _, raw = self.request(method, path, payload, extra)
        return status, {} if not raw else object_body(raw)


def signed_get(proxy: PublicProxy, credential_id: str, secret: bytes,
               path: str, *, allow_unsigned=False) -> tuple[int, dict]:
    stamp = str(time.time_ns() // 1_000_000)
    nonce = secrets.token_hex(16)
    signature = framed_mac(secret, [
        "dvr-api-credential-v1", "request", credential_id, "GET", path,
        stamp, nonce, hashlib.sha256(b"").hexdigest()])
    # Machine traffic is direct loopback and carries neither proxy nor session headers.
    class Loopback:
        def request(self, method, target, extra):
            conn = http.client.HTTPConnection("127.0.0.1", proxy.port, timeout=20)
            try:
                conn.request(method, target, headers=extra)
                response = conn.getresponse()
                raw = response.read(262145)
                need(len(raw) <= 262144, "credential-response-too-large")
                return response.status, {k.lower(): v for k, v in response.getheaders()}, raw
            finally:
                conn.close()
    status, headers, raw = Loopback().request("GET", path, extra={
        "X-DVR-API-Credential": credential_id,
        "X-DVR-API-Time": stamp,
        "X-DVR-API-Nonce": nonce,
        "X-DVR-API-Signature": signature,
    })
    proof = headers.get("x-dvr-api-response-signature")
    if allow_unsigned and proof is None:
        return status, object_body(raw)
    need(proof is not None and re.fullmatch(r"[0-9a-f]{64}", proof) is not None,
         "credential-response-proof-missing")
    expected = framed_mac(secret, [
        "dvr-api-credential-v1", "response", credential_id, stamp, nonce,
        str(status), hashlib.sha256(raw).hexdigest()])
    need(hmac.compare_digest(proof, expected), "credential-response-proof-invalid")
    return status, object_body(raw)


def launch(host) -> None:
    env = dict(host.env)
    env.update({
        "DVR_STATE_ROOT": str(host.state),
        "DVR_MEDIA_ROOT": str(host.media),
        "Dvr__ListenUrl": host.origin,
        "Dvr__PublicOrigin": PUBLIC_ORIGIN,
        "Dvr__LocalMcpEnabled": "true",
        "DVR_ALLOW_SYNTHETIC_LOOPBACK": "false",
        "DVR_TEST_FAKE_SECRET_STORE": "false",
        "DVR_TEST_SKIP_ACL": "false",
        "ASPNETCORE_ENVIRONMENT": "Production",
    })
    log = (host.root / "host-private.log").open("wb")
    host.logs.append(log)
    host.p = subprocess.Popen([str(core.DOT), str(host.artifact / "Dvr.Host.dll")],
        cwd=host.artifact, env=env, stdin=subprocess.DEVNULL,
        stdout=log, stderr=subprocess.STDOUT,
        creationflags=subprocess.CREATE_NO_WINDOW)
    deadline = time.monotonic() + 30
    probe = PublicProxy(host.origin)
    while True:
        need(host.p.poll() is None, "owned-host-exited-before-ready")
        try:
            status, body = probe.json("GET", "/api/v1/setup")
            if status == 200:
                need(body.get("setupRequired") in (True, False), "setup-response-invalid")
                return
        except OSError:
            pass
        need(time.monotonic() < deadline, "owned-host-readiness-timeout")
        time.sleep(.15)


def restart(host) -> None:
    core.stop(host.p)
    need(host.p.poll() is not None, "owned-host-stop-unverified")
    host.p = None
    launch(host)


def finite_refusal(status: int, body: dict, label: str) -> None:
    need(status in (401, 403, 404, 405, 409, 422), label + "-status")
    code = body.get("code")
    need(type(code) is str and re.fullmatch(r"[a-z0-9-]{1,80}", code) is not None,
         label + "-code")


def exercise(host, desktop_callback=None) -> None:
    launch(host)
    browser = PublicProxy(host.origin)
    status, csrf = browser.json("GET", "/api/v1/csrf")
    need(status == 200 and browser.csrf == csrf.get("csrfToken"), "public-csrf-unavailable")
    capability = core.beneath(host.state / "setup-capability.txt", host.root).read_text().strip()
    password = secrets.token_urlsafe(32)
    status, _ = browser.json("POST", "/api/v1/setup", {
        "username": "api-credential-fixture-admin", "password": password,
        "bootstrapCapability": capability})
    need(status == 201, "actual-public-setup-failed")
    status, _ = browser.json("POST", "/api/v1/session", {
        "username": "api-credential-fixture-admin", "password": password})
    need(status == 200 and browser.session is not None, "actual-public-login-failed")
    password = ""
    host.browser = browser  # Actual fixture login retained only in process memory.

    # Required narrow RED: an unimplemented candidate returns 404 here.
    status, created = browser.json("POST", "/api/v1/api-credentials", {
        "name": "fixture read credential"})
    need(status != 404, "api-credential-create-route-missing")
    need(status == 201, "api-credential-create-not-created")
    expected = {"id", "name", "token", "actorUserId", "actorAuthVersion", "scope"}
    need(set(created) == expected and created["name"] == "fixture read credential"
         and created["scope"] == "read" and type(created["id"]) is str
         and re.fullmatch(r"[A-Za-z0-9_.~-]{1,256}", created["id"]) is not None
         and type(created["actorUserId"]) is str and type(created["actorAuthVersion"]) is int
         and created["actorAuthVersion"] > 0 and type(created["token"]) is str,
         "api-credential-create-dto-invalid")
    credential_id, token = created["id"], created["token"]
    token_id, separator, secret_hex = token.partition(".")
    need(separator == "." and token_id == credential_id
         and re.fullmatch(r"[0-9a-f]{64}", secret_hex) is not None,
         "api-credential-token-format-invalid")
    secret = bytes.fromhex(secret_hex)
    token = secret_hex = ""  # never retain printable token material
    check(True, "api-credential-created-once")
    # Independently attest persisted native DPAPI bytes, never a plaintext verifier.
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        encrypted = base64.b64decode(db.execute(
            "SELECT protected_key FROM api_credentials WHERE id=?", (credential_id,)).fetchone()[0],
            validate=True)
    need(encrypted != secret and secret not in encrypted, "api-credential-persisted-plaintext")
    probe = core.beneath(host.root / "owned-ciphertext.dpapi", host.root)
    try:
        probe.write_bytes(encrypted)
        need(hmac.compare_digest(support.unprotect(probe), secret), "api-credential-native-dpapi-mismatch")
    finally:
        probe.unlink(missing_ok=True)
    check(True, "api-credential-native-dpapi-persistence")
    anonymous = PublicProxy(host.origin)
    anonymous.json("GET", "/api/v1/csrf")
    status, _ = anonymous.json("POST", "/api/v1/api-credentials", {"name": "refused"})
    need(status == 401, "api-credential-anonymous-create-admitted")
    status, _ = browser.json("POST", "/api/v1/api-credentials", {"name": "refused"},
                             {"Origin": "https://wrong.example.test"})
    need(status == 403, "api-credential-origin-create-admitted")
    status, _ = browser.json("POST", "/api/v1/api-credentials", {"name": "refused"},
                             {"X-DVR-CSRF": "wrong"})
    need(status == 403, "api-credential-csrf-create-admitted")
    status, _ = browser.json("POST", "/api/v1/api-credentials", {"name": "refused", "scope": "control"})
    need(status == 422, "api-credential-scope-escalation-admitted")
    check(True, "api-credential-browser-enrollment-boundaries")

    status, listed = browser.json("GET", "/api/v1/api-credentials")
    need(status == 200 and set(listed) == {"items"} and type(listed["items"]) is list,
         "api-credential-list-invalid")
    row = next((item for item in listed["items"] if item.get("id") == credential_id), None)
    need(type(row) is dict and "token" not in row and "secret" not in row
         and "ciphertext" not in row and row.get("scope") == "read"
         and row.get("actorUserId") == created["actorUserId"]
         and row.get("actorAuthVersion") == created["actorAuthVersion"],
         "api-credential-list-disclosed-or-unbound")
    check(True, "api-credential-list-redacts-secret")

    reads = {"capabilities": PREFIX + "/capabilities"}
    reads.update({name: PREFIX + "/" + name + "?expectedActorUserId=" + created["actorUserId"]
                  for name in ("health", "settings", "jobs", "recordings")})
    for name, path in reads.items():
        status, body = signed_get(browser, credential_id, secret, path)
        need(status == 200 and isinstance(body, dict), "api-credential-" + name + "-not-200")
        if name == "capabilities":
            need(body.get("scope") == "read" and body.get("actorUserId") == created["actorUserId"]
                 and body.get("actorAuthVersion") == created["actorAuthVersion"],
                 "api-credential-capabilities-actor-invalid")
    check(True, "api-credential-five-read-surface")
    desktop_revoked = (desktop_callback(host, created)
                       if desktop_callback is not None else None)
    status, body = signed_get(browser, credential_id, secret,
                              PREFIX + "/health?expectedActorUserId=wrong-actor")
    need(status == 409 and body == {"code": "machine-actor-changed"},
         "api-credential-wrong-actor-not-refused")
    check(True, "api-credential-exact-actor-required")

    # Signed credential requests must never acquire browser authority, mutate, or alias routes.
    status, body = signed_get(browser, credential_id, secret, PREFIX + "/jobs/fixture/cancel")
    finite_refusal(status, body, "api-credential-alias-refusal")
    need(status == 404, "api-credential-alias-must-not-resolve")
    status, body = signed_get(browser, credential_id, secret, PREFIX + "/providers")
    finite_refusal(status, body, "api-credential-provider-alias-refusal")
    need(status == 404, "api-credential-provider-alias-must-not-resolve")
    check(True, "api-credential-read-route-map-only")
    before_machine_leases = host.rows('SELECT * FROM machine_playback_leases ORDER BY id')
    for path in (PREFIX + '/playback-leases',
                 PREFIX + '/playback-leases/fixture?expectedActorUserId=' + created['actorUserId'] + '&ownerId=fixture'):
        status, body = signed_get(browser, credential_id, secret, path)
        need(status == 404 and body == {'code': 'machine-route-not-found'},
             'api-credential-playback-read-scope-expanded')
    need(host.rows('SELECT * FROM machine_playback_leases ORDER BY id') == before_machine_leases,
         'api-credential-playback-refusal-mutated-leases')
    check(True, 'api-credential-machine-playback-reads-refused')

    actor = created["actorUserId"]
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            changed = db.execute("UPDATE users SET auth_version=auth_version+1 WHERE id=?", (actor,)).rowcount
    need(changed == 1, "owned-auth-version-negative-setup-failed")
    status, body = signed_get(browser, credential_id, secret, reads["health"])
    need(status == 403 and body == {"code": "api-credential-actor-revoked"},
         "api-credential-auth-version-not-enforced")
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            restored = db.execute("UPDATE users SET auth_version=? WHERE id=?", (
                created["actorAuthVersion"], actor)).rowcount
    need(restored == 1, "owned-auth-version-restore-failed")
    check(True, "api-credential-auth-version-bound")
    _, peer = browser.json("POST", "/api/v1/api-credentials", {"name": "isolated peer"})
    peer_secret = bytes.fromhex(peer["token"].split(".")[1])
    for _ in range(140):
        status, _ = signed_get(browser, credential_id, secret, reads["health"], allow_unsigned=True)
    need(status == 401, "api-credential-active-budget-unbounded")
    need(signed_get(browser, peer["id"], peer_secret, reads["health"])[0] == 200,
         "api-credential-peer-replay-starved")
    legacy_key = support.unprotect(host.state / "local-mcp/credential.dpapi")
    legacy_path = "/api/local-mcp/v1/status"
    proof = support.request_proof(legacy_key, "GET", legacy_path)
    legacy = support.Client(host.origin).rawsend("GET", legacy_path, proof=proof)
    support.verify_response(legacy, legacy_key, proof)
    need(legacy[0] == 200, "api-credential-legacy-replay-starved")
    check(True, "api-credential-active-replay-isolated")

    status, body = browser.json("POST", "/api/v1/api-credentials/" + credential_id + "/revoke", {})
    need(status == 204 and body == {}, "api-credential-revoke-failed")
    status, body = browser.json("POST", "/api/v1/api-credentials/" + credential_id + "/revoke", {})
    need(status == 204 and body == {}, "api-credential-revoke-not-idempotent")
    status, body = signed_get(browser, credential_id, secret, reads["health"])
    need(status == 403 and body == {"code": "api-credential-revoked"},
         "api-credential-durable-revoke-not-enforced")
    # A revoked signer must not consume the shared replay budget.
    for _ in range(2050):
        status, body = signed_get(browser, credential_id, secret, reads["health"])
        need(status == 403 and body == {"code": "api-credential-revoked"},
             "api-credential-revoked-replay-budget-polluted")
    need(signed_get(browser, peer["id"], peer_secret, reads["health"])[0] == 200,
         "api-credential-revoked-flood-peer-starved")
    proof = support.request_proof(legacy_key, "GET", legacy_path)
    legacy = support.Client(host.origin).rawsend("GET", legacy_path, proof=proof)
    support.verify_response(legacy, legacy_key, proof)
    need(legacy[0] == 200, "api-credential-revoked-flood-legacy-starved")
    check(True, "api-credential-revoked-replay-isolated")
    restart(host)
    status, body = signed_get(browser, credential_id, secret, reads["health"])
    need(status == 403 and body == {"code": "api-credential-revoked"},
         "api-credential-revoke-not-durable-after-restart")
    check(True, "api-credential-revoke-durable")
    if desktop_revoked is not None:
        desktop_revoked()
    secret = b""


def main() -> int:
    result: dict[str, object] = {"passed": False, "checks": CHECKS,
                                 "count": 0, "cleanupVerified": False}
    root = host = None
    try:
        need(os.name == "nt", "windows-real-dpapi-required")
        need(len(sys.argv) == 2, "candidate-argument-required")
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), "candidate-not-private-scratch")
        for path in (core.DOT, artifact / "Dvr.Host.dll",
                     artifact / "Dvr.Host.runtimeconfig.json", artifact / "wwwroot/index.html"):
            need(path.is_file(), "required-artifact-or-tool-missing")
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix="api-credential-http-", dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root))
        host = core.Host(artifact, root, env)
        exercise(host)
        result["passed"] = True
    except Exception as error:
        label = str(error)
        result["failure"] = label if isinstance(error, AssertionError) and re.fullmatch(
            r"[a-z0-9-]{1,120}", label) else "api-credential-http-acceptance-failed"
    finally:
        try:
            if host is not None:
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, "owned-host-stop-unverified")
                for log in host.logs:
                    log.close()
            if root is not None:
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            result["cleanupVerified"] = root is None or not root.exists()
        except Exception:
            result.update(passed=False, cleanupFailure="owned-fixture-cleanup-failed")
        result["count"] = len(CHECKS)
    print(json.dumps(result, allow_nan=False, separators=(",", ":")))
    return 0 if result["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
