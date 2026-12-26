using Dvr.Core;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

internal static class Program
{
    private static readonly string[] Keys = ["DVR_STATE_ROOT", "DVR_MEDIA_ROOT", "DVR_TEST_FAKE_SECRET_STORE", "DVR_TEST_SKIP_ACL"];
    private static readonly MachineControlActor Actor = new("Actor.literal", 1);
    private const string Owner = "Owner.literal";

    private static int Main()
    {
        try
        {
            Run(Retention);
            Run(TransactionFaults);
            Console.WriteLine(JsonSerializer.Serialize(new { passed = true, count = 2,
                checks = new[] { "native-retention-playback-guards", "native-transaction-insert-update-faults" }, cleanupVerified = true }));
            return 0;
        }
        catch
        {
            Console.WriteLine(JsonSerializer.Serialize(new { passed = false, code = "playback-coverage-failed" }));
            return 1;
        }
    }

    private static void Check(bool value, string code)
    {
        if (!value) throw new InvalidOperationException(code);
    }

    private static void Run(Action<DvrStore> test)
    {
        var saved = Keys.Select(Environment.GetEnvironmentVariable).ToArray();
        var scratch = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        DvrStore? store = null;
        try
        {
            foreach (var key in Keys) Environment.SetEnvironmentVariable(key, null);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Dvr:StateRoot"] = Path.Combine(scratch, "state"),
                ["Dvr:MediaRoot"] = Path.Combine(scratch, "media")
            }).Build();
            store = new DvrStore(config);
            Fixture(store);
            test(store);
        }
        finally
        {
            try { store?.Dispose(); }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                finally
                {
                    for (var i = 0; i < Keys.Length; i++) Environment.SetEnvironmentVariable(Keys[i], saved[i]);
                }
            }
            Check(!Directory.Exists(scratch), "cleanup-directory");
            Check(Keys.Select(Environment.GetEnvironmentVariable).SequenceEqual(saved), "cleanup-environment");
        }
    }

    private static void Fixture(DvrStore store)
    {
        var now = DateTimeOffset.UtcNow;
        store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('Actor.literal','fixture','local-synthetic',1,?)", now.ToUnixTimeMilliseconds());
        store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,keep_flag,has_media) VALUES('r','j','fixture','complete',?,0,0)", now.AddDays(-61).ToUnixTimeMilliseconds());
    }

    private static void Retention(DvrStore store)
    {
        Directory.CreateDirectory(Path.Combine(store.MediaRoot, "Other"));
        var path = Path.Combine(store.MediaRoot, "Other", "owned.ts");
        File.WriteAllText(path, "sentinel");
        var (rootVolume, rootFileId) = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
        var (volume, fileId) = OwnedFileDeletion.ReadFile(path);
        store.Db.Execute("UPDATE settings SET retention_enabled=1,root_volume=?,root_file_id=? WHERE id=1", rootVolume, rootFileId);
        store.Db.Execute("UPDATE recordings SET has_media=1,published_path='Other/owned.ts',published_volume=?,published_file_id=? WHERE id='r'", volume, fileId);
        var service = new PlaybackLeaseService(store, 30, 2);
        var lease = service.Create(Actor, "Actor.literal", Owner, "r");
        var retention = new RetentionService(store, NullLogger<RetentionService>.Instance);
        void Retained()
        {
            retention.Sweep(DateTimeOffset.UtcNow);
            Check(File.Exists(path) && File.ReadAllText(path) == "sentinel", "retention-sentinel");
            Check(store.Db.Scalar<string>("SELECT deletion_state FROM recordings WHERE id='r'") == "none", "retention-state");
            Check(store.Db.Scalar<long>("SELECT version FROM recordings WHERE id='r'") == 1, "retention-version");
        }
        Retained();
        store.Db.Execute("UPDATE users SET auth_version=2 WHERE id='Actor.literal'");
        Retained();
        try { service.Renew(Actor, "Actor.literal", Owner, lease.Id); throw new InvalidOperationException("renew-accepted"); }
        catch (LibraryCommandRefusal ex)
        {
            Check(ex.Status == 403 && ex.Code == "machine-actor-revoked", "renew-refusal");
        }
        store.Db.Execute("UPDATE users SET auth_version=1 WHERE id='Actor.literal'");
        Check(service.Release(Actor, "Actor.literal", Owner, lease.Id).State == "released", "machine-release");
        // Synthetic browser lease fixture only; this does not exercise HTTP authentication.
        store.Db.Execute("INSERT INTO playback_leases(id,recording_id,session_id,expires_ms) VALUES('p','r','synthetic-session',?)", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds());
        Retained();
        store.Db.Execute("UPDATE playback_leases SET ended_ms=? WHERE id='p'", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        retention.Sweep(DateTimeOffset.UtcNow);
        Check(!File.Exists(path), "retention-delete");
        Check(store.Db.Scalar<string>("SELECT deletion_state FROM recordings WHERE id='r'") == "deleted", "retention-deleted-state");
    }

    private static void Unknown(Action action)
    {
        try { action(); }
        catch (LibraryCommandOutcomeUnknown) { return; }
        throw new InvalidOperationException("transaction-outcome");
    }

    private static void TransactionFaults(DvrStore store)
    {
        var service = new PlaybackLeaseService(store, 30, 2);
        store.Db.Execute("CREATE TRIGGER owned_insert BEFORE INSERT ON machine_playback_leases BEGIN SELECT RAISE(ABORT,'owned'); END;");
        Unknown(() => service.Create(Actor, "Actor.literal", Owner, "r"));
        Check(store.Db.Scalar<long>("SELECT COUNT(*) FROM machine_playback_leases") == 0, "insert-rollback");
        store.Db.Execute("DROP TRIGGER owned_insert");
        var lease = service.Create(Actor, "Actor.literal", Owner, "r");
        store.Db.Execute("CREATE TRIGGER owned_update BEFORE UPDATE ON machine_playback_leases BEGIN SELECT RAISE(ABORT,'owned'); END;");
        Unknown(() => service.Release(Actor, "Actor.literal", Owner, lease.Id));
        Check(store.Db.Query("SELECT ended_ms FROM machine_playback_leases WHERE id=?", lease.Id).Single()["ended_ms"] is null, "update-rollback");
        Check(PlaybackLeaseService.MachineCount(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) == 1, "update-active-count");
        Check(service.Read(Actor, "Actor.literal", Owner, lease.Id).State == "active", "update-owner-read");
        store.Db.Execute("DROP TRIGGER owned_update");
        Check(service.Release(Actor, "Actor.literal", Owner, lease.Id).State == "released", "release-retry");
        Check(PlaybackLeaseService.MachineCount(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) == 0, "release-count");
    }
}
