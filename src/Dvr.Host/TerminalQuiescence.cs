using Microsoft.Extensions.Hosting;

namespace Dvr.Host;

// Internal lifecycle for a bounded, populated but inactive host.
// This does not establish external ownership authority or authorize live
// recording stops, stopping an OS service, or an HTTP/SDK capability.
internal sealed class TerminalQuiescence(
    DvrStore store, ProcessSupervisor supervisor, IHostApplicationLifetime lifetime)
{
    private readonly object serviceGate = new();
    private bool beginning;
    private bool startupComplete;
    private Binding? binding;

    private sealed record Binding(string Actor, long Version, string Owner, Guid Id);

    // Unit seam; production calls this only after RecorderService reconciliation.
    internal void MarkStartupComplete()
    {
        lock (serviceGate) startupComplete = true;
    }

    internal async Task<ActivityHold> BeginAsync(string actor, long version, string owner,
        int drainTimeoutMs, int holdMs, CancellationToken ct)
    {
        ValidateIdentity(actor, version, owner);
        Task<ActivityHold> pending;
        lock (serviceGate)
        {
            ct.ThrowIfCancellationRequested();
            if (beginning) throw Refusal();
            ValidateActor(actor, version);
            beginning = true;
            try
            {
                // Begin the existing gate while serialized, but never hold
                // serviceGate across its asynchronous drain.
                pending = store.Activity.BeginAsync(drainTimeoutMs, holdMs, ct);
            }
            catch
            {
                beginning = false;
                throw;
            }
        }

        ActivityHold? hold = null;
        try
        {
            hold = await pending.ConfigureAwait(false);
            lock (serviceGate)
            {
                ct.ThrowIfCancellationRequested();
                if (!store.Activity.IsHeldBy(hold.Id)) throw Refusal();
                // A released or superseded begin cannot bind a replacement.
                binding = new(actor, version, owner, hold.Id);
                return hold;
            }
        }
        catch
        {
            if (hold is not null)
            {
                lock (serviceGate) store.Activity.Release(hold.Id);
            }
            throw;
        }
        finally
        {
            lock (serviceGate) beginning = false;
        }
    }

    internal void Consume(string actor, long version, string owner, Guid id,
        CancellationToken ct)
    {
        ValidateIdentity(actor, version, owner);
        lock (serviceGate)
        {
            ct.ThrowIfCancellationRequested();
            if (beginning || !startupComplete || id == Guid.Empty
                || binding != new Binding(actor, version, owner, id)) throw Refusal();

            // Lock order: service -> activity -> DB -> native Job observation.
            // No supervisor path acquires the service/activity/DB locks.
            store.Activity.ConsumeHeld(id, () =>
            {
                store.Db.Transaction(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    RequireActor(actor, version);
                    RequireInactive(ct);
                    ct.ThrowIfCancellationRequested();
                });
            }, lifetime);
        }
    }

    private void ValidateActor(string actor, long version)
    {
        store.Db.Transaction(() => RequireActor(actor, version));
    }

    private void RequireActor(string actor, long version)
    {
        if (store.Db.Scalar<long>(
            "SELECT COUNT(*) FROM users WHERE id COLLATE BINARY=? AND auth_version=?", actor, version) != 1)
            throw Refusal();
    }

    private void RequireInactive(CancellationToken ct)
    {
        // Recheck under the existing activity hold and DB transaction. Preserve
        // metadata without performing reconciliation or changing producer truth.
        // Admit only published media and known, sealed retained history with
        // reciprocal terminal ownership and explicitly released ingest proof.
        // Series ownership and unpublished segment-only fallback remain unsupported.
        if (store.Db.Scalar<long>("""
            SELECT
                (SELECT COUNT(*) FROM series_rules) +
                (SELECT COUNT(*) FROM series_episode_claims) +
                (SELECT COUNT(*) FROM automatic_guide_refresh_run
                 WHERE (source_id IS NULL AND source_version IS NULL
                    AND actor_user_id IS NULL AND actor_auth_version IS NULL
                    AND started_ms IS NULL
                    AND last_code COLLATE BINARY='automatic-refresh-not-due') IS NOT 1) +
                (SELECT COUNT(*) FROM automatic_guide_refresh_status a
                 WHERE (a.quarantined=0
                    AND a.last_code COLLATE BINARY='automatic-refresh-not-due'
                    AND EXISTS (SELECT 1 FROM sources s
                                WHERE s.id COLLATE BINARY=a.source_id COLLATE BINARY)) IS NOT 1) +
                (SELECT COUNT(*) FROM channels c
                 WHERE NOT EXISTS (SELECT 1 FROM sources s
                                   WHERE s.id COLLATE BINARY=c.source_id COLLATE BINARY)) +
                (SELECT COUNT(*) FROM programmes p
                 WHERE NOT EXISTS (SELECT 1 FROM channels c
                                   WHERE c.id COLLATE BINARY=p.channel_id COLLATE BINARY))
            """) != 0) throw Refusal();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Positive allowlist: SQL NULLs, unknown literals and broken reciprocal
        // links cannot silently disappear from a rejection predicate.
        // SchedulingService creates growing/scheduled metadata before capture.
        // Finish retains capture_phase, including finalizing on terminal rows.
        // Complete/partial with no media are temporarily accepted as metadata
        // fixtures only; this is not full validation of producer/media truth.
        if (store.Db.Scalar<long>("""
            SELECT COUNT(*) FROM jobs j
            WHERE NOT EXISTS (
                SELECT 1 FROM recordings r
                WHERE r.id COLLATE BINARY=j.recording_id COLLATE BINARY
                  AND r.job_id COLLATE BINARY=j.id COLLATE BINARY
                  AND EXISTS (SELECT 1 FROM channels c
                              WHERE c.id COLLATE BINARY=j.channel_id COLLATE BINARY)
                  AND (j.programme_id IS NULL OR EXISTS (
                      SELECT 1 FROM programmes p
                      WHERE p.id COLLATE BINARY=j.programme_id COLLATE BINARY
                        AND p.channel_id COLLATE BINARY=j.channel_id COLLATE BINARY))
                  AND typeof(j.start_ms)='integer' AND typeof(j.end_ms)='integer'
                  AND j.end_ms>j.start_ms
                  AND r.deletion_state COLLATE BINARY='none'
                  AND ((r.has_media=0 AND r.published_path IS NULL
                        AND r.published_volume IS NULL AND r.published_file_id IS NULL)
                       OR (r.has_media=1
                           AND j.state COLLATE BINARY IN ('complete','partial')
                           AND r.status COLLATE BINARY=j.state COLLATE BINARY
                           AND typeof(r.published_path)='text' AND length(r.published_path)>0
                           AND typeof(r.published_volume)='text' AND length(r.published_volume)>0
                           AND typeof(r.published_file_id)='text' AND length(r.published_file_id)>0))
                  AND r.capture_phase COLLATE BINARY IN ('scheduled','finalizing','cancelled')
                  AND (
                      (j.state COLLATE BINARY='scheduled'
                       AND j.start_ms>?
                       AND r.status COLLATE BINARY IN ('scheduled','growing')
                       AND r.capture_phase COLLATE BINARY='scheduled'
                       AND r.started_ms IS NULL AND r.finished_ms IS NULL
                       AND r.has_media=0
                       AND NOT EXISTS (SELECT 1 FROM finalization_outputs f
                                       WHERE f.recording_id COLLATE BINARY=r.id COLLATE BINARY)
                       AND NOT EXISTS (SELECT 1 FROM ingest_leases l
                                       WHERE l.job_id COLLATE BINARY=j.id COLLATE BINARY))
                      OR
                      (j.state COLLATE BINARY IN ('complete','partial','failed','cancelled','missed')
                       AND j.end_ms<=?
                       AND typeof(r.finished_ms)='integer' AND r.finished_ms<=?
                       AND (r.started_ms IS NULL OR
                            (typeof(r.started_ms)='integer' AND r.started_ms<=r.finished_ms))
                       AND ((j.state COLLATE BINARY IN ('complete','partial','failed','cancelled')
                             AND r.status COLLATE BINARY=j.state COLLATE BINARY)
                            OR (j.state COLLATE BINARY='missed' AND r.status COLLATE BINARY='failed')))
                  )
            )
            """, now, now, now) != 0) throw Refusal();

        if (store.Db.Scalar<long>("""
            SELECT COUNT(*) FROM recordings r
            WHERE NOT EXISTS (SELECT 1 FROM jobs j
                              WHERE j.id COLLATE BINARY=r.job_id COLLATE BINARY
                                AND j.recording_id COLLATE BINARY=r.id COLLATE BINARY)
            """) != 0) throw Refusal();

        // ReleaseLease records local closure before release. Worker state must
        // independently affirm closure: retained child identity is not zero
        // proof. Exited workers may retain identity under the producer rules;
        // the actual native Job must still be observed empty below.
        if (store.Db.Scalar<long>("""
            SELECT COUNT(*) FROM ingest_leases l
            WHERE (l.state COLLATE BINARY='released'
                AND typeof(l.fence)='integer' AND l.fence>0
                AND typeof(l.worker_generation)='integer' AND l.worker_generation>0
                AND l.worker_phase COLLATE BINARY IN ('capture','remux','probe','finalizing')
                AND ((l.worker_state COLLATE BINARY='none'
                      AND l.child_pid IS NULL AND l.child_started_ms IS NULL AND l.child_path IS NULL)
                     OR (l.worker_state COLLATE BINARY='exited'
                         AND ((l.child_pid IS NULL AND l.child_started_ms IS NULL AND l.child_path IS NULL)
                              OR (typeof(l.child_pid)='integer' AND l.child_pid>0 AND l.child_pid<=2147483647
                                  AND typeof(l.child_started_ms)='integer'
                                  AND l.acquired_ms<=l.child_started_ms
                                  AND l.child_started_ms<=l.local_closed_ms
                                  AND typeof(l.child_path)='text' AND length(l.child_path)>0))))
                AND typeof(l.acquired_ms)='integer'
                AND typeof(l.local_closed_ms)='integer'
                AND typeof(l.released_ms)='integer'
                AND l.acquired_ms<=l.local_closed_ms
                AND l.local_closed_ms<=l.released_ms AND l.released_ms<=?
                AND EXISTS (SELECT 1 FROM jobs j
                            WHERE j.id COLLATE BINARY=l.job_id COLLATE BINARY
                              AND j.state COLLATE BINARY IN ('complete','partial','failed','cancelled','missed')
                              AND j.end_ms<=?)) IS NOT 1
            """, now, now) != 0) throw Refusal();

        if (store.Db.Scalar<long>("""
            SELECT
                (SELECT COUNT(*) FROM playback_leases l
                 WHERE (typeof(l.ended_ms)='integer' AND l.ended_ms<=?
                    AND typeof(l.expires_ms)='integer'
                    AND EXISTS (SELECT 1 FROM recordings r
                                WHERE r.id COLLATE BINARY=l.recording_id COLLATE BINARY
                                  AND r.status COLLATE BINARY IN ('complete','partial','failed','cancelled'))) IS NOT 1)
                +
                (SELECT COUNT(*) FROM machine_playback_leases l
                 WHERE (typeof(l.ended_ms)='integer' AND l.ended_ms<=?
                    AND typeof(l.expires_ms)='integer'
                    AND typeof(l.actor_auth_version)='integer' AND l.actor_auth_version>0
                    AND EXISTS (SELECT 1 FROM users u
                                WHERE u.id COLLATE BINARY=l.actor_user_id COLLATE BINARY
                                  AND u.auth_version=l.actor_auth_version)
                    AND EXISTS (SELECT 1 FROM recordings r
                                WHERE r.id COLLATE BINARY=l.recording_id COLLATE BINARY
                                  AND r.status COLLATE BINARY IN ('complete','partial','failed','cancelled'))) IS NOT 1)
                +
                (SELECT COUNT(*) FROM finalization_outputs f
                 WHERE NOT EXISTS (
                    SELECT 1 FROM recordings r
                    WHERE r.id COLLATE BINARY=f.recording_id COLLATE BINARY
                      AND r.has_media=1 AND r.status COLLATE BINARY IN ('complete','partial')
                      AND f.state COLLATE BINARY='published'
                      AND f.final_relative_path COLLATE BINARY=r.published_path COLLATE BINARY
                      AND f.file_volume COLLATE BINARY=r.published_volume COLLATE BINARY
                      AND f.file_id COLLATE BINARY=r.published_file_id COLLATE BINARY
                      AND typeof(f.byte_length)='integer' AND f.byte_length>0))
            """, now, now) != 0) throw Refusal();

        foreach (var row in store.Db.Query("SELECT session_id FROM playback_leases"))
        {
            ct.ThrowIfCancellationRequested();
            if (!Literal(row["session_id"] as string)) throw Refusal();
        }
        foreach (var row in store.Db.Query("SELECT owner_id,actor_user_id FROM machine_playback_leases"))
        {
            ct.ThrowIfCancellationRequested();
            if (!Literal(row["owner_id"] as string) || !Literal(row["actor_user_id"] as string)) throw Refusal();
        }
        foreach (var row in store.Db.Query("SELECT child_path FROM ingest_leases WHERE child_path IS NOT NULL"))
        {
            ct.ThrowIfCancellationRequested();
            if (row["child_path"] is not string path || !Literal(path)
                || !Path.IsPathFullyQualified(path)) throw Refusal();
        }

        RequireRetainedHistory(ct);
        RequireMedia(ct);

        // This observes only this supervisor's native Job. It is neither an
        // external process census nor authority over workers from an old host.
        if (!supervisor.IsEmpty) throw Refusal();
    }

    private void RequireRetainedHistory(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (store.Db.Scalar<long>("""
            SELECT (SELECT COUNT(*) FROM recording_segments)
                 + (SELECT COUNT(*) FROM recording_epochs)
                 + (SELECT COUNT(*) FROM gaps)
                 + (SELECT COUNT(*) FROM finalization_outputs)
            """) > 4096) throw Refusal();

        // Every indexed owner must have finished capture and published media.
        // Lease rows have independently passed the worker/closure allowlist above.
        if (store.Db.Scalar<long>("""
            WITH indexed(recording_id) AS (
                SELECT recording_id FROM recording_segments
                UNION ALL SELECT recording_id FROM recording_epochs
                UNION ALL SELECT recording_id FROM gaps
                UNION ALL SELECT recording_id FROM finalization_outputs
            )
            SELECT COUNT(*) FROM indexed i
            WHERE NOT EXISTS (
                SELECT 1 FROM recordings r JOIN jobs j
                  ON j.id COLLATE BINARY=r.job_id COLLATE BINARY
                 AND j.recording_id COLLATE BINARY=r.id COLLATE BINARY
                WHERE r.id COLLATE BINARY=i.recording_id COLLATE BINARY
                  AND j.state COLLATE BINARY IN ('complete','partial')
                  AND r.status COLLATE BINARY=j.state COLLATE BINARY
                  AND r.deletion_state COLLATE BINARY='none' AND r.has_media=1
                  AND typeof(r.published_path)='text' AND length(r.published_path)>0
                  AND typeof(r.published_volume)='text' AND length(r.published_volume)>0
                  AND typeof(r.published_file_id)='text' AND length(r.published_file_id)>0
                  AND typeof(r.started_ms)='integer'
                  AND typeof(r.finished_ms)='integer' AND r.started_ms<=r.finished_ms
                  AND EXISTS (SELECT 1 FROM ingest_leases l
                              WHERE l.job_id COLLATE BINARY=j.id COLLATE BINARY
                                AND l.state COLLATE BINARY='released'
                                AND l.acquired_ms<=r.finished_ms)
            )
            """) != 0) throw Refusal();

        ct.ThrowIfCancellationRequested();
        if (store.Db.Scalar<long>("""
            SELECT
                (SELECT COUNT(*) FROM recording_epochs e
                 WHERE (typeof(e.epoch)='integer' AND e.epoch>=0 AND e.epoch<=2147483647
                    AND typeof(e.started_ms)='integer' AND typeof(e.ended_ms)='integer'
                    AND e.started_ms<=e.ended_ms
                    AND EXISTS (SELECT 1 FROM recordings r
                                WHERE r.id COLLATE BINARY=e.recording_id COLLATE BINARY
                                  AND r.started_ms<=e.started_ms
                                  AND e.ended_ms<=r.finished_ms)) IS NOT 1)
                +
                (SELECT COUNT(*) FROM recording_segments s
                 WHERE (typeof(s.epoch)='integer' AND s.epoch>=0
                    AND typeof(s.ordinal)='integer' AND s.ordinal>=0
                    AND typeof(s.duration_seconds) IN ('integer','real')
                    AND s.duration_seconds>0 AND s.duration_seconds<=86400
                    AND typeof(s.sealed_ms)='integer'
                    AND typeof(s.byte_length)='integer' AND s.byte_length>0
                    AND typeof(s.file_volume)='text' AND length(s.file_volume)>0
                    AND typeof(s.file_id)='text' AND length(s.file_id)>0
                    AND EXISTS (SELECT 1 FROM recording_epochs e
                                WHERE e.recording_id COLLATE BINARY=s.recording_id COLLATE BINARY
                                  AND e.epoch=s.epoch
                                  AND e.started_ms<=s.sealed_ms AND s.sealed_ms<=e.ended_ms)) IS NOT 1)
                +
                (SELECT COUNT(*) FROM gaps g
                 WHERE (typeof(g.start_ms)='integer' AND typeof(g.end_ms)='integer'
                    AND g.start_ms<=g.end_ms
                    AND g.precision COLLATE BINARY IN ('estimated','unknown')
                    AND EXISTS (SELECT 1 FROM recordings r
                                WHERE r.id COLLATE BINARY=g.recording_id COLLATE BINARY
                                  AND r.started_ms<=g.start_ms AND g.end_ms<=r.finished_ms)) IS NOT 1)
                +
                (SELECT COUNT(*) FROM recordings r
                 WHERE (EXISTS (SELECT 1 FROM recording_segments s
                                WHERE s.recording_id COLLATE BINARY=r.id COLLATE BINARY)
                     OR EXISTS (SELECT 1 FROM recording_epochs e
                                WHERE e.recording_id COLLATE BINARY=r.id COLLATE BINARY)
                     OR EXISTS (SELECT 1 FROM gaps g
                                WHERE g.recording_id COLLATE BINARY=r.id COLLATE BINARY))
                   AND (typeof(r.gap_count)='integer' AND r.gap_count>=0
                        AND r.gap_count=(SELECT COUNT(*) FROM gaps g
                                         WHERE g.recording_id COLLATE BINARY=r.id COLLATE BINARY)) IS NOT 1)
            """) != 0) throw Refusal();

        foreach (var row in store.Db.Query("SELECT recording_id,epoch,directory_name FROM recording_epochs"))
        {
            ct.ThrowIfCancellationRequested();
            if (row["recording_id"] is not string recordingId || !MediaComponent(recordingId)
                || row["epoch"] is not long epoch
                || row["directory_name"] is not string directory
                || directory != "epoch-" + epoch.ToString("D6", System.Globalization.CultureInfo.InvariantCulture))
                throw Refusal();
        }
        ct.ThrowIfCancellationRequested();
    }

    private void RequireMedia(CancellationToken ct)
    {
        // The existing offline handoff inventory covers one media root. A two-volume
        // handoff must carry and validate the archive before it can report readiness.
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM segment_archives WHERE state<>'deleted') OR EXISTS(SELECT 1 FROM capture_spools p JOIN recordings r ON r.id=p.recording_id WHERE r.has_media=1 AND r.deletion_state<>'deleted')") != 0) throw Refusal();
        const int maxEntries = 4096;
        const int maxDepth = 32;
        // Bound materialization as well as enumeration. Optional journal rows
        // have already been required to link reciprocally to retained media.
        if (store.Db.Scalar<long>("""
            SELECT (SELECT COUNT(*) FROM recordings WHERE has_media=1)
                 + (SELECT COUNT(*) FROM recording_segments)
                 + (SELECT COUNT(*) FROM finalization_outputs)
            """) > maxEntries)
            throw Refusal();
        var files = new Dictionary<string, (FileIdentity Identity, long? Length)>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stagingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddExpected(string relative, FileIdentity identity, long? length)
        {
            if (!files.TryAdd(relative, (identity, length))) throw Refusal();
            for (var slash = relative.IndexOf('/'); slash >= 0; slash = relative.IndexOf('/', slash + 1))
            {
                var ancestor = relative[..slash];
                if (directories.TryGetValue(ancestor, out var existing) && existing != ancestor)
                    throw Refusal();
                directories.Add(ancestor);
            }
            if (files.Count + directories.Count > maxEntries) throw Refusal();
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var root = Path.GetFullPath(store.MediaRoot);
            var rootAttributes = File.GetAttributes(root);
            if ((rootAttributes & FileAttributes.Directory) == 0
                || (rootAttributes & FileAttributes.ReparsePoint) != 0) throw Refusal();

            foreach (var row in store.Db.Query("""
                SELECT r.published_path,r.published_volume,r.published_file_id,
                       f.byte_length,f.staging_relative_path
                FROM recordings r LEFT JOIN finalization_outputs f
                  ON f.recording_id COLLATE BINARY=r.id COLLATE BINARY
                WHERE r.has_media=1
                """))
            {
                ct.ThrowIfCancellationRequested();
                if (row["published_path"] is not string relative
                    || !MediaRelative(relative, maxDepth)
                    || relative.Split('/').Any(part => part.Equals(".working", StringComparison.OrdinalIgnoreCase)
                        || part.Equals("staging", StringComparison.OrdinalIgnoreCase))
                    || row["published_volume"] is not string volume || !Literal(volume)
                    || row["published_file_id"] is not string fileId || !Literal(fileId)) throw Refusal();
                if (row["staging_relative_path"] is not null)
                {
                    if (row["staging_relative_path"] is not string staging
                        || !MediaRelative(staging, maxDepth) || !stagingPaths.Add(staging)) throw Refusal();
                }
                // Staging history never grants admission to a file or directory.
                AddExpected(relative, new FileIdentity(volume, fileId), row["byte_length"] as long?);
            }

            foreach (var row in store.Db.Query("SELECT relative_path,file_volume,file_id,byte_length FROM commercial_exports WHERE state='published'"))
            {
                ct.ThrowIfCancellationRequested();
                if (row["relative_path"] is not string relative || !MediaRelative(relative, maxDepth)
                    || !relative.StartsWith("Other/", StringComparison.Ordinal)
                    || !CommercialRemovalWorker.IsCopy(relative)
                    || row["file_volume"] is not string volume || !Literal(volume)
                    || row["file_id"] is not string fileId || !Literal(fileId)
                    || row["byte_length"] is not long length || length <= 0) throw Refusal();
                AddExpected(relative, new FileIdentity(volume, fileId), length);
            }

            foreach (var row in store.Db.Query("""
                SELECT s.recording_id,s.relative_path,s.file_volume,s.file_id,s.byte_length,
                       e.directory_name
                FROM recording_segments s JOIN recording_epochs e
                  ON e.recording_id COLLATE BINARY=s.recording_id COLLATE BINARY
                 AND e.epoch=s.epoch
                """))
            {
                ct.ThrowIfCancellationRequested();
                if (row["recording_id"] is not string recordingId || !MediaComponent(recordingId)
                    || row["directory_name"] is not string epochDirectory
                    || row["relative_path"] is not string relative || !MediaRelative(relative, maxDepth)
                    || row["file_volume"] is not string volume || !Literal(volume)
                    || row["file_id"] is not string fileId || !Literal(fileId)
                    || row["byte_length"] is not long length || length<=0) throw Refusal();
                var parent = ".working/" + recordingId + "/" + epochDirectory + "/";
                if (!relative.StartsWith(parent, StringComparison.Ordinal)
                    || !MediaComponent(relative[parent.Length..])) throw Refusal();
                AddExpected(relative, new FileIdentity(volume, fileId), length);
            }
            foreach (var staging in stagingPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (files.ContainsKey(staging) || directories.Contains(staging)) throw Refusal();
            }

            if (files.Count != 0 && new StorageGate(store).ConfigurationIssue() is not null) throw Refusal();
            foreach (var directory in directories)
                if (files.ContainsKey(directory)) throw Refusal();

            var pending = new Stack<(string Path, string Relative)>();
            pending.Push((root, ""));
            var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            while (pending.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                var current = pending.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(current.Path))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++count > maxEntries) throw Refusal();
                    var relative = current.Relative + Path.GetFileName(entry);
                    // Syntax alone grants no ownership. Only the exact expected
                    // files and their required ancestors may exist, including .working.
                    if (!MediaRelative(relative, maxDepth) || !entries.Add(relative)
                        || stagingPaths.Contains(relative)) throw Refusal();
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw Refusal();
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!directories.TryGetValue(relative, out var canonical) || canonical != relative)
                            throw Refusal();
                        // Observe each required ancestor natively without writing.
                        _ = OwnedFileDeletion.ReadDirectory(entry);
                        pending.Push((entry, relative + "/"));
                        continue;
                    }
                    if (!files.TryGetValue(relative, out var expected)
                        || !files.Keys.Contains(relative, StringComparer.Ordinal)
                        || !observed.Add(relative)) throw Refusal();
                    var length = new FileInfo(entry).Length;
                    if (length <= 0 || (expected.Length is long journalLength && length != journalLength)
                        || OwnedFileDeletion.ReadFile(entry) != expected.Identity) throw Refusal();
                    // Repeat observable pathname facts; this is not exclusion
                    // of external writers or an exclusive ownership guarantee.
                    if ((File.GetAttributes(entry) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                        || new FileInfo(entry).Length != length) throw Refusal();
                }
            }
            if (observed.Count != files.Count) throw Refusal();
            if (files.Count != 0 && new StorageGate(store).ConfigurationIssue() is not null) throw Refusal();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException
            or ArgumentException or NotSupportedException or OverflowException
            or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            throw Refusal();
        }
    }

    private static bool MediaRelative(string relative, int maxDepth)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 4096
            || Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Contains(':')) return false;
        var parts = relative.Split('/');
        if (parts.Length > maxDepth) return false;
        foreach (var part in parts)
        {
            // Syntax only; expected-set construction establishes ownership.
            if (part.Length == 0 || part is "." or ".."
                || part.EndsWith('.') || part.EndsWith(' ')) return false;
            foreach (var c in part)
                if (char.IsControl(c) || FileNames.Forbidden.Contains(c)) return false;
        }
        return true;
    }

    private static bool MediaComponent(string value) => Literal(value)
        && !value.Contains('/') && MediaRelative(value, 1)
        && !value.Equals(".working", StringComparison.OrdinalIgnoreCase)
        && !value.Equals("staging", StringComparison.OrdinalIgnoreCase);

    private static void ValidateIdentity(string actor, long version, string owner)
    {
        if (version <= 0 || !Literal(actor) || !Literal(owner))
            throw new ActivityRefusal(422, "terminal-identity-invalid");
    }

    private static bool Literal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256) return false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsControl(c)) return false;
            if (char.IsHighSurrogate(c))
            {
                if (++i >= value.Length || !char.IsLowSurrogate(value[i])) return false;
            }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    private static ActivityRefusal Refusal() => new(409, "terminal-quiescence-refused");
}
