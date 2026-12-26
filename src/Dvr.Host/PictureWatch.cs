namespace Dvr.Host;

// Watches what a recording has just saved. A provider sometimes keeps sending video whose picture never
// changes, or whose sound is gone. The stream looks fine from outside, so only the video itself shows it.
// One still or quiet moment is normal television; the same finding several times in a row is not.
internal sealed class PictureWatch
{
    internal const string Frozen = "source-frozen", Silent = "source-silent";
    internal const int FrozenChecks = 2, SilentChecks = 3;
    // A show that is meant to be still or silent looks the same on every copy, so don't go through them all.
    // With nothing better to go to, opening the same feed again often gets a stuck picture moving.
    internal const int MostSwitches = 2, MostReopens = 3;
    // Several recordings at once take turns: looking costs memory and processor time that recording may need.
    private static readonly SemaphoreSlim Turn = new(1, 1);
    private readonly List<BadSpell> over = [];
    private int still, quiet;
    private DateTimeOffset stillFrom, quietFrom;
    private volatile string? trouble;

    internal readonly record struct BadSpell(string Code, DateTimeOffset From, DateTimeOffset To);

    // Null while all is well. The recording leaves the feed only when there is something better to try.
    internal string? Trouble => trouble;
    // The picture has been seen moving, with sound.
    internal bool WasGood { get; private set; }

    internal static bool Is(string? code) => code is Frozen or Silent;

    // from and to: when the video that was looked at came in.
    internal void Observe(FeedPicture? picture, DateTimeOffset from = default, DateTimeOffset to = default)
    {
        if (picture is null) return; // Nothing could be measured, which proves nothing.
        lock (over)
        {
            var (before, began) = (trouble, trouble == Frozen ? stillFrom : quietFrom);
            if (picture.Moving == false && still == 0) stillFrom = from;
            if (picture.Sound == false && quiet == 0) quietFrom = from;
            still = picture.Moving switch { false => still + 1, true => 0, _ => still };
            quiet = picture.Sound switch { false => quiet + 1, true => 0, _ => quiet };
            WasGood |= picture.Moving == true && picture.Sound != false;
            trouble = still >= FrozenChecks ? Frozen : quiet >= SilentChecks ? Silent : null;
            if (before is not null && trouble != before) over.Add(new(before, began, from));
        }
    }

    // The stretches without a moving picture or without sound, the one still going on included.
    internal IReadOnlyList<BadSpell> Spells(DateTimeOffset now)
    {
        lock (over) return trouble is { } code ? [.. over, new(code, code == Frozen ? stillFrom : quietFrom, now)] : over.ToArray();
    }

    // Reads the pieces ffmpeg has finished, so it opens nothing at the provider and never holds up the recording.
    internal Task Follow(string epoch, IConfiguration config, ProcessSupervisor supervisor, TimeSpan every, CancellationToken ct) =>
        Follow(epoch, (sample, stop) => FeedQuality.Measure(sample, config, supervisor, full: true, stop), every, TimeSpan.FromMinutes(2), ct);

    internal async Task Follow(string epoch, Func<ReadOnlyMemory<byte>, CancellationToken, Task<FeedPicture?>> measure, TimeSpan every, TimeSpan patience, CancellationToken ct)
    {
        const int most = 64 * 1024 * 1024;
        var seen = -1;
        while (true)
        {
            await Task.Delay(every, ct);
            var pieces = Pieces(epoch).Where(p => p.Number > seen).ToArray();
            // The highest number may still be being written.
            if (pieces.Length < 3) continue;
            pieces = pieces[..^1];
            seen = pieces[^1].Number;
            pieces = pieces.TakeLast(8).ToArray();
            await Turn.WaitAsync(ct);
            try
            {
                // A piece is dated when it was finished.
                DateTimeOffset from = File.GetLastWriteTimeUtc(pieces[0].Path).AddSeconds(-4), to = File.GetLastWriteTimeUtc(pieces[^1].Path);
                var sample = new MemoryStream((int)Math.Min(most, pieces.Sum(piece => new FileInfo(piece.Path).Length)));
                foreach (var piece in pieces)
                {
                    if (sample.Length > 0 && sample.Length + new FileInfo(piece.Path).Length > most) break;
                    await using var file = new FileStream(piece.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    await file.CopyToAsync(sample, ct);
                }
                Observe(await measure(sample.GetBuffer().AsMemory(0, (int)sample.Length), ct).WaitAsync(patience, ct), from, to);
            }
            // One look that fails, or never answers, must not end the watching: look again next time.
            catch (Exception) when (!ct.IsCancellationRequested) { }
            finally { Turn.Release(); }
        }
    }

    private static (int Number, string Path)[] Pieces(string epoch) => Directory.Exists(epoch)
        ? Directory.EnumerateFiles(epoch, "segment-*.ts").Select(path => (Number: int.TryParse(Path.GetFileNameWithoutExtension(path).AsSpan(8), out var n) ? n : -1, Path: path))
            .Where(p => p.Number >= 0).OrderBy(p => p.Number).ToArray()
        : [];
}
