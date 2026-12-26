"""Exercise the authenticated Plex handoff with disposable host state and an intercepted Plex Web navigation."""
import importlib.util
import os
from pathlib import Path
import secrets
import sqlite3
import sys
import tempfile
import time
from contextlib import closing
from playwright.sync_api import sync_playwright, expect

spec = importlib.util.spec_from_file_location("core_flow", Path(__file__).with_name("core-flow-live.py"))
core = importlib.util.module_from_spec(spec)
spec.loader.exec_module(core)
base = "https://app.plex.tv/desktop/#!/live-tv"
machine = "a19f" * 10
provider = "tv.plex.providers.epg.xmltv:23"


def check(package, root, mode, browser):
    env = core.child_env()
    if mode != "disabled":
        env["Dvr__PlexTunerPort"] = str(core.port())
    if mode != "generic":
        env.update(Dvr__PlexMachineIdentifier=machine,
                   Dvr__PlexGuideProviderIdentifier=provider if mode != "malformed" else provider + "/../../elsewhere")
    else:
        env["Dvr__PlexShowLiveGuideLink"] = "true"
    host = core.Host(package, root, env)
    endpoint = "/recordings/current/plex-live"
    expected = base + "/" + machine + "/tv.plex.providers.epg.xmltv%3A23" if mode == "targeted" else base
    try:
        host.start()
        host.token = host.request("GET", "/csrf")["csrfToken"]
        account = {"username": "fixture", "password": secrets.token_urlsafe(32)}
        host.request("POST", "/setup", {**account, "bootstrapCapability": (host.state / "setup-capability.txt").read_text().strip()})
        host.request("POST", "/session", account)
        now = int(time.time() * 1000)
        with closing(sqlite3.connect(host.db)) as db:
            def write(sql, args=()):
                with db:
                    db.execute(sql, args)

            for rid in ("current", "other"):
                write("INSERT INTO recordings(id,job_id,title,status,started_ms,has_media) VALUES(?,?,?,'growing',?,1)",
                      (rid, rid, rid.title(), now - 10000))
                write("INSERT INTO jobs(id,recording_id,title,channel_id,start_ms,end_ms,state,created_ms) "
                      "VALUES(?,?,?,'one',?,?,'recording',?)", (rid, rid, rid.title(), now - 20000, now + 600000, now))
                write("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length) "
                      "VALUES(?,?,0,0,?,6,?,188)", (rid, rid, rid + ".ts", now))
            write("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms) VALUES('current','current',1,'active',?)", (now,))

            def available(rid):
                return next(r["plex_live_available"] for r in host.request("GET", "/recordings")["items"] if r["id"] == rid)
            assert not available("other") and host.request("GET", "/recordings/other/plex-live")["guideUrl"] is None
            assert host.request("GET", "/recordings/missing/plex-live")["guideUrl"] is None
            if mode == "disabled":
                assert not available("current") and host.request("GET", endpoint)["guideUrl"] is None
                return
            assert available("current") and host.request("GET", endpoint)["guideUrl"] == expected
            if mode != "targeted":
                return

            with browser.new_context(viewport={"width":390,"height":844}) as ctx:
                assert ctx.request.get(host.origin + "/api/v1" + endpoint).status == 401
                csrf = ctx.request.get(host.origin + "/api/v1/csrf").json()["csrfToken"]
                assert ctx.request.post(host.origin + "/api/v1/session", data=account,
                                        headers={"Origin":host.origin,"X-DVR-CSRF":csrf}).ok
                page = ctx.new_page()
                ctx.route("https://app.plex.tv/**", lambda route: route.fulfill(status=200, content_type="text/html",body="<title>Plex</title>"))
                page.goto(host.origin + "/recordings")
                button = page.get_by_role("button", name="Open Plex Live TV")
                expect(button).to_have_count(1)
                expect(button).to_be_visible()
                expect(page.get_by_text("Choose DVR Recording in the Plex guide.")).to_be_visible()
                button.click()
                page.wait_for_url(expected)
                page.goto(host.origin + "/recordings")
                expect(button).to_be_visible()
                write("INSERT INTO recording_content_reviews(recording_id,reason) VALUES('current','wrong-programme')")
                button.click()
                expect(page.get_by_text("This recording is no longer available on Plex Live TV.")).to_be_visible()
                expect(button).to_have_count(0)
                assert page.url == host.origin + "/recordings"
                assert host.request("GET", endpoint)["guideUrl"] is None
                write("UPDATE recording_content_reviews SET reason='known-provider-slate'")
                assert not available("current") and host.request("GET", endpoint)["guideUrl"] is None
                write("UPDATE recording_content_reviews SET reason='reviewed-ok'")
                assert available("current") and host.request("GET", endpoint)["guideUrl"] == expected
                write("UPDATE jobs SET end_ms=? WHERE id='current'", (now - 1,))
                assert host.request("GET", endpoint)["guideUrl"] is None
                write("UPDATE jobs SET start_ms=?,end_ms=? WHERE id='current'", (now + 120000, now + 400000))
                assert not available("current") and host.request("GET", endpoint)["guideUrl"] is None
                write("UPDATE jobs SET start_ms=?,state='complete' WHERE id='current'", (now - 20000,))
                write("UPDATE recordings SET status='complete' WHERE id='current'")
                assert not available("current") and host.request("GET", endpoint)["guideUrl"] is None
    finally:
        core.stop(host.p)
        for log in host.logs:
            log.close()


if __name__ == "__main__":
    core.memory_guard()
    with tempfile.TemporaryDirectory(dir=core.SCRATCH, prefix="dvr-plex-handoff-") as root, sync_playwright() as pw:
        with pw.chromium.launch(executable_path=os.environ.get("PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH")) as browser:
            for mode in ("targeted","disabled","generic","malformed"):
                child = Path(root) / mode
                child.mkdir()
                check(Path(sys.argv[1]).resolve(), child, mode, browser)
                print(f"{mode} handoff passed", flush=True)
