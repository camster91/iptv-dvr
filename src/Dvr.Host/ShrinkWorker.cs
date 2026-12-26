using System.Diagnostics;

namespace Dvr.Host;

// Re-encodes older recordings in the Plex folder to H.265, which takes about half the room. The smaller file is played
// through and compared before it takes over the name, and the bigger one is kept until the owner approves its removal.
internal sealed class ShrinkWorker(DvrStore store, StorageGate storage, ProcessSupervisor supervisor, IConfiguration config,
    ILogger<ShrinkWorker> logger, ILogger<PlexExportWorker> plexLogger) : BackgroundService
{
    internal const double WorthIt = 0.8;
    private readonly PlexExportWorker plex = new(store, storage, config, plexLogger);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config["Dvr:PlexExportRoot"])) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(config.GetValue("Dvr:ShrinkCheckSeconds", 300)));
        while (await timer.WaitForNextTickAsync(ct))
        {
            using var work = store.Activity.TryEnter(out _);
            if (work is null) continue;
            try { await NextAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (ProcessOwnershipUncertainException) { logger.LogError("Shrinking stopped because its worker could not be closed."); return; }
            catch (Exception ex) { logger.LogWarning("Shrinking a recording will be tried again ({Type}).", ex.GetType().Name); }
        }
    }

    // Returns what happened to one recording, or null when there was nothing to do.
    internal async Task<string?> NextAsync(long now, CancellationToken ct)
    {
        if (!Helpers.On(store, Helpers.Shrink) || plex.Place() is not { } place) return null;
        plex.EnsureExportReceipts();
        // A half-made file from an earlier run is this worker's own; start it again.
        foreach (var row in store.Db.Query("SELECT * FROM plex_swaps WHERE kind='shrunk' AND state='copying'")) plex.DropStage(row, null);
        // Starts only while nothing records. It runs at the lowest priority, so a recording that starts later isn't disturbed.
        if (!QuietTime.Now(store, now)) return null;
        foreach (var candidate in store.Db.Query("""
            SELECT p.recording_id FROM plex_exports p WHERE p.state='delivered' AND p.delivered_ms<=? AND p.bytes>=?
              AND NOT EXISTS(SELECT 1 FROM plex_swaps s WHERE s.recording_id=p.recording_id AND (s.kind='shrunk' OR s.state NOT IN ('done','gone','failed')))
              AND NOT EXISTS(SELECT 1 FROM commercial_exports e WHERE e.recording_id=p.recording_id AND (e.state='writing' OR e.state='published' AND e.play_tested<>-1 AND p.commercial_free=0))
            ORDER BY p.delivered_ms LIMIT 20
            """, now - config.GetValue("Dvr:ShrinkAfterDays", 30) * 86_400_000L, config.GetValue("Dvr:ShrinkMinimumBytes", 300_000_000L)))
        {
            var id = (string)candidate["recording_id"]!;
            if (PlexExportWorker.Current(store, place.Root, place.Identity, id) is not { } row) { Done(place.Identity, id, "gone"); continue; }
            return await ShrinkAsync(place.Root, place.Identity, id, row, ct);
        }
        return null;
    }

    private async Task<string?> ShrinkAsync(string root, FileIdentity rootId, string id, IReadOnlyDictionary<string, object?> row, CancellationToken ct)
    {
        var source = PlexNames.Full(root, (string)row["filename"]!);
        var bytes = (long)row["bytes"]!;
        using var pinned = OwnedFileDeletion.OpenVerifiedRead(source, new((string)row["file_volume"]!, (string)row["file_id"]!), bytes);
        if (await MediaTool.Probe(supervisor, config, source, ct) is not { Picture: { } picture, Duration: > 0 } before) return Done(rootId, id, "failed");
        if (picture.Codec is "hevc" or "av1" or "vp9") return Done(rootId, id, "small-already");
        if (plex.Room() < bytes) return null;
        var stage = PlexExportWorker.NewStage();
        var path = Path.Combine(root, stage);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        PlexExportWorker.BeginSwap(store, rootId, id, PlexExportWorker.Shrunk, stage, OwnedFileDeletion.ReadFile(path), 0);
        var journal = store.Db.Query("SELECT * FROM plex_swaps WHERE recording_id=? AND kind='shrunk'", id).Single();
        var clock = Stopwatch.StartNew();
        bool full = false, leaving = false;
        // A long job must not hold up a stop for an update. It starts again afterwards.
        bool Leave() => leaving = leaving || store.Activity.Snapshot().Phase != "open";
        var run = await MediaTool.Run(supervisor, config["Dvr:FfmpegPath"], ["-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe",
            "-max_error_rate", "0.01", "-threads", "2", "-i", source, "-map", "0:v:0", "-map", "0:a?", "-map", "0:s?", "-c", "copy",
            "-vf", "bwdif=mode=send_frame:deint=interlaced", "-c:v", "libx265", "-preset", "medium", "-crf", "22", "-a53cc", "1", "-x265-params", "pools=4:log-level=error",
            "-f", "matroska", "-y", path], TimeSpan.FromHours(16), ct,
            // No point finishing a file that is no smaller, or filling the disk.
            () => Leave() || (full = plex.Room() <= 0) || new FileInfo(path).Length > bytes * WorthIt, idle: true);
        var length = new FileInfo(path).Length;
        var verdict = full || leaving ? "wait" : length > bytes * WorthIt ? "not-smaller" : run.Code != 0 || !await SameShow(source, path, before, Leave, ct) ? "failed" : null;
        if (leaving) verdict = "wait";
        if (verdict is not null)
        {
            plex.DropStage(journal, verdict == "wait" ? null : verdict);
            logger.LogInformation("Recording {RecordingId} was not made smaller ({Reason})", id, verdict);
            return verdict;
        }
        string digest;
        using (var made = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) digest = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(made, ct));
        // The Plex delivery worker does the exchange, the same way as for an ad-free copy.
        store.Db.Execute("UPDATE plex_swaps SET state='staged',bytes=?,sha256=? WHERE recording_id=? AND kind='shrunk' AND state='copying'", length, digest, id);
        logger.LogInformation("Recording {RecordingId} went from {Before} to {After} MB in {Minutes:0} minutes", id, bytes / 1_000_000, length / 1_000_000, clock.Elapsed.TotalMinutes);
        return "staged";
    }

    // Every picture must decode, the length and sound must match, and the picture has to look the same in several places.
    private async Task<bool> SameShow(string source, string made, MediaInfo before, Func<bool> leave, CancellationToken ct)
    {
        if (await MediaTool.Probe(supervisor, config, made, ct) is not { Picture: { Codec: "hevc" } picture } after || Math.Abs(after.Duration - before.Duration) > 1.5 ||
            after.Sound.Count != before.Sound.Count || picture.Width != before.Picture!.Width || picture.Height != before.Picture.Height) return false;
        if ((await MediaTool.Run(supervisor, config["Dvr:FfmpegPath"], ["-hide_banner", "-loglevel", "error", "-nostdin", "-xerror", "-protocol_whitelist", "file,pipe", "-threads", "2",
            "-i", made, "-map", "0", "-f", "null", "-"], TimeSpan.FromHours(4), ct, leave, idle: true)).Code != 0) return false;
        foreach (var part in new[] { 0.1, 0.5, 0.85 })
        {
            var at = FormattableString.Invariant($"{before.Duration * part:0.###}");
            var (code, _, notes) = await MediaTool.Run(supervisor, config["Dvr:FfmpegPath"], ["-hide_banner", "-nostats", "-nostdin", "-protocol_whitelist", "file,pipe", "-ss", at, "-t", "4", "-i", source,
                "-ss", at, "-t", "4", "-i", made, "-lavfi", "[0:v:0]bwdif=mode=send_frame:deint=interlaced,format=yuv420p,settb=AVTB,setpts=PTS-STARTPTS[a];[1:v:0]format=yuv420p,settb=AVTB,setpts=PTS-STARTPTS[b];[a][b]ssim",
                "-f", "null", "-"], TimeSpan.FromMinutes(5), ct, leave, idle: true);
            var found = System.Text.RegularExpressions.Regex.Match(notes, @"SSIM .*All:([\d.]+)");
            if (code != 0 || !found.Success || double.Parse(found.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) < 0.9) return false;
        }
        return true;
    }

    private string Done(FileIdentity root, string id, string state)
    {
        store.Db.Execute("INSERT OR REPLACE INTO plex_swaps(recording_id,kind,state,root_volume,root_id,stage,file_volume,file_id,bytes,at_ms) VALUES(?,'shrunk',?,?,?,'','','',0,?)",
            id, state, root.Volume, root.FileId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return state;
    }

    // The bigger files that were replaced. Each needs its own approval to go.
    internal static object Originals(DvrStore store, string? root)
    {
        var items = Kept(store).Where(r => Removable(store, root, r)).Select(r => new
        {
            id = r["recording_id"], kind = r["kind"], title = r["title"] as string ?? "Recording", bytes = Convert.ToInt64(r["old_bytes"]), smallerBytes = Convert.ToInt64(r["bytes"]), atMs = r["at_ms"]
        }).ToArray();
        return new { items, totalBytes = items.Sum(i => i.bytes) };
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> Kept(DvrStore store) => store.Db.Query("""
        SELECT s.*,r.title FROM plex_swaps s LEFT JOIN recordings r ON r.id=s.recording_id WHERE s.kind='shrunk' AND s.state='done' AND s.aside IS NOT NULL ORDER BY s.at_ms LIMIT 200
        """);

    private static bool Removable(DvrStore store, string? root, IReadOnlyDictionary<string, object?> row) => root is not null && Path.IsPathFullyQualified(root) &&
        PlexExportWorker.Current(store, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), new((string)row["root_volume"]!, (string)row["root_id"]!), (string)row["recording_id"]!) is { } now &&
        now["file_id"] as string == row["file_id"] as string && now["file_volume"] as string == row["file_volume"] as string;

    internal static object Remove(DvrStore store, string? root, string id)
    {
        if (Kept(store).SingleOrDefault(r => r["recording_id"] as string == id) is not { } row || !Removable(store, root, row)) throw new FindException(409, "original-not-removable");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root!));
        var aside = (string)row["aside"]!;
        if (!aside.StartsWith(PlexExportWorker.AsideFolder + "/", StringComparison.Ordinal)) throw new FindException(409, "original-not-removable");
        try
        {
            if (File.Exists(PlexNames.Full(folder, aside)))
                OwnedFileDeletion.Delete(folder, new((string)row["root_volume"]!, (string)row["root_id"]!), aside, new((string)row["old_volume"]!, (string)row["old_file_id"]!));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { throw new FindException(409, "original-not-removable"); }
        store.Db.Execute("UPDATE plex_swaps SET aside=NULL WHERE recording_id=? AND kind='shrunk'", id);
        return Originals(store, root);
    }
}
