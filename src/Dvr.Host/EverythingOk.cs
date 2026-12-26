using System.Text.Json;

namespace Dvr.Host;

// State: "ok" (green), "look" (amber, nothing is lost yet), "bad" (red, costs recordings) or "off" (not in use).
internal sealed record OkLine(string Id, string Name, string State, string Text, string? Go = null);

// One answer to "is everything OK?": a line each for the parts a recording depends on. Only looks, never changes anything.
internal static class EverythingOk
{
    private const long Hour = 3_600_000, Day = 24 * Hour;
    internal enum Plex { Unused, FolderMissing, NoToken, Away, Refused, NoLibrary, Fine }

    internal static async Task<object> Read(DvrStore store, StorageGate storage, IConfiguration config, CancellationToken ct)
    {
        var lines = await Look(store, storage, config, ct); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new { state = Overall(lines), checkedMs = now, version = BeforeUpdate.Version, line = DailyLine.Compose(store, lines, now), lines };
    }

    internal static async Task<IReadOnlyList<OkLine>> Look(DvrStore store, StorageGate storage, IConfiguration config, CancellationToken ct)
    {
        var other = await LookAtOther(store, config, ct);
        var plex = await LookAtPlex(config, ct);
        // Someone with Jellyfin or Emby and no Plex token has no use for advice about Plex.
        if (other is not null && plex is Plex.NoToken) plex = Plex.Unused;
        var lines = Lines(store, storage, plex, DateTimeOffset.UtcNow).ToList();
        if (other is not null)
        {
            var at = lines.FindIndex(l => l.Id == "plex");
            if (plex is Plex.Unused) lines[at] = other; else lines.Insert(at + 1, other);
        }
        return lines;
    }

    internal static string Overall(IReadOnlyList<OkLine> lines) =>
        lines.Any(l => l.State == "bad") ? "bad" : lines.Any(l => l.State == "look") ? "look" : "ok";

    internal static IReadOnlyList<OkLine> Lines(DvrStore store, StorageGate storage, Plex plex, DateTimeOffset utc)
    {
        var now = utc.ToUnixTimeMilliseconds();
        return
        [
            Recorder(store),
            Guide(store, utc),
            Feeds(store, utc),
            Disk(store, storage, now),
            PlexLine(plex),
            Bookings(store, now),
            Recent(store, now),
            Settled("care", "The DVR's own records", NightlyCare.Warnings(store, utc), "The DVR's records are sound.", "/health"),
            OwnBackups.Folder(store) is null ? new("backup", "Backup", "off", "No backup folder is chosen, so there is no nightly backup and your settings are only on this computer.", "/settings")
                : Settled("backup", "Backup", OwnBackups.Warnings(store, utc), "Your settings and bookings are backed up every night.", "/settings")
        ];
    }

    // Problems already known elsewhere, in the same words. The worst one sets the colour.
    private static OkLine Settled(string id, string name, IEnumerable<HealthWarning> warnings, string fine, string? go)
    {
        var all = warnings.OrderByDescending(w => w.Urgent).ToArray();
        return all.Length == 0 ? new(id, name, "ok", fine) : new(id, name, all[0].Urgent ? "bad" : "look", string.Join(" ", all.Select(w => w.Text)), go);
    }

    private static OkLine Recorder(DvrStore store)
    {
        if (MediaTools.RecorderMissing) return new("recorder", "Recorder", "bad", "ffmpeg isn't on this computer, so nothing can be recorded. Install it and restart the DVR.");
        var active = store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state='recording'");
        return new("recorder", "Recorder", "ok", active == 0 ? "Ready for the next recording." : $"Recording {Some(active, "show")} right now.");
    }

    private static OkLine Guide(DvrStore store, DateTimeOffset utc)
    {
        const string name = "TV guide";
        var now = utc.ToUnixTimeMilliseconds();
        var sources = store.Db.Query("SELECT name,epg_ref,last_import_ms FROM sources WHERE enabled=1 AND playlist_ref IS NOT NULL ORDER BY name");
        if (sources.Count == 0) return new("guide", name, "bad", "No TV provider is connected yet.", "/settings");
        if (sources.FirstOrDefault(s => s["epg_ref"] is not null && s["last_import_ms"] is null) is { } empty)
            return new("guide", name, "bad", $"The {empty["name"]} TV guide hasn't loaded yet, so nothing can be booked from it.", "/settings");
        var problems = BackupGuides.Warnings(store, utc).ToList();
        var last = sources.Max(s => s["last_import_ms"] as long?);
        if (problems.Count == 0 && last is { } loaded && now - loaded > Day)
            problems.Add(new("guide-day-old", false, "The TV guide hasn't updated since yesterday. New shows may be missing."));
        var through = store.Db.Scalar<long?>("SELECT MIN(h.through_ms) FROM guide_health h JOIN sources s ON s.id=h.source_id WHERE s.enabled=1 AND s.playlist_ref IS NOT NULL");
        return Settled("guide", name, problems, through is { } until ? $"Up to date, with shows up to {Date(until)}." : "Up to date.", "/settings");
    }

    private static OkLine Feeds(DvrStore store, DateTimeOffset utc)
    {
        var now = utc.ToUnixTimeMilliseconds();
        var problems = ProviderWatch.Warnings(store, utc).Concat(BackupProvider.Warnings(store, utc)).ToList();
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sources WHERE enabled=1 AND playlist_ref IS NOT NULL)") == 0) return new("feeds", "Channels", "off", "There are no channels until a TV provider is connected.");
        // Channels the next two days depend on that didn't play last time, or failed their last test.
        var weak = store.Db.Query("""
            SELECT DISTINCT c.name FROM jobs j JOIN channels c ON c.id=j.channel_id LEFT JOIN feed_quality q ON q.channel_id=c.id
            WHERE j.state='scheduled' AND j.end_ms>? AND j.start_ms<? AND (
              (SELECT h.source_error IS NOT NULL AND h.playable_seconds<60 FROM feed_capture_samples h WHERE h.channel_id=c.id AND h.observed_ms>? ORDER BY h.observed_ms DESC LIMIT 1)=1
              OR q.outcome='bad' AND q.tested_ms>? AND NOT EXISTS(SELECT 1 FROM feed_capture_samples k WHERE k.channel_id=c.id AND k.observed_ms>q.tested_ms AND k.source_error IS NULL))
            ORDER BY c.name
            """, now, now + 2 * Day, now - 7 * Day, now - 7 * Day).Select(r => GuideMatch.DisplayName((string)r["name"]!)).ToArray();
        if (weak.Length > 0)
            problems.Add(new("weak-feeds", false, $"{Names(weak)} didn't play last time and {(weak.Length == 1 ? "has" : "have")} recordings booked in the next two days. The DVR tries another copy of a channel that fails."));
        return Settled("feeds", "Channels", problems, "Your provider is answering, and the channels you need next are fine.", "/channels");
    }

    private static OkLine Disk(DvrStore store, StorageGate storage, long now)
    {
        const string name = "Disk space";
        var status = storage.Check();
        if (status.Reason is "storage-policy-not-configured") return new("disk", name, "bad", "Choose how much space recordings may use before anything can be recorded.", "/settings");
        if (status.Reason is not (null or "dvr-quota-exceeded" or "free-space-reserve-reached"))
            return new("disk", name, "bad", "The recording folder can't be reached. Check that its drive is connected.", "/settings");
        var perHour = Math.Max(1, ScheduleOutlook.BytesPerHour(store, now));
        double Hours(long ahead) => (store.Db.Scalar<long?>("SELECT SUM(MIN(end_ms,?)-MAX(start_ms,?)) FROM jobs WHERE state IN ('scheduled','recording') AND end_ms>? AND start_ms<?", now + ahead, now, now, now + ahead) ?? 0) / (double)Hour;
        var room = status.AdditionalCapacityBytes / (double)perHour; var text = room < 1 ? "Room for less than an hour." : $"Room for about {Some((long)room, "more hour")}.";
        if (room < 1 || room < Hours(Day)) return new("disk", name, "bad", $"{text} That isn't enough for the next day. Delete some recordings or allow more space.", "/recordings");
        return room < Hours(7 * Day) ? new("disk", name, "look", $"{text} The next 7 days need about {Some((long)Math.Ceiling(Hours(7 * Day)), "hour")}.", "/recordings") : new("disk", name, "ok", text);
    }

    private static OkLine PlexLine(Plex plex)
    {
        var (state, text) = plex switch
        {
            Plex.Unused => ("off", "Recordings aren't copied to Plex."),
            Plex.FolderMissing => ("bad", "The library folder can't be found, so recordings aren't copied to Plex."),
            Plex.NoToken => ("look", "The DVR isn't signed in to Plex, so new recordings show up there late. Add the Plex token in Settings."),
            Plex.Away => ("bad", "Plex isn't answering. Check that it is running."),
            Plex.Refused => ("bad", "Plex refused the DVR. Enter the Plex token again in Settings."),
            Plex.NoLibrary => ("bad", "No Plex library uses the DVR's folder, so recordings don't show up. Add the folder to a library in Plex. If your shows are moved to another folder afterwards, enter that one in Settings."),
            _ => ("ok", "Plex is running and has the DVR's folder.")
        };
        return new("plex", "Plex", state, text, state is "ok" ? null : "/settings");
    }

    internal static async Task<OkLine?> LookAtOther(DvrStore store, IConfiguration config, CancellationToken ct)
    {
        if (MediaServer.Find(store.StateRoot, config) is not { } place) return null;
        const string name = "Jellyfin or Emby";
        if (config["Dvr:PlexExportRoot"] is not { Length: > 0 } folder) return new("media-server", name, "bad", "No library folder is chosen, so recordings aren't copied anywhere. Choose one in Settings.", "/settings");
        if (!Directory.Exists(folder)) return new("media-server", name, "bad", "The library folder can't be found, so recordings aren't copied there.", "/settings");
        using var client = MediaServer.Client();
        return await MediaServer.Check(client, place, ct) switch
        {
            MediaServer.State.Fine => new("media-server", name, "ok", "It is running, and is told about new recordings."),
            MediaServer.State.Refused => new("media-server", name, "bad", "It refused the DVR. Enter the API key again in Settings.", "/settings"),
            _ => new("media-server", name, "bad", "It isn't answering. Check that it is running.", "/settings")
        };
    }

    internal static async Task<Plex> LookAtPlex(IConfiguration config, CancellationToken ct)
    {
        if (config["Dvr:PlexExportRoot"] is not { Length: > 0 } folder) return Plex.Unused;
        if (!Directory.Exists(folder)) return Plex.FolderMissing;
        if (PlexServer.Root(config) is not { } root) return Plex.FolderMissing;
        if (PlexServer.Token(config) is not { } token) return Plex.NoToken;
        try
        {
            using var client = PlexServer.Client(config, TimeSpan.FromSeconds(5));
            return (await PlexServer.Libraries(client, root, token, ct)).Length == 0 ? Plex.NoLibrary : Plex.Fine;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) { return Plex.Refused; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return Plex.Away; }
    }

    private static OkLine Bookings(DvrStore store, long now)
    {
        const string name = "Bookings";
        var ahead = store.Db.Query("SELECT id,title,start_ms,end_ms FROM jobs WHERE state='scheduled' AND end_ms>? AND start_ms<? ORDER BY start_ms", now, now + 7 * Day)
            .Select(r => new OutlookJob((string)r["id"]!, (string)r["title"]!, (long)r["start_ms"]!, (long)r["end_ms"]!)).ToArray();
        // A rule stops when the password it was made under is changed, until it is switched on again.
        var stopped = store.Db.Query("SELECT w.title FROM series_subscriptions w JOIN users u ON u.id=w.owner_id WHERE w.mode='auto' AND w.owner_version<>u.auth_version ORDER BY w.title").Select(r => (string)r["title"]!).ToArray();
        if (stopped.Length > 0) return new("bookings", name, "bad", $"{Names(stopped)} stopped recording when your password changed. Switch {(stopped.Length == 1 ? "it" : "them")} on again.", "/upcoming");
        var over = ScheduleOutlook.Clashes(ahead, IngestPolicy.Max).Where(c => c.Level == "over").ToArray();
        if (over.Length > 0) return new("bookings", name, "bad", $"Too much is on at once on {Date(over[0].StartMs)}: {Names(over[0].Jobs.Select(j => j.Title).Distinct().ToArray())}. The DVR records {IngestPolicy.Max} at a time.", "/upcoming");
        var refused = store.Db.Query("SELECT DISTINCT title FROM jobs WHERE state='conflict' AND end_ms>? ORDER BY title", now).Select(r => (string)r["title"]!).ToArray();
        if (refused.Length > 0) return new("bookings", name, "bad", $"{Names(refused)} couldn't be booked because other recordings are on at the same time.", "/upcoming");
        var text = ahead.Length == 0 ? "Nothing is booked for the next 7 days." : $"{Some(ahead.Length, "recording")} booked for the next 7 days.";
        var idle = store.Db.Query("SELECT w.title FROM series_subscriptions w WHERE w.mode='auto' AND NOT EXISTS(SELECT 1 FROM jobs j WHERE j.state IN ('scheduled','recording') AND dvr_fold(j.title)=w.title_fold) ORDER BY w.title")
            .Select(r => (string)r["title"]!).ToArray();
        var rules = store.Db.Scalar<long>("SELECT COUNT(*) FROM series_subscriptions WHERE mode='auto'");
        // One quiet show is normal. All of them at once is not.
        if (rules > 2 && idle.Length == rules) return new("bookings", name, "bad", $"None of the {rules} shows you record has anything booked. Check the TV guide.", "/upcoming");
        return new("bookings", name, "ok", text + (idle.Length > 0 ? $" No new episodes found for {Names(idle)}." : ""), idle.Length > 0 ? "/upcoming" : null);
    }

    private static OkLine Recent(DvrStore store, long now)
    {
        const string name = "Last 24 hours";
        var ended = store.Db.Query("""
            SELECT j.title,j.state,COALESCE(r.gap_count,0)>0 AS gaps,j.reason IS NOT 'adjacent-recording-segment-playback' OR r.coverage_uncertain=1 AS short
            FROM jobs j LEFT JOIN recordings r ON r.id=j.recording_id
            WHERE j.end_ms>? AND j.end_ms<=? AND j.state IN ('complete','partial','failed','missed','blocked') ORDER BY j.end_ms DESC
            """, now - Day, now);
        var lost = ended.Where(r => r["state"] is not ("complete" or "partial")).Select(r => (string)r["title"]!).ToArray();
        // Waiting to be joined into one file is no fault. Neither is a missing start a dropped feed.
        var gaps = ended.Count(r => r["state"] is "partial" && r["gaps"] is 1L); var cut = ended.Count(r => r["state"] is "partial" && r["gaps"] is not 1L && r["short"] is 1L); var saved = ended.Count - lost.Length;
        if (lost.Length > 0) return new("recent", name, saved == 0 ? "bad" : "look", $"{Names(lost.Distinct().ToArray())} didn't record. {Some(saved, "other")} did.", "/recordings");
        return ended.Count == 0 ? new("recent", name, "ok", "Nothing was due to record.")
            : new("recent", name, "ok", $"{Some(saved, "recording")} saved" + (gaps > 0 ? $", {gaps} with gaps" : "") + (cut > 0 ? $", {cut} incomplete." : "."), gaps + cut > 0 ? "/recordings" : null);
    }

    private static string Some(long n, string one) => $"{n} {one}{(n == 1 ? "" : "s")}";
    private static string Names(string[] names) => names.Length switch
    {
        0 => "", 1 => names[0], 2 => $"{names[0]} and {names[1]}", 3 => $"{names[0]}, {names[1]} and {names[2]}", _ => $"{names[0]}, {names[1]}, {names[2]} and {names.Length - 3} more"
    };
    private static string Date(long ms) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ms), HomeTime.Zone).ToString("dddd, MMMM d", System.Globalization.CultureInfo.InvariantCulture);
}
