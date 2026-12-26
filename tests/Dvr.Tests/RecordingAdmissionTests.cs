using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dvr.Host;
using Microsoft.Extensions.Configuration;

internal static class RecordingAdmissionTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("channel-actor-revoked-during-source-await", () => ActorChangedDuringSourceAwait(false, true));
        yield return ("channel-actor-deleted-during-source-await", () => ActorChangedDuringSourceAwait(true, true));
        yield return ("channel-update-preserves-immutable-future-intent", ChannelUpdatePreservesFutureIntent);
        yield return ("channel-native-update-fault-unknown-is-read-only", ChannelNativeUpdateFault);
        yield return ("intent-actor-revoked-during-source-await", () => ActorChangedDuringSourceAwait(false));
        yield return ("intent-actor-deleted-during-source-await", () => ActorChangedDuringSourceAwait(true));
        yield return ("intent-accepted-missed-padding-preserves-coverage", () => AcceptedLateStart(9, false));
        yield return ("intent-accepted-late-airing-is-uncertain", () => AcceptedLateStart(11, true));
        yield return ("intent-final-clock-crosses-airing-start", () => Boundary("recording-late-start-ack-required", 10, 11));
        yield return ("intent-final-clock-crosses-airing-end", () => Boundary("recording-airing-ended", 10, 41));
        yield return ("intent-final-clock-crosses-guide-freshness", () => Boundary("guide-stale-or-not-imported", 14400, 10081));
        yield return ("intent-slow-disk-count-does-not-refuse", SlowDiskCount);
        yield return ("source-publication-cannot-materialize-series-with-unapproved-storage", () => WithFixture((store, now) =>
        {
            Seed(store, now, 360, true);
            store.Db.Execute("UPDATE channels SET enabled=1 WHERE id='selected'");
            store.Db.Execute("UPDATE settings SET storage_approved=0 WHERE id=1");
            store.Db.Execute("INSERT INTO series_rules(id,channel_id,title,pre_padding_seconds,post_padding_seconds,created_ms) VALUES('rule','selected','Admission fixture',0,0,?)", now.ToUnixTimeMilliseconds());
            var before = Fingerprint(store);
            // This is the exact helper called inside CatalogImporter publication.
            // A safety refusal may abort publication or leave the rule dormant.
            try { store.Db.Transaction(() => new SchedulingService(store).MaterializeSourceInTransaction("source", now.ToUnixTimeMilliseconds(), default)); }
            catch (ScheduleException) { }
            Require(Fingerprint(store) == before, "Unapproved publication materialized projections, jobs, recordings or episode claims");
        }));
    }

    private static void ActorChangedDuringSourceAwait(bool delete, bool channel = false) => WithFixture((store, initial) =>
    {
        Seed(store, initial, 360, false);
        var actor = StoredActor(store, initial);
        var userId = actor.UserId;
        var storage = new ReadOnlyStorageObservation(store);
        var readiness = new RecordingReadinessService(store, new FindService(store), storage);
        var selection = new RecordingReadinessRequest("airing", "selected", 120, 0, true, true, false);
        var snapshot = store.Db.Transaction(() => readiness.Snapshot(selection, default));
        var observation = storage.Observe(snapshot.Policy, default);
        Require(store.Db.Transaction(() => readiness.AdmissionInTransaction(selection, snapshot, observation,
            initial.ToUnixTimeMilliseconds())).Count == 0, "Actor fixture must initially be admissible");
        var request = new RecordingIntentRequest(Guid.NewGuid().ToString("D"), "airing", "selected",
            snapshot.CatalogueVersion, snapshot.Policy.Version, true, true, false, 120, 0);
        var service = CreateIntent(store, readiness, storage, new SchedulingService(store),
            new ScriptedClock(initial, initial));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        IDisposable? ownedGate = store.LockSourceAsync("source", default).GetAwaiter().GetResult();
        var feedVersion = store.Db.Scalar<long>("SELECT version FROM channels WHERE id='selected'");
        var sourceVersion = store.Db.Scalar<long>("SELECT version FROM sources WHERE id='source'");
        Task? pending = null;
        try
        {
            // Direct invocation reaches the held source gate without Task.Run.
            // ChannelCommands must validate the stored actor after this await.
            pending = channel
                ? new ChannelCommands(store).UpdateAsync(actor, "selected", feedVersion, "source",
                    sourceVersion, true, "set", "Literal guide", cancellation.Token)
                : service.CommitAsync(actor, request, cancellation.Token);
            Require(!pending.IsCompleted, "Valid actor fixture must actually await the held source gate");
            var changed = delete
                ? store.Db.Execute("DELETE FROM users WHERE id=? COLLATE BINARY AND auth_version=1", userId)
                : store.Db.Execute("UPDATE users SET auth_version=2 WHERE id=? COLLATE BINARY AND auth_version=1", userId);
            Require(changed == 1, "Expected exactly one stored actor mutation");
            Require(Directory.Exists(store.MediaRoot)
                && !Directory.EnumerateFileSystemEntries(store.MediaRoot).Any(), "Seeded media directory must be empty");
            var before = ActorAwaitFingerprint(store);
            ownedGate.Dispose();
            ownedGate = null;
            LibraryCommandRefusal? refusal = null;
            try { pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (LibraryCommandRefusal error) { refusal = error; }
            Require(refusal is not null && refusal.Status == 403 && refusal.Code == "machine-actor-revoked",
                "Awaited command must throw refusal status 403 machine-actor-revoked");
            Require(ActorAwaitFingerprint(store) == before,
                "Revoked actor changed rows, receipts, schema or filesystem after actor mutation");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 0
                && store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings") == 0
                && store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_intents") == 0,
                "Revoked actor created capture records or receipts");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM channels WHERE id='selected' AND enabled=0") == 1
                && store.Db.Scalar<long>("SELECT COUNT(*) FROM programmes WHERE channel_id='selected'") == 0,
                "Revoked actor activated or projected the selected feed");
            Require(Directory.Exists(store.MediaRoot)
                && !Directory.EnumerateFileSystemEntries(store.MediaRoot).Any(), "Revoked actor changed empty media directory");
        }
        finally
        {
            // Always release only our lease and drain the original invocation
            // before WithFixture disposes the native store and removes its root.
            ownedGate?.Dispose();
            if (pending is not null)
            {
                cancellation.Cancel();
                try { pending.GetAwaiter().GetResult(); }
                catch (Exception) { /* The assertions above own outcome validation. */ }
            }
        }
    });

    private static MachineControlActor StoredActor(DvrStore store, DateTimeOffset initial)
    {
        var userId = Guid.NewGuid().ToString("D");
        // Password authentication is unused here; the native schema requires a
        // non-null password_hash, so this fixture supplies a synthetic value.
        store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES(?,?,?,1,?)",
            userId, "admission-" + userId, "unused-unit-fixture-password", initial.ToUnixTimeMilliseconds());
        var actor = new MachineControlActor(userId, 1);
        actor.RequireCurrent(store);
        return actor;
    }

    private static void ChannelUpdatePreservesFutureIntent() => WithFixture((store, initial) =>
    {
        Seed(store, initial, 360, false);
        var actor = StoredActor(store, initial);
        var storage = new ReadOnlyStorageObservation(store);
        var readiness = new RecordingReadinessService(store, new FindService(store), storage);
        var selection = new RecordingReadinessRequest("airing", "selected", 120, 0, true, true, true);
        var snapshot = store.Db.Transaction(() => readiness.Snapshot(selection, default));
        var observation = storage.Observe(snapshot.Policy, default);
        Require(store.Db.Transaction(() => readiness.AdmissionInTransaction(selection, snapshot, observation,
            initial.ToUnixTimeMilliseconds())).Count == 0, "Future intent must initially be admissible");
        var request = new RecordingIntentRequest(Guid.NewGuid().ToString("D"), "airing", "selected",
            snapshot.CatalogueVersion, snapshot.Policy.Version, true, true, true, 120, 0);
        var service = CreateIntent(store, readiness, storage, new SchedulingService(store),
            new ScriptedClock(initial, initial));
        RunDrained(ct => service.CommitAsync(actor, request, ct), reply =>
        {
            Require(reply.Status == 201, "Real future intent producer must return 201");
            using var payload = JsonDocument.Parse(reply.Payload);
            var jobId = payload.RootElement.GetProperty("jobId").GetString();
            var recordingId = payload.RootElement.GetProperty("recordingId").GetString();
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE id=? AND recording_id=? AND state='scheduled' AND start_ms=?",
                jobId, recordingId, initial.AddHours(6).AddSeconds(-120).ToUnixTimeMilliseconds()) == 1,
                "Producer must create the actual future scheduled job");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings WHERE id=? AND job_id=? AND status='growing' AND capture_phase='scheduled' AND has_media=0",
                recordingId, jobId) == 1, "Producer must create the native growing recording with scheduled capture phase");
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_intents WHERE user_id=? AND client_key=? AND body_digest=? AND saved_status=201 AND saved_payload=? AND state='committed'",
                actor.UserId, request.ClientIntentKey, digest, reply.Payload) == 1,
                "Receipt must retain the caller key, original body digest and exact saved payload");
        });
        Require(!Directory.EnumerateFileSystemEntries(store.MediaRoot).Any(), "Future booking must have no media");
        var feedVersion = store.Db.Scalar<long>("SELECT version FROM channels WHERE id='selected'");
        var sourceVersion = store.Db.Scalar<long>("SELECT version FROM sources WHERE id='source'");
        var before = ActorAwaitFingerprint(store, true);
        RunDrained(ct => new ChannelCommands(store).UpdateAsync(actor, "selected", feedVersion, "source",
            sourceVersion, false, "set", "Guidé admin", ct), reply =>
        {
            Require(reply.Receipt == new ChannelReceipt("selected", feedVersion + 1, "source", sourceVersion,
                false, "Guidé admin", "manual"), "Explicit channel update returned an unexpected receipt");
        });
        Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM channels WHERE id='selected' AND enabled=0 AND guide_key=? AND guide_override_state='manual' AND version=?",
            "Guidé admin", feedVersion + 1) == 1, "Only the explicit channel fields must change");
        Require(ActorAwaitFingerprint(store, true) == before,
            "Channel update changed immutable booking, receipt, provider, secret, schema or filesystem values");
        // This proves publication immutability, not future capture after explicit disable.
    });

    private static void ChannelNativeUpdateFault() => WithFixture((store, initial) =>
    {
        Seed(store, initial, 360, false);
        var actor = StoredActor(store, initial);
        var feedVersion = store.Db.Scalar<long>("SELECT version FROM channels WHERE id='selected'");
        var sourceVersion = store.Db.Scalar<long>("SELECT version FROM sources WHERE id='source'");
        store.Db.Execute("CREATE TRIGGER admission_owned_channel_fault BEFORE UPDATE ON channels WHEN OLD.id='selected' BEGIN SELECT RAISE(ABORT,'owned-channel-fault'); END");
        try
        {
            var before = ActorAwaitFingerprint(store);
            var unknown = false;
            try
            {
                RunDrained(ct => new ChannelCommands(store).UpdateAsync(actor, "selected", feedVersion,
                    "source", sourceVersion, true, "set", "Literal guide", ct), _ => { });
            }
            catch (LibraryCommandOutcomeUnknown) { unknown = true; }
            Require(unknown, "Native UPDATE fault must produce LibraryCommandOutcomeUnknown");
            Require(ActorAwaitFingerprint(store) == before,
                "Native UPDATE fault changed logical rows, installed schema or filesystem");
        }
        finally { store.Db.Execute("DROP TRIGGER admission_owned_channel_fault"); }
        // UPDATE abort only: no HTTP assertion or simulated COMMIT acknowledgement loss.
    });

    private static void RunDrained<T>(Func<CancellationToken, Task<T>> invoke, Action<T> verify)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<T>? pending = null;
        try
        {
            pending = invoke(cancellation.Token);
            verify(pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        }
        finally
        {
            cancellation.Cancel();
            if (pending is not null)
            {
                try { pending.GetAwaiter().GetResult(); }
                catch (Exception) { /* Outcome validation belongs to the caller. */ }
            }
        }
    }

    private static string ActorAwaitFingerprint(DvrStore store, bool ignoreSelectedChannelEdit = false)
    {
        string Rows(string table) => JsonSerializer.Serialize(store.Db.Query("SELECT * FROM \""
            + table.Replace("\"", "\"\"") + "\"")
            .Select(row => JsonSerializer.Serialize(row.OrderBy(p => p.Key, StringComparer.Ordinal)))
            .OrderBy(row => row, StringComparer.Ordinal).ToArray());
        var schema = store.Db.Query("SELECT type,name,tbl_name,sql FROM sqlite_master ORDER BY type,name")
            .Select(row => JsonSerializer.Serialize(row.OrderBy(p => p.Key, StringComparer.Ordinal))).ToArray();
        var roots = new[] { store.StateRoot, store.MediaRoot };
        var entries = roots.SelectMany((root, index) => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path =>
            {
                var relative = Path.GetRelativePath(root, path);
                if (Directory.Exists(path)) return index + ":directory:" + relative;
                // Preserve presence without opening the intentionally exclusive live Host lock.
                if (index == 0 && relative == ".host.lock") return index + ":host-lifetime-lock:" + relative;
                // SQLite page/WAL bytes legitimately change for the actor update;
                // compare logical rows/schema and retain physical file inventory.
                var sqlite = index == 0 && (relative == "dvr.sqlite3"
                    || relative == "dvr.sqlite3-wal" || relative == "dvr.sqlite3-shm");
                return index + ":file:" + relative + ":" + (sqlite ? "sqlite-logical-snapshot"
                    : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            })).OrderBy(entry => entry, StringComparer.Ordinal).ToArray();
        return JsonSerializer.Serialize(new
        {
            business = Fingerprint(store, ignoreSelectedChannelEdit), schema,
            receipts = Rows("recording_intents"), sessions = Rows("sessions"), entries
        });
    }

    private static void Boundary(string code, int startMinutes, int finalMinutes) => WithFixture((store, initial) =>
    {
        Seed(store, initial, startMinutes, false);
        var find = new FindService(store);
        var storage = new ReadOnlyStorageObservation(store);
        var readiness = new RecordingReadinessService(store, find, storage);
        var scheduler = new SchedulingService(store);
        var selection = new RecordingReadinessRequest("airing", "selected", 120, 0, true, true, false);
        var snapshot = store.Db.Transaction(() => readiness.Snapshot(selection, default));
        var observation = storage.Observe(snapshot.Policy, default);
        var blockers = store.Db.Transaction(() => readiness.AdmissionInTransaction(selection, snapshot, observation, initial.ToUnixTimeMilliseconds()));
        Require(blockers.Count == 0, "Fixture must initially be otherwise admissible");
        Require(snapshot.Selection.StartMs > initial.AddMinutes(5).ToUnixTimeMilliseconds(), "Fixture must be safely future under actual UTC");
        var request = new RecordingIntentRequest(Guid.NewGuid().ToString("D"), "airing", "selected", snapshot.CatalogueVersion,
            snapshot.Policy.Version, true, true, false, 120, 0);
        var clock = new ScriptedClock(initial, initial.AddMinutes(finalMinutes));
        var service = CreateIntent(store, readiness, storage, scheduler, clock);
        var before = Fingerprint(store);
        var reply = service.CommitAsync("fixture-user", request, default).GetAwaiter().GetResult();
        using var payload = JsonDocument.Parse(reply.Payload);
        Require(reply.Status == 409 && payload.RootElement.TryGetProperty("code", out var actual) && actual.GetString() == code,
            "Expected final-time " + code + "; got HTTP " + reply.Status);
        Require(Fingerprint(store) == before, "Time refusal changed business rows or schema");
        Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM channels WHERE id='selected' AND enabled=0") == 1, "Time refusal activated selected feed");
        Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 0 && store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings") == 0, "Time refusal created capture records");
    });

    private static void AcceptedLateStart(int finalMinutes, bool coverageUncertain) => WithFixture((store, initial) =>
    {
        Seed(store, initial, 10, false);
        var storage = new ReadOnlyStorageObservation(store);
        var readiness = new RecordingReadinessService(store, new FindService(store), storage);
        var selection = new RecordingReadinessRequest("airing", "selected", 120, 0, true, true, true);
        var snapshot = store.Db.Transaction(() => readiness.Snapshot(selection, default));
        var request = new RecordingIntentRequest(Guid.NewGuid().ToString("D"), "airing", "selected",
            snapshot.CatalogueVersion, snapshot.Policy.Version, true, true, true, 120, 0);
        var clock = new ScriptedClock(initial, initial.AddMinutes(finalMinutes));
        var service = CreateIntent(store, readiness, storage, new SchedulingService(store), clock);
        var reply = service.CommitAsync("fixture-user", request, default).GetAwaiter().GetResult();
        Require(reply.Status == 201, "Acknowledged late start was refused: " + reply.Status);
        Require(store.Db.Scalar<long>("SELECT coverage_uncertain FROM recordings") == (coverageUncertain ? 1 : 0),
            "Coverage must reflect the airing start rather than the padded window.");
        Require(store.Db.Scalar<string>("SELECT reason FROM jobs") == (coverageUncertain ? "late-start" : null),
            "Job status did not distinguish missed padding from an actual late start.");
    });

    // Seen live: counting the DVR's files took over two seconds on a busy drive, and every booking was refused.
    private static void SlowDiskCount() => WithFixture((store, initial) =>
    {
        Seed(store, initial, 360, false);
        using var ready = new SemaphoreSlim(0);
        long size = 0;
        var counts = 0;
        var storage = new ReadOnlyStorageObservation(store)
        {
            Patience = TimeSpan.FromMilliseconds(100),
            Count = _ => { Interlocked.Increment(ref counts); ready.Wait(TimeSpan.FromSeconds(30)); return Interlocked.Read(ref size); }
        };
        var readiness = new RecordingReadinessService(store, new FindService(store), storage);
        var selection = new RecordingReadinessRequest("airing", "selected", 120, 0, true, true, false);
        var review = readiness.Review(selection, default);
        Require(review.Blockers.Count() == 0, "A slow count refused the check: " + string.Join(",", review.Blockers));
        var snapshot = store.Db.Transaction(() => readiness.Snapshot(selection, default));
        var service = CreateIntent(store, readiness, storage, new SchedulingService(store), new ScriptedClock(initial, initial));
        var reply = service.CommitAsync("fixture-user", new RecordingIntentRequest(Guid.NewGuid().ToString("D"), "airing", "selected",
            snapshot.CatalogueVersion, snapshot.Policy.Version, true, true, false, 120, 0), default).GetAwaiter().GetResult();
        Require(reply.Status == 201, "A slow count refused the booking: " + reply.Payload);
        Require(Volatile.Read(ref counts) == 1, "Every booking started another count of the same drive");

        // What is known without counting still refuses.
        Require(storage.Observe(snapshot.Policy with { ReserveBytes = long.MaxValue - 1, QuotaBytes = long.MaxValue }, default).Blocker
            == "free-space-reserve-reached", "A drive that is really full was accepted");
        Require(storage.Observe(snapshot.Policy with { RootFileId = "another" }, default).Blocker
            == "storage-root-identity-changed", "Another folder was accepted");

        // The count finishes by itself, and the next booking goes by it while a new one runs.
        Interlocked.Exchange(ref size, 1048576);
        ready.Release();
        string? blocker = null;
        for (var i = 0; i < 100 && (blocker = storage.Observe(snapshot.Policy, default).Blocker) is null; i++) Thread.Sleep(20);
        Require(blocker == "dvr-quota-exceeded", "The finished count was not used: " + blocker);
        Interlocked.Exchange(ref size, 0);
        ready.Release(1000);
        for (var i = 0; i < 100 && (blocker = storage.Observe(snapshot.Policy, default).Blocker) is not null; i++) Thread.Sleep(20);
        Require(blocker is null, "Space that was freed still refused: " + blocker);
    });

    private static RecordingIntentService CreateIntent(DvrStore store, RecordingReadinessService readiness,
        ReadOnlyStorageObservation storage, SchedulingService scheduler, TimeProvider clock)
    {
        var services = new object[] { store, readiness, storage, scheduler };
        // Old source still compiles and runs: absence of the optional clock seam
        // reaches an accepted-instead-of-refused assertion, not a compiler error.
        var constructors = typeof(RecordingIntentService).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var constructor = constructors.OrderByDescending(c => c.GetParameters().Any(p => p.ParameterType == typeof(TimeProvider))).First();
        var args = constructor.GetParameters().Select(p => p.ParameterType == typeof(TimeProvider)
            ? (object)clock : services.Single(s => p.ParameterType.IsInstanceOfType(s))).ToArray();
        return (RecordingIntentService)constructor.Invoke(args);
    }

    private sealed class ScriptedClock(DateTimeOffset initial, DateTimeOffset final) : TimeProvider
    {
        private int calls;
        public override DateTimeOffset GetUtcNow() => Interlocked.Increment(ref calls) == 1 ? initial : final;
    }

    private static void Seed(DvrStore store, DateTimeOffset now, int startMinutes, bool verified)
    {
        store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('source','Admission fixture',1)");
        var items = CatalogImporter.ParseM3u("#EXTM3U\n#EXTINF:-1 tvg-id=\"guide\",Anchor\nhttps://synthetic.invalid/anchor.ts\n#EXTINF:-1 tvg-id=\"guide\",Selected\nhttps://synthetic.invalid/selected.ts\n").ToArray();
        var plan = FeedIdentity.Prepare(store, "source", items, default);
        // Pin fixture feed IDs without changing the production identity algorithm.
        plan = new FeedIdentity.Plan(plan.Generation, plan.Feeds.Select((feed, i) => feed with { Id = i == 0 ? "anchor" : "selected" }).ToArray());
        var start = now.AddMinutes(startMinutes);
        var staged = GuideCatalog.Stage(new[] { new CatalogImporter.GuideItem("guide", "Admission fixture", start, start.AddMinutes(30), verified ? "dd_progid:EPFIX.1" : null, "tv") }, default);
        store.Db.Transaction(() =>
        {
            FeedIdentity.Publish(store, "source", plan, default);
            // Admission scenarios deliberately start with a disabled selected feed.
            store.Db.Execute("UPDATE channels SET enabled=0 WHERE id='selected'");
            GuideCatalog.Publish(store.Db, "source", plan, staged, now.ToUnixTimeMilliseconds(), default);
            GuideCollisionGuard.Rebuild(store.Db, "source", plan.Generation, default);
            store.Db.Execute("UPDATE sources SET catalog_generation=?,last_import_ms=? WHERE id='source'", plan.Generation, now.ToUnixTimeMilliseconds());
            // Canonical ID is fixture-owned; the compatibility anchor remains a
            // different feed, making any selected projection leak observable.
            var old = store.Db.Scalar<string>("SELECT id FROM guide_airings")!;
            store.Db.Execute("UPDATE programmes SET airing_id='airing' WHERE airing_id=?", old);
            store.Db.Execute("UPDATE guide_airings SET id='airing' WHERE id=?", old);
            store.Db.Execute("UPDATE source_guides SET anchor_channel_id='anchor'");
            store.Db.Execute("DELETE FROM programmes");
            GuideCatalog.Materialize(store.Db, "anchor", "airing", "anchor");
        });
        Directory.CreateDirectory(store.MediaRoot);
        var identity = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
        store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=1048576,root_volume=?,root_file_id=? WHERE id=1", identity.Volume, identity.FileId);
    }

    private static string Fingerprint(DvrStore store, bool ignoreSelectedChannelEdit = false)
    {
        var tables = store.Db.Query("SELECT name,sql FROM sqlite_master WHERE type='table' AND name NOT IN ('sessions','recording_intents') ORDER BY name");
        var data = tables.Select(table =>
        {
            var name = (string)table["name"]!;
            var rows = store.Db.Query("SELECT * FROM \"" + name.Replace("\"", "\"\"") + "\"")
                .Select(row => JsonSerializer.Serialize(row.Where(p => !(ignoreSelectedChannelEdit
                    && name == "channels" && row["id"] is string id && id == "selected"
                    && p.Key is ("enabled" or "guide_key" or "guide_override_state" or "version")))
                    .OrderBy(p => p.Key, StringComparer.Ordinal)))
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
            return JsonSerializer.Serialize(new { name, ddl = table["sql"], rows });
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", data))));
    }

    private static void WithFixture(Action<DvrStore, DateTimeOffset> test)
    {
        var scratch = TestFolders.Scratch;
        Require(Directory.Exists(scratch), "Explicit scratch directory missing");
        var root = Path.Combine(scratch, "dvr-verify-recording-admission-" + Guid.NewGuid().ToString("N"));
        var names = new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT", "DVR_ALLOW_SYNTHETIC_LOOPBACK", "DVR_TEST_FAKE_SECRET_STORE", "DVR_TEST_SOURCE_SNAPSHOT_BARRIER" };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Dvr:StateRoot"] = Path.Combine(root, "state"), ["Dvr:MediaRoot"] = Path.Combine(root, "media") }).Build();
            using var store = new DvrStore(config);
            var initial = DateTimeOffset.UtcNow;
            test(store, initial);
        }
        finally
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, saved[name]);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }
}
