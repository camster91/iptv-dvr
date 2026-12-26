using System.Diagnostics;

namespace Dvr.Host;

// Plays a few places in every finished recording. A file that won't play is flagged, which also books the show again.
// The file itself is only read.
internal static class PlayTest
{
    private const int Places = 6, Seconds = 6, TriedOnce = 10, GiveUp = 30;

    // play_tested: 1 when settled, otherwise ten for every try that said nothing either way.
    internal static void Migrate(DvrStore store) => store.TryMigrate("ALTER TABLE recording_checks ADD COLUMN play_tested INTEGER NOT NULL DEFAULT 0");

    // One recording at a time, and never in the way of one being made.
    internal static async Task NextAsync(DvrStore store, ProcessSupervisor supervisor, IConfiguration config, long now, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(config["Dvr:FfmpegPath"]) || string.IsNullOrEmpty(config["Dvr:FfprobePath"])) return;
        var row = store.Db.Query("""
            SELECT r.id,r.published_path,r.published_volume,r.published_file_id,f.byte_length FROM recordings r
            JOIN recording_checks k ON k.recording_id=r.id AND k.play_tested<>1 AND k.play_tested<?
            JOIN finalization_outputs f ON f.recording_id=r.id AND f.state='published' AND f.byte_length>0 AND f.final_relative_path=r.published_path
            WHERE r.status IN ('complete','partial') AND r.has_media=1 AND r.deletion_state='none' AND r.finished_ms>? AND r.finished_ms<=?
              AND NOT EXISTS(SELECT 1 FROM stopped_recordings x WHERE x.recording_id=r.id)
            ORDER BY k.play_tested,r.finished_ms LIMIT 1
            """, GiveUp, now - 3 * 86_400_000L, QuietTime.Before(store, now)).SingleOrDefault();
        if (row is null) return;
        var id = (string)row["id"]!;
        bool? plays = null;
        try
        {
            var path = Path.GetFullPath(Path.Combine(store.MediaRoot, (string)row["published_path"]!));
            using var pinned = OwnedFileDeletion.OpenVerifiedRead(path, new((string)row["published_volume"]!, (string)row["published_file_id"]!), (long)row["byte_length"]!);
            plays = await PlaysAsync(supervisor, config, path, ct);
        }
        // Moved, replaced or on a drive that is away: that says nothing about whether it plays.
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        if (plays is null) store.Db.Execute("UPDATE recording_checks SET play_tested=play_tested+? WHERE recording_id=?", TriedOnce, id);
        else store.Db.Execute("UPDATE recording_checks SET play_tested=1,code=CASE WHEN ? THEN code ELSE COALESCE(code,?) END WHERE recording_id=?", plays.Value, ShowCheck.WontPlay, id);
    }

    // Null when the drive or the computer was too slow to tell.
    internal static async Task<bool?> PlaysAsync(ProcessSupervisor supervisor, IConfiguration config, string path, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        if (await MediaTool.Probe(supervisor, config, path, ct) is not { } media) return clock.Elapsed.TotalSeconds > 50 ? null : false;
        // A radio channel has no pictures to count.
        if (media.Picture is not { } picture) return media.Sound.Count > 0 ? null : false;
        if (media.Duration < 2) return false;
        // Files are often marked with twice their real rate, so half of an ordinary one is enough.
        var rate = Math.Min(picture.Rate > 0 ? picture.Rate : 25, 30) / 2;
        var bad = 0;
        for (var i = 0; i < Places; i++)
        {
            var from = media.Duration * (i + 0.5) / Places; var length = Math.Min(Seconds, media.Duration - from);
            clock.Restart();
            var pictures = await MediaTool.Pictures(supervisor, config, path, from, length, ct);
            if (pictures >= rate * length) continue;
            if (clock.Elapsed.TotalSeconds > 170) return null;
            // One bad place is a hiccup of the channel. Two of six is a show nobody can watch.
            if (++bad == 2) return false;
        }
        return true;
    }
}
