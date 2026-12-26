using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Dvr.Host;

internal sealed class CommercialRemovalWorker(DvrStore store, StorageGate storage, ProcessSupervisor supervisor,
    IConfiguration config, ILogger<CommercialRemovalWorker> logger) : BackgroundService
{
    internal const string Suffix = " (Commercials removed).mkv", MarkedSuffix = " (Ad breaks marked).mkv";
    internal static bool IsCopy(string name) => name.EndsWith(Suffix, StringComparison.Ordinal) || name.EndsWith(MarkedSuffix, StringComparison.Ordinal);
    private const int AttemptVersion = 7; // v7: doubtful cuts become chapters; retries earlier failures once
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private sealed class CommercialStorageUnavailableException : Exception { }
    private readonly HashSet<string> unlearnable = [], unplayable = [];
    // Plays a few places in a copy before it may stand in for the full recording.
    internal Func<string, CancellationToken, Task<bool?>> Plays { get; set; } = (path, ct) => PlayTest.PlaysAsync(supervisor, config, path, ct);

    internal static string? DetectorPath(IConfiguration config)
    {
        var detector = config["Dvr:ComskipPath"];
        if (detector == "bundled") detector = MediaTools.Resolve("comskip", detector);
        return detector is not null && Path.IsPathFullyQualified(detector) && File.Exists(detector) ? detector : null;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config["Dvr:ComskipPath"])) return;
        if (DetectorPath(config) is not { } detector)
        {
            logger.LogWarning("Commercial removal is unavailable because the Comskip executable was not found.");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(ct))
        {
            using var admission = store.Activity.TryEnter(out _);
            if (admission is null) continue;
            try { await ProcessNextAsync(detector, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (ProcessOwnershipUncertainException)
            {
                logger.LogError("Commercial removal stopped because its worker could not be safely closed.");
                return;
            }
            catch (Exception ex) { logger.LogWarning("Commercial removal could not process the queue ({Type}).", ex.GetType().Name); }
        }
    }

    internal async Task ProcessNextAsync(string detector, CancellationToken ct)
    {
        if (storage.ConfigurationIssue() is not null) return;
        foreach (var interrupted in store.Db.Query("SELECT * FROM commercial_exports WHERE state='writing'"))
        {
            try { Recover(interrupted); }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
            {
                // The half-made copy isn't the file we wrote. Leave it alone and carry on with the full recording,
                // rather than hold up every later recording.
                logger.LogWarning("An unfinished ad-free copy was left alone ({Type}).", ex.GetType().Name);
                store.Db.Execute("UPDATE commercial_exports SET state='failed',staging_path=NULL WHERE recording_id=? AND state='writing'", interrupted["recording_id"]);
            }
        }

        var clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var capacity = storage.Check().AdditionalCapacityBytes;
        var row = store.Db.Query("""
            SELECT r.id,r.title,r.status,r.published_path,r.published_volume,r.published_file_id,f.byte_length,e.state AS export_state
            FROM recordings r JOIN finalization_outputs f ON f.recording_id=r.id AND f.state='published' AND f.byte_length>0
            LEFT JOIN commercial_exports e ON e.recording_id=r.id
            WHERE r.status IN ('complete','partial') AND r.deletion_state='none' AND r.has_media=1
              AND r.published_path=f.final_relative_path AND r.published_volume=f.file_volume
              AND r.published_file_id=f.file_id
              AND (e.recording_id IS NULL OR e.state='waiting-storage'
                   OR (e.state='failed' AND e.attempt_version < ?))
              AND COALESCE(r.finished_ms,0)<=?
            ORDER BY CASE WHEN f.byte_length <= ? THEN 0
                          WHEN e.recording_id IS NULL THEN 1 ELSE 2 END,
                     r.finished_ms,r.id LIMIT 1
            """, AttemptVersion, QuietTime.Before(store, clock), capacity).SingleOrDefault();
        if (row is null) { if (!await PlayEarlierCopyAsync(ct)) await LearnFromEarlierCutAsync(ct); return; }

        var id = (string)row["id"]!;
        var sourceRelative = (string)row["published_path"]!;
        if ((long)row["byte_length"]! > capacity)
        {
            if (row["export_state"] is not "waiting-storage") RecordResult(id, "waiting-storage");
            return;
        }
        var scratch = Path.Combine(store.StateRoot, "commercial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var source = MediaPath(sourceRelative);
            using var sourcePin = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (sourcePin.Length != (long)row["byte_length"]! ||
                OwnedFileDeletion.ReadFile(source) != new FileIdentity((string)row["published_volume"]!, (string)row["published_file_id"]!))
                throw new InvalidDataException("commercial-source-changed");

            var media = await Probe(source, scratch, ct);
            var partial = row["status"] is "partial";
            var ini = Path.Combine(scratch, "comskip.ini");
            var settings = Path.Combine(Path.GetDirectoryName(detector)!, "comskip.ini");
            if (!File.Exists(settings)) settings = Path.Combine(AppContext.BaseDirectory, "comskip.ini");
            var defaults = File.Exists(settings) ? await File.ReadAllLinesAsync(settings, ct) : [];
            var overrides = new[] { "output_edl=1", "edl_skip_field=0", "live_tv=0", "verbose=0", "output_debugwindow=0",
                "output_framearray=1" };
            var keys = overrides.Select(line => line.Split('=')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            keys.Add("global_threshold");
            var title = (string)row["title"]!;
            var channel = CommercialTuning.Captured(store, id);
            var setting = CommercialTuning.For(store, id, title, channel);
            Task Settings() => File.WriteAllLinesAsync(ini, defaults.Where(line => !keys.Contains(line.Split('=', 2)[0].Trim()))
                .Concat(overrides).Append(CommercialTuning.Threshold(defaults, setting)), ct);
            await Settings();
            var edl = Path.Combine(scratch, "analysis.edl");
            var logoKey = $"{channel}|{media.Width}x{media.Height}";
            var savedLogo = ChannelLogos.Take(store, logoKey);
            var report = Path.Combine(scratch, "analysis.csv");
            // From the report of the first look, so this takes a second instead of minutes. A way that fails is left out.
            async Task<List<(double Start, double End)>> LookAgain(CommercialWays.Way way)
            {
                var name = "way-" + way.Name;
                var settingsFile = Path.Combine(scratch, name + ".ini");
                await File.WriteAllLinesAsync(settingsFile, CommercialWays.Settings(await File.ReadAllLinesAsync(ini, ct), way), ct);
                var found = Path.Combine(scratch, name + ".edl");
                File.Delete(found);
                try
                {
                    var run = await Run(detector, ["--quiet", "--ini=" + settingsFile, "--output=" + scratch, "--output-filename=" + name, report], scratch, TimeSpan.FromMinutes(2), ct,
                        detectorRun: true, detectorOutput: name);
                    return run.Code is 0 or 1 && File.Exists(found) && new FileInfo(found).Length <= 32_768 ? ReadKeepRanges(await File.ReadAllLinesAsync(found, ct), media.Duration, anyLength: true) : [];
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException) { return []; }
            }
            async Task Detect(string? logo)
            {
                var args = new List<string> { "--quiet", "--threads=2", "--ini=" + ini, "--output=" + scratch, "--output-filename=analysis" };
                if (logo is not null)
                {
                    var file = Path.Combine(scratch, "channel.logo.txt");
                    await File.WriteAllTextAsync(file, logo, ct);
                    args.Add("--logo=" + file);
                }
                args.Add(source);
                var detection = await Run(detector, args, scratch, TimeSpan.FromHours(2), ct, detectorRun: true);
                // Comskip returns 0 for no commercials and 1 for detected commercials.
                if (detection.Code is not (0 or 1) || !File.Exists(edl) || new FileInfo(edl).Length > 32_768)
                    throw new InvalidDataException("commercial-detection-failed");
            }
            await Detect(savedLogo);
            var logo = LogoTrack.Read(Path.Combine(scratch, "analysis.csv"));
            if (savedLogo is not null && logo is not null && logo.Share(0, media.Duration) < 0.1)
            {
                // The saved logo is no longer on screen, so this pass was blind. Look again without it.
                ChannelLogos.Forget(store, logoKey);
                savedLogo = null;
                foreach (var stale in Directory.GetFiles(scratch, "analysis.*")) File.Delete(stale);
                await Detect(null);
                logo = LogoTrack.Read(Path.Combine(scratch, "analysis.csv"));
            }
            var sealedSeconds = store.Db.Scalar<double>("SELECT COALESCE(SUM(duration_seconds),0.0) FROM recording_segments WHERE recording_id=?", id);
            var repairClock = sealedSeconds > 0 && media.Duration > sealedSeconds + Math.Max(10, sealedSeconds * 0.1);
            // A severely inflated source clock cannot be repaired by counting audio and video independently.
            // Leave the original available to Plex rather than publishing a potentially desynced cut.
            if (repairClock) throw new InvalidDataException("commercial-source-clock-unreliable");
            var floor = Floor(id, media.Duration);
            var sound = media.AudioTracks > 0 ? await Sound(source, scratch, ct) : [];
            var expected = CommercialHistory.Expected(store, id, title, media.Duration);
            var adverts = KnownAdverts.Find(store, sound);
            var Doubt = CommercialTuning.Doubt(store, id, title, channel, media.Duration, floor);
            List<(double Start, double End)> keep;
            CommercialLearning.Votes votes, others;
            var order = CommercialWays.Order(store, channel);
            Dictionary<string, List<(double Start, double End)>> ways;
            while (true)
            {
                var usual = ReadKeepRanges(await File.ReadAllLinesAsync(edl, ct), media.Duration, anyLength: true);
                ways = new() { [CommercialWays.Usual] = usual };
                if (File.Exists(report))
                    foreach (var way in CommercialWays.Extra)
                        if (await LookAgain(way) is { Count: > 0 } found) ways[way.Name] = CommercialWays.KeepEnds(found, usual.Count == 0 ? [(0, media.Duration)] : usual);
                keep = ways[order.First(ways.ContainsKey)];
                others = CommercialLearning.Count(sound, keep, CommercialHistory.Others(store, id));
                votes = CommercialLearning.WithAdverts(others, adverts);
                // The channel's best way first. When its result looks wrong, another one may still be right.
                var results = order.Where(ways.ContainsKey).Select(way => CommercialLearning.Improve(ways[way].Count == 0 ? [(0, media.Duration)] : ways[way], media.Duration, floor, votes, expected, logo)).ToList();
                keep = results.Find(result => Doubt(result) is null) ?? results[0];
                // Too little left to be the whole show. Look once more, only for what is certainly an advert; if that
                // takes too much as well, nothing is cut and the breaks are only marked.
                if (setting == AdSetting.Gentle || Doubt(keep) != CommercialLearning.TooMuch) break;
                setting = AdSetting.Gentle;
                await Settings();
                foreach (var stale in Directory.GetFiles(scratch, "analysis.*")) File.Delete(stale);
                await Detect(savedLogo);
                logo = LogoTrack.Read(Path.Combine(scratch, "analysis.csv"));
            }
            if (CommercialLearning.Length(keep) > media.Duration - 1)
            {
                CommercialTuning.Save(store, id, title, CommercialTuning.NoBreaks, 1, setting, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), channel);
                RecordResult(id, "no-cuts");
                return;
            }
            if (!storage.Check(sourcePin.Length).Allowed) throw new CommercialStorageUnavailableException();

            // Marked instead of cut: everything stays, and the player can jump from part to part.
            // Too few ads found can still come right in the second look below, so that is decided after it.
            var doubt = Doubt(keep);
            var mark = Helpers.On(store, Helpers.Chapters) || doubt == CommercialLearning.TooMuch;
            var relative = sourceRelative[..^4] + (mark ? MarkedSuffix : Suffix);
            var destination = MediaPath(relative);
            if (File.Exists(destination) || File.Exists(MediaPath(sourceRelative[..^4] + MarkedSuffix))) { RecordResult(id, "destination-exists"); return; }
            var stagingRelative = "Other/.commercial-" + Guid.NewGuid().ToString("N") + ".mkv";
            var staging = MediaPath(stagingRelative);
            using (new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            var identity = OwnedFileDeletion.ReadFile(staging);
            store.Db.Execute("""
                INSERT INTO commercial_exports(recording_id,state,relative_path,staging_path,file_volume,file_id,attempt_version,marked)
                VALUES(?,'writing',?,?,?,?,?,?)
                ON CONFLICT(recording_id) DO UPDATE SET state=excluded.state, relative_path=excluded.relative_path,
                    staging_path=excluded.staging_path, file_volume=excluded.file_volume, file_id=excluded.file_id,
                    attempt_version=excluded.attempt_version, marked=excluded.marked
                WHERE commercial_exports.state='waiting-storage' OR
                    (commercial_exports.state='failed' AND commercial_exports.attempt_version < excluded.attempt_version)
                """, id, relative, stagingRelative, identity.Volume, identity.FileId, AttemptVersion, mark);
            var normalization = partial ? NormalizeVideo(media.Width & ~1, media.Height & ~1) : "";
            async Task<((double Duration, int AudioTracks, int Width, int Height) Output, long Length)> Encode(
                IReadOnlyList<(double Start, double End)> ranges)
            {
                var filter = Path.Combine(scratch, "cuts.txt");
                await File.WriteAllTextAsync(filter, BuildFilter(ranges, media.AudioTracks, normalization), ct);
                var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe" };
                // A partial capture can contain a damaged packet at a provider interruption.
                // Keep the duration and track-count checks before publishing the cut copy.
                // Live IPTV streams routinely carry a few corrupt macroblocks even in complete captures;
                // -xerror aborted the whole cut on one bad frame. Tolerate up to 1% decode errors for both.
                args.AddRange(["-max_error_rate", "0.01", "-fflags", "+discardcorrupt"]);
                if (partial) args.AddRange(["-reinit_filter:v", "0"]);
                args.AddRange(["-threads", "2", "-i", source, "-filter_complex_threads", "2", "-filter_complex_script", filter, "-map", "[v]"]);
                for (var index = 0; index < media.AudioTracks; index++) args.AddRange(["-map", $"[a{index}]"]);
                args.AddRange(["-map_metadata", "-1", "-map_chapters", "-1", "-c:v", "libx264", "-threads:v", "2", "-preset", "veryfast",
                    "-crf", "20", "-c:a", "aac", "-y", staging]);
                if ((await Run(config["Dvr:FfmpegPath"]!, args, scratch, TimeSpan.FromHours(4), ct, guardStorage: true)).Code != 0)
                    throw new InvalidDataException("commercial-encode-failed");
                var probed = await Probe(staging, scratch, ct);
                var size = new FileInfo(staging).Length;
                if (probed.AudioTracks != media.AudioTracks || size == 0 || OwnedFileDeletion.ReadFile(staging) != identity
                    || Math.Abs(probed.Duration - ranges.Sum(range => range.End - range.Start)) > 2)
                    throw new InvalidDataException("commercial-output-invalid");
                return (probed, size);
            }
            async Task<((double Duration, int AudioTracks, int Width, int Height) Output, long Length)> Mark()
            {
                var chapters = Path.Combine(scratch, "chapters.txt");
                await File.WriteAllTextAsync(chapters, Chapters(keep, media.Duration), ct);
                if ((await Run(config["Dvr:FfmpegPath"]!, ["-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe", "-i", source,
                    "-f", "ffmetadata", "-i", chapters, "-map", "0", "-map_metadata", "0", "-map_chapters", "1", "-c", "copy", "-f", "matroska", "-y", staging],
                    scratch, TimeSpan.FromHours(1), ct, guardStorage: true)).Code != 0) throw new InvalidDataException("commercial-encode-failed");
                var probed = await Probe(staging, scratch, ct);
                var size = new FileInfo(staging).Length;
                if (probed.AudioTracks != media.AudioTracks || size == 0 || OwnedFileDeletion.ReadFile(staging) != identity || Math.Abs(probed.Duration - media.Duration) > 2)
                    throw new InvalidDataException("commercial-output-invalid");
                return (probed, size);
            }
            var (output, length) = mark ? await Mark() : await Encode(keep);
            // Channels with dense local ad breaks defeat a single detection pass:
            // the first cut removes only a little. Re-detect on the cut copy and, if that finds more,
            // map those breaks back onto the source and encode once more from the original.
            // Once the show's usual length is known that decides; until then, re-detect while more than ~72% survives.
            for (var pass = 0; !mark && pass < 2 && (expected is { } usual ? CommercialLearning.KeepsTooMuch(keep, usual)
                : CommercialLearning.Length(keep) > media.Duration * CommercialTuning.UsualKeptFraction); pass++)
            {
                var refined = await DetectSecondPass(detector, ini, scratch, staging, output.Duration, ct, "analysis" + (pass + 2));
                if (refined.Count > 0)
                {
                    var composed = CommercialLearning.AcceptRefinement(keep, ComposeKeepRanges(keep, refined), floor, votes, expected);
                    if (CommercialLearning.Length(composed) < CommercialLearning.Length(keep) - 1)
                    {
                        keep = composed;
                        (output, length) = await Encode(keep);
                        continue;
                    }
                }
                break;
            }
            doubt = Doubt(keep);
            if (doubt is not null && !mark)
            {
                mark = true;
                relative = sourceRelative[..^4] + MarkedSuffix;
                destination = MediaPath(relative);
                store.Db.Execute("UPDATE commercial_exports SET relative_path=?,marked=1 WHERE recording_id=? AND state='writing'", relative, id);
                (output, length) = await Mark();
            }
            // The full recording stays in use until this copy has really been played. A slow moment gets a second look.
            if ((await Plays(staging, ct) ?? await Plays(staging, ct)) != true) throw new InvalidDataException("commercial-copy-wont-play");
            if (!storage.Check().Allowed) throw new CommercialStorageUnavailableException();
            store.Db.Execute("UPDATE commercial_exports SET byte_length=?,play_tested=1,doubt=? WHERE recording_id=?", length, doubt, id);
            var published = store.Db.Transaction(() =>
            {
                if (store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings WHERE id=? AND deletion_state='none' AND published_path=?", id, sourceRelative) != 1)
                    return false;
                File.Move(staging, destination, overwrite: false);
                store.Db.Execute("UPDATE commercial_exports SET state='published',staging_path=NULL WHERE recording_id=?", id);
                return true;
            });
            if (!published) { FinishFailed(id, "source-removed"); return; }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            CommercialTuning.Save(store, id, title, doubt == CommercialLearning.TooMuch ? CommercialTuning.TooShort : CommercialTuning.Cut,
                doubt == CommercialLearning.TooMuch ? 0 : CommercialLearning.Length(keep) / media.Duration, setting, now, channel);
            // What may be wrong mustn't teach the next cut.
            if (doubt is not null) return;
            CommercialWays.Learn(store, channel, ways, keep, CommercialLearning.RepeatedAds(votes, CommercialLearning.OtherRecordingsNeeded), media.Duration, now);
            KnownAdverts.Learn(store, sound, keep, others, adverts, now);
            if (sound.Length > 0) CommercialHistory.Save(store, id, (string)row["title"]!, media.Duration, floor, keep, sound, now);
            var foundLogo = Path.Combine(scratch, "analysis.logo.txt");
            if (logo is not null) ChannelLogos.Learn(store, logoKey, File.Exists(foundLogo) ? await File.ReadAllTextAsync(foundLogo, ct) : null,
                logo.Reliability(keep), savedLogo is not null, now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ProcessOwnershipUncertainException) { throw; }
        catch (CommercialStorageUnavailableException)
        {
            FinishFailed(id, "waiting-storage");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
        {
            FinishFailed(id, "failed");
            logger.LogWarning("Commercial removal failed for recording {RecordingId} ({Type}: {Reason}).", id, ex.GetType().Name,
                ex is InvalidDataException && ex.Message.StartsWith("commercial-", StringComparison.Ordinal) ? ex.Message : "-");
        }
        finally
        {
            TidyFolder.Remove(scratch);
        }
    }

    // Padding around the programme is not part of the show, so it does not count towards the 60%.
    private double Floor(string id, double duration)
    {
        var listed = store.Db.Scalar<double>("""
            SELECT (p.end_ms-p.start_ms)/1000.0 FROM jobs j JOIN programmes p ON p.id=j.programme_id WHERE j.recording_id=?
            """, id);
        return CommercialLearning.MinimumKeptFraction * (listed >= 300 ? Math.Min(listed, duration) : duration);
    }

    // Sound on the picture's clock: capture gaps are filled with silence, exactly as the cut copy is encoded.
    private async Task<uint[]> Sound(string path, string scratch, CancellationToken ct)
    {
        var pcm = Path.Combine(scratch, "sound.pcm");
        if ((await Run(config["Dvr:FfmpegPath"]!, ["-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe",
            "-threads", "1", "-i", path, "-map", "0:a:0", "-vn", "-af", $"aresample=async=1:first_pts=0,aresample={AudioFingerprint.SampleRate}",
            "-ac", "1", "-f", "s16le", "-y", pcm], scratch, TimeSpan.FromMinutes(30), ct)).Code != 0 || !File.Exists(pcm)) return [];
        // Longer than eight hours is not worth the memory.
        if (new FileInfo(pcm).Length > 8L * 3600 * AudioFingerprint.SampleRate * 2) return [];
        var bytes = await File.ReadAllBytesAsync(pcm, ct);
        File.Delete(pcm);
        return AudioFingerprint.Compute(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(bytes));
    }

    // Copies made before they were played first. Until one has passed it doesn't replace anything.
    private async Task<bool> PlayEarlierCopyAsync(CancellationToken ct)
    {
        if (!QuietTime.Now(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) return false;
        var row = store.Db.Query("""
            SELECT e.recording_id,e.relative_path,e.file_volume,e.file_id,e.byte_length FROM commercial_exports e JOIN recordings r ON r.id=e.recording_id
            WHERE e.state='published' AND e.play_tested=0 AND e.byte_length>0 AND r.deletion_state='none' ORDER BY r.finished_ms DESC
            """).FirstOrDefault(row => !unplayable.Contains((string)row["recording_id"]!));
        if (row is null) return false;
        var id = (string)row["recording_id"]!;
        // Asked once per run when the answer is unclear: the file is away, or the drive too slow.
        unplayable.Add(id);
        try
        {
            var path = MediaPath((string)row["relative_path"]!);
            using var pinned = OwnedFileDeletion.OpenVerifiedRead(path, new((string)row["file_volume"]!, (string)row["file_id"]!), (long)row["byte_length"]!);
            if (await Plays(path, ct) is not { } plays) return true;
            store.Db.Execute("UPDATE commercial_exports SET play_tested=? WHERE recording_id=? AND state='published'", plays ? 1 : -1, id);
            if (!plays) logger.LogWarning("An ad-free copy won't play, so the full recording {RecordingId} is kept in its place.", id);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            logger.LogInformation("An ad-free copy could not be checked ({Type}).", ex.GetType().Name);
        }
        return true;
    }

    // With nothing to cut, learn from one cut copy made before this feature. Only reads; no recording changes.
    private async Task LearnFromEarlierCutAsync(CancellationToken ct)
    {
        // Reads two whole files from the recording disk, so never while something is being recorded.
        if (!QuietTime.Now(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) return;
        if (store.Db.Scalar<long>("SELECT COUNT(*) FROM commercial_history") >= CommercialHistory.Remembered) return;
        var row = store.Db.Query("""
            SELECT r.id,r.title,r.published_path,r.published_volume,r.published_file_id,r.finished_ms,e.relative_path,e.file_volume,e.file_id
            FROM commercial_exports e JOIN recordings r ON r.id=e.recording_id
            WHERE e.state='published' AND e.marked=0 AND r.deletion_state='none' AND r.has_media=1 AND r.published_path IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM commercial_history h WHERE h.recording_id=r.id)
            ORDER BY r.finished_ms DESC
            """).FirstOrDefault(row => !unlearnable.Contains((string)row["id"]!));
        if (row is null) return;
        var id = (string)row["id"]!;
        // Tried once per run, whatever happens next.
        unlearnable.Add(id);
        var scratch = Path.Combine(store.StateRoot, "commercial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            string source = MediaPath((string)row["published_path"]!), cut = MediaPath((string)row["relative_path"]!);
            if (!File.Exists(source) || !File.Exists(cut)
                || OwnedFileDeletion.ReadFile(source) != new FileIdentity((string)row["published_volume"]!, (string)row["published_file_id"]!)
                || OwnedFileDeletion.ReadFile(cut) != new FileIdentity((string)row["file_volume"]!, (string)row["file_id"]!)) return;
            var media = await Probe(source, scratch, ct);
            if (media.AudioTracks == 0) return;
            var cutLength = (await Probe(cut, scratch, ct)).Duration;
            var sound = await Sound(source, scratch, ct);
            var keep = CommercialLearning.RecoverKeep(await Sound(cut, scratch, ct), sound);
            // Only trust it when the pieces found add up to the copy's own length.
            if (Math.Abs(CommercialLearning.Length(keep) - cutLength) > Math.Max(15, cutLength * 0.02)) return;
            CommercialHistory.Save(store, id, (string)row["title"]!, media.Duration, Floor(id, media.Duration), keep, sound,
                row["finished_ms"] as long? ?? 0);
            CommercialTuning.Save(store, id, (string)row["title"]!, CommercialTuning.Cut, CommercialLearning.Length(keep) / media.Duration, AdSetting.Normal, row["finished_ms"] as long? ?? 0, CommercialTuning.Captured(store, id));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            logger.LogInformation("An earlier cut could not be learned from ({Type}).", ex.GetType().Name);
        }
        finally { TidyFolder.Remove(scratch); }
    }

    // The parts of the show and the breaks between them, in ffmpeg's own notation.
    internal static string Chapters(IReadOnlyList<(double Start, double End)> keep, double duration)
    {
        var text = new System.Text.StringBuilder(";FFMETADATA1\n");
        int parts = 0, breaks = 0; var at = 0.0;
        void Add(double start, double end, string title) => text.Append(Invariant, $"[CHAPTER]\nTIMEBASE=1/1000\nSTART={start * 1000:0}\nEND={end * 1000:0}\ntitle={title}\n");
        foreach (var (start, end) in keep)
        {
            // A gap too short to be an advert belongs to the show.
            if (start - at >= 1) Add(at, start, $"Ad break {++breaks}"); else if (start > at) { Add(at, end, $"Part {++parts}"); at = end; continue; }
            Add(start, end, $"Part {++parts}"); at = end;
        }
        if (duration - at >= 1) Add(at, duration, $"Ad break {++breaks}");
        return text.ToString();
    }

    private void FinishFailed(string id, string result)
    {
        var row = store.Db.Query("SELECT * FROM commercial_exports WHERE recording_id=? AND state='writing'", id).SingleOrDefault();
        if (row is not null && Recover(row)) return;
        RecordResult(id, result);
    }

    private bool Recover(IReadOnlyDictionary<string, object?> row)
    {
        var id = (string)row["recording_id"]!;
        var stagingRelative = (string)row["staging_path"]!;
        var staging = MediaPath(stagingRelative);
        var destination = MediaPath((string)row["relative_path"]!);
        var identity = new FileIdentity((string)row["file_volume"]!, (string)row["file_id"]!);
        if (!File.Exists(staging) && File.Exists(destination) && row["byte_length"] is long size && size > 0
            && OwnedFileDeletion.ReadFile(destination) == identity && new FileInfo(destination).Length == size)
        {
            store.Db.Execute("UPDATE commercial_exports SET state='published',staging_path=NULL WHERE recording_id=?", id);
            return true;
        }
        if (File.Exists(staging))
        {
            var root = store.Db.Query("SELECT root_volume,root_file_id FROM settings WHERE id=1").Single();
            OwnedFileDeletion.Delete(store.MediaRoot, new((string)root["root_volume"]!, (string)root["root_file_id"]!), stagingRelative, identity);
        }
        store.Db.Execute("DELETE FROM commercial_exports WHERE recording_id=? AND state='writing'", id);
        return false;
    }

    private void RecordResult(string id, string state) => store.Db.Execute("""
        INSERT INTO commercial_exports(recording_id,state,attempt_version) VALUES(?,?,?)
        ON CONFLICT(recording_id) DO UPDATE SET state=excluded.state, attempt_version=excluded.attempt_version
        WHERE commercial_exports.state='waiting-storage' OR
            (commercial_exports.state='failed' AND commercial_exports.attempt_version < excluded.attempt_version)
        """, id, state, AttemptVersion);

    private string MediaPath(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length != 2 || parts[0] != "Other" || parts[1].Length == 0 || parts[1].IndexOfAny(FileNames.Forbidden) >= 0
            || !parts[1].EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("commercial-path-invalid");
        var directory = Path.Combine(store.MediaRoot, "Other");
        _ = OwnedFileDeletion.ReadDirectory(directory);
        var file = Path.Combine(directory, parts[1]);
        if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("commercial-path-reparse-point");
        return file;
    }

    private async Task<(double Duration, int AudioTracks, int Width, int Height)> Probe(string path, string scratch, CancellationToken ct)
    {
        var result = await Run(config["Dvr:FfprobePath"]!, ["-v", "error", "-protocol_whitelist", "file,pipe", "-show_entries",
            "format=duration:stream=codec_type,width,height", "-of", "json", path], scratch, TimeSpan.FromSeconds(30), ct, captureOutput: true);
        if (result.Code != 0) throw new InvalidDataException("commercial-probe-failed");
        using var json = JsonDocument.Parse(result.Output);
        if (!json.RootElement.TryGetProperty("format", out var format) || !format.TryGetProperty("duration", out var durationText)
            || !double.TryParse(durationText.GetString(), NumberStyles.Float, Invariant, out var duration) || !double.IsFinite(duration) || duration <= 0
            || !json.RootElement.TryGetProperty("streams", out var streams)) throw new InvalidDataException("commercial-media-invalid");
        var tracks = streams.EnumerateArray().ToArray();
        var videos = tracks.Where(track => track.GetProperty("codec_type").GetString() == "video").ToArray();
        var audioTracks = tracks.Count(track => track.GetProperty("codec_type").GetString() == "audio");
        if (videos.Length != 1 || audioTracks > 8)
            throw new InvalidDataException("commercial-tracks-unsupported");
        if (!videos[0].TryGetProperty("width", out var w) || !w.TryGetInt32(out var width) || width < 2 ||
            !videos[0].TryGetProperty("height", out var h) || !h.TryGetInt32(out var height) || height < 2)
            throw new InvalidDataException("commercial-video-size-unavailable");
        return (duration, audioTracks, width, height);
    }

    private async Task<(int Code, string Output)> Run(string exe, IEnumerable<string> args, string scratch, TimeSpan timeout,
        CancellationToken ct, bool captureOutput = false, bool guardStorage = false, bool detectorRun = false, string detectorOutput = "analysis")
    {
        var start = new ProcessStartInfo(Path.GetFullPath(exe)) { WorkingDirectory = scratch, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = supervisor.Start(start, "commercial-export");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        Task stdout = captureOutput ? process.StandardOutput.ReadToEndAsync() : process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var completedReview = false;
        try
        {
            if (detectorRun)
            {
                var report = Path.Combine(scratch, detectorOutput + ".txt");
                var edl = Path.Combine(scratch, detectorOutput + ".edl");
                while (!process.HasExited)
                {
                    await Task.Delay(1000, deadline.Token);
                    process.Refresh();
                    if (process.HasExited || process.MainWindowTitle != "Comskip - " + report ||
                        !File.Exists(edl) || !File.Exists(report) ||
                        DateTime.UtcNow - File.GetLastWriteTimeUtc(report) < TimeSpan.FromSeconds(5)) continue;
                    if (File.ReadLines(report).FirstOrDefault()?.StartsWith("FILE PROCESSING COMPLETE", StringComparison.Ordinal) != true) continue;
                    // Some Windows builds wait inside their interactive results viewer after closing the EDL.
                    completedReview = true;
                    process.CloseMainWindow();
                    if (!process.WaitForExit(1500)) process.Kill(entireProcessTree: true);
                    break;
                }
            }
            if (guardStorage)
            {
                while (!process.HasExited)
                {
                    await Task.Delay(1000, deadline.Token);
                    if (!storage.Check().Allowed) throw new CommercialStorageUnavailableException();
                }
            }
            await process.WaitForExitAsync(deadline.Token);
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                if (!process.HasExited) throw new ProcessOwnershipUncertainException();
            }
            if (deadline.IsCancellationRequested && !ct.IsCancellationRequested) throw new IOException("commercial-process-timeout");
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        return (completedReview ? 0 : process.ExitCode, stdout is Task<string> output ? output.Result : "");
    }

    // Each pass has its own result name: an earlier pass's cuts are timed on a different cut copy,
    // so reusing them after a pass that wrote nothing would remove programme.
    internal async Task<List<(double Start, double End)>> DetectSecondPass(string detector, string ini, string scratch,
        string cut, double duration, CancellationToken ct, string name)
    {
        try
        {
            var result = await Run(detector, ["--quiet", "--threads=2", "--ini=" + ini, "--output=" + scratch,
                "--output-filename=" + name, cut], scratch, TimeSpan.FromHours(2), ct, detectorRun: true, detectorOutput: name);
            var edl = Path.Combine(scratch, name + ".edl");
            if (result.Code is not (0 or 1) || !File.Exists(edl) || new FileInfo(edl).Length > 32_768) return [];
            return ReadKeepRanges(await File.ReadAllLinesAsync(edl, ct), duration);
        }
        catch (InvalidDataException) { return []; }
    }

    // Maps keep ranges measured on the cut copy's timeline back onto the source timeline.
    internal static List<(double Start, double End)> ComposeKeepRanges(
        IReadOnlyList<(double Start, double End)> first, IReadOnlyList<(double Start, double End)> second)
    {
        var result = new List<(double Start, double End)>();
        double offset = 0;
        foreach (var (start, end) in first)
        {
            var length = end - start;
            foreach (var (s2, e2) in second)
            {
                var a = Math.Max(s2, offset);
                var b = Math.Min(e2, offset + length);
                if (b - a > 0.04) result.Add((start + a - offset, start + b - offset));
            }
            offset += length;
        }
        return result;
    }

    internal static List<(double Start, double End)> ReadKeepRanges(IEnumerable<string> lines, double duration, bool anyLength = false)
    {
        var ranges = new List<(double Start, double End)>();
        double previous = 0;
        foreach (var line in lines.Where(line => !string.IsNullOrWhiteSpace(line)))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3 || fields[2] is not ("0" or "3") || ranges.Count >= 100
                || !double.TryParse(fields[0], NumberStyles.Float, Invariant, out var start)
                || !double.TryParse(fields[1], NumberStyles.Float, Invariant, out var end)
                || !double.IsFinite(start) || !double.IsFinite(end) || end <= start || start > duration + 0.5 || end > duration + 5)
                throw new InvalidDataException("commercial-edl-invalid");
            // Comskip rounds to frame times: the last break can run a few frames past the
            // container end and neighbouring breaks can touch or overlap. Clamp and merge those.
            start = Math.Min(start, duration);
            if (start > previous) ranges.Add((previous, start));
            previous = Math.Max(previous, Math.Min(end, duration));
        }
        if (previous == 0) return [];
        if (duration > previous) ranges.Add((previous, duration));
        if (!anyLength && ranges.Sum(range => range.End - range.Start) < duration / 2)
            throw new InvalidDataException("commercial-edl-removes-majority");
        return ranges;
    }

    private static string NormalizeVideo(int width, int height) => FormattableString.Invariant(
        $",scale=w='max(2,min({width},trunc({height}*dar/2)*2))':h='max(2,min({height},trunc({width}/dar/2)*2))':eval=frame,setsar=1,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:eval=frame,format=yuv420p");

    private static string BuildFilter(IReadOnlyList<(double Start, double End)> ranges, int audioTracks, string normalization)
    {
        static string Number(double value) => value.ToString("0.######", Invariant);
        var keep = string.Join("+", ranges.Select(range =>
            $"gte(t,{Number(range.Start)})*lt(t,{Number(range.End)})"));
        // A single pass avoids buffering every trim branch until concat reaches it.
        var gaps = string.Concat(ranges.Skip(1).Select((range, i) =>
            $"-gte(T,{Number(range.Start)})*{Number(range.Start - ranges[i].End)}/TB"));
        var origin = $"{Number(ranges[0].Start)}/TB";
        var mappedPts = $"PTS-{origin}{gaps}";
        var filters = new List<string>
        {
            $"[0:v:0]select='{keep}',setpts='{mappedPts}'{normalization}[v]"
        };
        for (var audio = 0; audio < audioTracks; audio++)
            filters.Add($"[0:a:{audio}]aselect='{keep}',asetpts='{mappedPts}',aresample=async=1:first_pts=0[a{audio}]");
        return string.Join(";\n", filters);
    }
}

