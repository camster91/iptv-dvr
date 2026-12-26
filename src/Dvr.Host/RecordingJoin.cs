using System.Globalization;

namespace Dvr.Host;

// A recording that moved between copies of a station is saved in pieces that may differ in size and format.
// The same goes for one whose file could not be made in the usual way, for want of room or because it came out broken.
// This makes one ordinary file of them, so ad removal and Plex treat it like any other recording.
// The pieces stay where they are until the usual housekeeping has a verified copy.
internal sealed class RecordingJoin(DvrStore store, StorageGate storage, ProcessSupervisor supervisor, IConfiguration config, ILogger<RecordingJoin> logger) : BackgroundService
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS recording_joins(recording_id TEXT PRIMARY KEY,state TEXT NOT NULL,pieces INTEGER NOT NULL,at_ms INTEGER NOT NULL);
        """);

    // Recordings that went wrong in a way that may pass, and when to look again. The others don't wait for them.
    private readonly Dictionary<string, long> later = new(StringComparer.Ordinal);
    private const long TryAgain = 3_600_000;

    private sealed record Piece(List<string> Files, double Seconds, MediaInfo Info);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(config.GetValue("Dvr:JoinCheckSeconds", 30)));
        while (await timer.WaitForNextTickAsync(ct))
        {
            using var work = store.Activity.TryEnter(out _);
            if (work is null) continue;
            try { await NextAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (ProcessOwnershipUncertainException) { logger.LogError("Joining recordings stopped because its worker could not be closed."); return; }
            catch (Exception ex) { logger.LogWarning("Joining a recording will be tried again ({Type}).", ex.GetType().Name); }
        }
    }

    internal async Task<bool> NextAsync(CancellationToken ct)
    {
        OwnBackups.LookThrough(store);
        if (storage.ConfigurationIssue() is not null || store.LookThrough) return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = store.Db.Query($"""
            SELECT r.id,r.title,r.job_id,(SELECT SUM(byte_length) FROM recording_segments s WHERE s.recording_id=r.id) AS bytes
            FROM recordings r JOIN jobs j ON j.id=r.job_id
            WHERE j.state='partial' AND j.reason IN ('feed-fallback-segment-playback','finalization-validation-failed','deferred-finalization-failed',
                'finalization-dvr-quota-exceeded','finalization-free-space-reserve-reached','finalization-storage-observation-unavailable') AND r.status='partial' AND r.published_path IS NULL
              AND r.has_media=1 AND r.deletion_state='none' AND r.finished_ms>? AND r.finished_ms<=?
              AND NOT EXISTS(SELECT 1 FROM recording_joins x WHERE x.recording_id=r.id)
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=r.id AND v.reason<>'reviewed-ok')
            ORDER BY r.finished_ms,r.id
            """, now - 14L * 86_400_000, QuietTime.Before(store, now)).FirstOrDefault(r => later.GetValueOrDefault((string)r["id"]!, long.MinValue) <= Environment.TickCount64);
        if (row is null) return false;
        later[(string)row["id"]!] = Environment.TickCount64 + TryAgain;
        string id = (string)row["id"]!, title = (string)row["title"]!, job = (string)row["job_id"]!;
        if (Resume(id, job)) return true;
        if (!ClearFailed(id)) return false;
        // Wait for room, rather than give up on the recording.
        if (!storage.Check(Convert.ToInt64(row["bytes"]) * 2).Allowed) { later.Remove(id); return false; }
        var scratch = Path.Combine(store.StateRoot, "join-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var pinned = new List<Stream>();
        try
        {
            var pieces = await Pieces(id, scratch, pinned, ct);
            var outcome = pieces.Count == 0 ? null : await Make(id, title, job, pieces, scratch, ct);
            if (outcome is "stopped") { later.Remove(id); return false; }
            store.Db.Execute("INSERT OR REPLACE INTO recording_joins(recording_id,state,pieces,at_ms) VALUES(?,?,?,?)", id, outcome ?? "failed", pieces.Count, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            logger.LogInformation("Joined recording {RecordingId}: {Outcome}, {Pieces} pieces", id, outcome ?? "failed", pieces.Count);
            return outcome is not null;
        }
        finally
        {
            foreach (var file in pinned) file.Dispose();
            TidyFolder.Remove(scratch);
        }
    }

    // One piece per stretch on the same connection. The files are held open so housekeeping can't move them meanwhile.
    private async Task<List<Piece>> Pieces(string id, string scratch, List<Stream> pinned, CancellationToken ct)
    {
        var pieces = new List<Piece>();
        double all = 0, unreadable = 0;
        foreach (var epoch in store.Db.Query("SELECT * FROM recording_segments WHERE recording_id=? AND byte_length>0 AND duration_seconds>0 ORDER BY epoch,ordinal", id).GroupBy(r => (long)r["epoch"]!))
        {
            var files = new List<string>();
            foreach (var segment in epoch)
            {
                var file = PlexRecordingTuner.OpenSegment(store, id, segment);
                pinned.Add(file);
                files.Add(((FileStream)file).Name);
            }
            var seconds = epoch.Sum(r => Convert.ToDouble(r["duration_seconds"]));
            all += seconds;
            // The middle of a stretch is past any broken pictures at its start. When that file is the damaged one, others may do.
            MediaInfo? info = null;
            foreach (var at in new[] { files.Count / 2, files.Count / 4, files.Count * 3 / 4, files.Count - 1, 0 }.Distinct())
                if ((info = await MediaTool.Probe(supervisor, config, files[at], ct)) is { Picture: not null }) break;
            if (info is not { Picture: not null }) { unreadable += seconds; continue; }
            pieces.Add(new(files, seconds, info));
        }
        // A scrap without a picture can go, but a file that misses part of the show must not pass for the recording.
        return unreadable > Math.Max(10, all * 0.02) ? [] : pieces;
    }

    private async Task<string?> Make(string id, string title, string job, List<Piece> pieces, string scratch, CancellationToken ct)
    {
        var staging = $".working/{id}/finalization/joined.mkv";
        var output = Full(staging);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using (new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        var identity = OwnedFileDeletion.ReadFile(output);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Db.Execute("""
            INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,?,'writing',?,?,0,?,?)
            ON CONFLICT(recording_id) DO UPDATE SET staging_relative_path=excluded.staging_relative_path,final_relative_path=excluded.final_relative_path,state='writing',
              file_volume=excluded.file_volume,file_id=excluded.file_id,byte_length=0,updated_ms=excluded.updated_ms
            """, id, staging, FinalName(id, title), identity.Volume, identity.FileId, now, now);
        var total = pieces.Sum(p => p.Seconds);
        // Look closely at every place two pieces meet.
        var joints = new List<double> { total / 2 };
        for (double at = 0, i = 0; i < pieces.Count - 1; i++) joints.Add(Math.Max(0, (at += pieces[(int)i].Seconds) - 3));
        var main = pieces.GroupBy(p => (p.Info.Picture!.Width, p.Info.Picture.Height, Math.Round(p.Info.Picture.Rate, 2))).MaxBy(g => g.Sum(p => p.Seconds))!.MaxBy(p => p.Seconds)!.Info;
        var stopped = false;
        // Also when the DVR is about to be stopped for an update; the join then starts again afterwards.
        bool Stop() => stopped = stopped || !storage.Check().Allowed || store.Activity.Snapshot().Phase != "open";
        async Task<bool> Good() => OwnedFileDeletion.ReadFile(output) == identity && new FileInfo(output).Length > 0 &&
            await MediaTool.Probe(supervisor, config, output, ct) is { Picture: not null } made && Math.Abs(made.Duration - total) <= Math.Max(4 + pieces.Count, total * 0.02) &&
            await MediaTool.Plays(supervisor, config, output, Math.Min(main.Picture!.Rate, 30), joints.Where(at => at + 6 < total), ct);
        string? how = null;
        if (!Stop() && pieces.All(p => p.Info.SameFormat(pieces[0].Info)))
        {
            var list = await List(Path.Combine(scratch, "all.txt"), pieces.SelectMany(p => p.Files), ct);
            var run = await MediaTool.Run(supervisor, config["Dvr:FfmpegPath"], ["-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe", "-f", "concat", "-safe", "0", "-i", list,
                .. RecorderService.PictureAndSound, "-f", "matroska", "-y", output], TimeSpan.FromHours(1), ct, Stop);
            if (run.Code == 0 && await Good()) how = "copied";
        }
        if (how is null && !stopped)
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe" };
            for (var i = 0; i < pieces.Count; i++)
                args.AddRange(["-threads", "2", "-fflags", "+discardcorrupt+genpts", "-f", "concat", "-safe", "0", "-i", await List(Path.Combine(scratch, i + ".txt"), pieces[i].Files, ct)]);
            var graph = Path.Combine(scratch, "graph.txt");
            await File.WriteAllTextAsync(graph, Graph(pieces.Select(p => (p.Info, p.Seconds)).ToArray(), main), ct);
            args.AddRange(["-filter_complex_threads", "2", "-filter_complex_script", graph, "-map", "[v]"]);
            if (pieces.Any(p => p.Info.Sound.Count > 0)) args.AddRange(["-map", "[a]", "-c:a", "aac", "-b:a", main.Sound.Count > 0 && main.Sound[0].Channels > 2 ? "384k" : "192k"]);
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "19", "-threads:v", "3", "-f", "matroska", "-y", output]);
            var run = await MediaTool.Run(supervisor, config["Dvr:FfmpegPath"], args, TimeSpan.FromHours(6), ct, Stop);
            if (run.Code == 0 && await Good()) how = "converted";
        }
        if (how is null)
        {
            Discard(id, staging, identity);
            return stopped ? "stopped" : null;
        }
        store.Db.Execute("UPDATE finalization_outputs SET state='publishing',byte_length=?,updated_ms=? WHERE recording_id=?", new FileInfo(output).Length, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id);
        return Resume(id, job) ? how : null;
    }

    // Brings every piece to the main piece's size, speed and sound. A piece without sound gets silence.
    internal static string Graph(IReadOnlyList<(MediaInfo Info, double Seconds)> pieces, MediaInfo main)
    {
        var text = new System.Text.StringBuilder();
        var picture = main.Picture!;
        int width = picture.Width & ~1, height = picture.Height & ~1;
        var rate = picture.Rate is > 1 and <= 60 ? picture.Rate : 30;
        var layout = pieces.Any(p => p.Info.Sound.Count > 0 && p.Info.Sound[0].Channels > 2) && main.Sound.Count > 0 && main.Sound[0].Channels > 2 ? "5.1" : "stereo";
        var sound = pieces.Any(p => p.Info.Sound.Count > 0);
        for (var i = 0; i < pieces.Count; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"[{i}:v:0]bwdif=mode=send_frame:deint=interlaced,fps={rate:0.#####}:start_time=0,scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p[v{i}];\n");
            if (!sound) continue;
            if (pieces[i].Info.Sound.Count > 0) text.Append(CultureInfo.InvariantCulture, $"[{i}:a:0]aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts={layout}[a{i}];\n");
            else text.Append(CultureInfo.InvariantCulture, $"anullsrc=r=48000:cl={layout}:d={pieces[i].Seconds:0.###},aformat=sample_fmts=fltp:channel_layouts={layout}[a{i}];\n");
        }
        for (var i = 0; i < pieces.Count; i++) text.Append(CultureInfo.InvariantCulture, $"[v{i}]").Append(sound ? FormattableString.Invariant($"[a{i}]") : "");
        return text.Append(CultureInfo.InvariantCulture, $"concat=n={pieces.Count}:v=1:a={(sound ? 1 : 0)}[v]").Append(sound ? "[a]" : "").ToString();
    }

    // Finishes a join that got as far as a checked file; clears away one that didn't.
    private bool Resume(string id, string job)
    {
        var row = store.Db.Query("SELECT * FROM finalization_outputs WHERE recording_id=?", id).SingleOrDefault();
        if (row is null || row["file_volume"] is not string volume || row["file_id"] is not string file || (string)row["staging_relative_path"]! is not { } staging || !staging.EndsWith("/joined.mkv", StringComparison.Ordinal)) return false;
        var identity = new FileIdentity(volume, file);
        if (row["state"] is not "publishing")
        {
            if (row["state"] is "writing") Discard(id, staging, identity);
            return false;
        }
        var final = (string)row["final_relative_path"]!;
        var length = (long)row["byte_length"]!;
        if (File.Exists(Full(staging)))
        {
            if (OwnedFileDeletion.ReadFile(Full(staging)) != identity || File.Exists(Full(final))) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(Full(final))!);
            File.Move(Full(staging), Full(final), false);
        }
        if (!File.Exists(Full(final)) || OwnedFileDeletion.ReadFile(Full(final)) != identity || new FileInfo(Full(final)).Length != length) return false;
        return store.Db.Transaction(() =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (store.Db.Execute("UPDATE recordings SET published_path=?,published_volume=?,published_file_id=?,version=version+1 WHERE id=? AND deletion_state='none' AND published_path IS NULL", final, volume, file, id) != 1) return false;
            store.Db.Execute("UPDATE finalization_outputs SET state='published',updated_ms=? WHERE recording_id=?", now, id);
            var state = Whole(id) ? "complete" : "partial";
            store.Db.Execute("UPDATE recordings SET status=? WHERE id=?", state, id);
            store.Db.Execute("UPDATE jobs SET state=?,reason=NULL,version=version+1 WHERE id=?", state, job);
            store.Db.Execute("INSERT OR IGNORE INTO recording_joins(recording_id,state,pieces,at_ms) VALUES(?,'copied',0,?)", id, now);
            return true;
        });
    }

    // Removes the broken file the recorder left when it couldn't finish. False when that file isn't surely ours or was good after all.
    private bool ClearFailed(string id)
    {
        if (store.Db.Query("SELECT * FROM finalization_outputs WHERE recording_id=?", id).SingleOrDefault() is not { } row) return true;
        var staging = (string)row["staging_relative_path"]!;
        if (staging.EndsWith("/joined.mkv", StringComparison.Ordinal)) return true;
        if (row["state"] is "publishing" or "published" or "deleted") return false;
        if (!File.Exists(Full(staging))) return true;
        if (row["file_volume"] is not string volume || row["file_id"] is not string file || OwnedFileDeletion.ReadFile(Full(staging)) != new FileIdentity(volume, file)) return false;
        var root = store.Db.Query("SELECT root_volume,root_file_id FROM settings WHERE id=1").Single();
        OwnedFileDeletion.Delete(store.MediaRoot, new((string)root["root_volume"]!, (string)root["root_file_id"]!), staging, new(volume, file));
        store.Db.Execute("UPDATE finalization_outputs SET state='reclaimed',updated_ms=? WHERE recording_id=?", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id);
        return true;
    }

    private bool Whole(string id) => store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM recordings WHERE id=? AND gap_count=0 AND coverage_uncertain=0)", id) == 1;

    // Only ever the half-made file this worker created itself.
    private void Discard(string id, string staging, FileIdentity identity)
    {
        if (File.Exists(Full(staging)))
        {
            var root = store.Db.Query("SELECT root_volume,root_file_id FROM settings WHERE id=1").Single();
            OwnedFileDeletion.Delete(store.MediaRoot, new((string)root["root_volume"]!, (string)root["root_file_id"]!), staging, identity);
        }
        store.Db.Execute("DELETE FROM finalization_outputs WHERE recording_id=? AND state='writing'", id);
    }

    private string FinalName(string id, string title)
    {
        var safe = string.Concat(title.Select(c => FileNames.Forbidden.Contains(c) ? '_' : c));
        return $"Other/{(safe.Length > 80 ? safe[..80] : safe)} - {id[..8]}{(Whole(id) ? "" : " (Partial)")}.mkv";
    }

    private static async Task<string> List(string path, IEnumerable<string> files, CancellationToken ct)
    {
        await File.WriteAllLinesAsync(path, files.Select(f => "file '" + f.Replace("'", "'\\''", StringComparison.Ordinal) + "'"), ct);
        return path;
    }

    private string Full(string relative) => Path.Combine(store.MediaRoot, relative.Replace('/', Path.DirectorySeparatorChar));
}
