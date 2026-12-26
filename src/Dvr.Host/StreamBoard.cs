namespace Dvr.Host;

internal enum StreamKind { Recording, Plex, Check }

// The one count of what is open at the provider. Recordings, Plex channels and feed
// checks all take a stream here first, so together they never pass the account's limit.
// Recordings come first: when none is spare, one of the others is stopped to make room.
internal sealed class StreamBoard(DvrStore store)
{
    private const long RecordingWaitMs = 10_000;
    private const long SameTroubleMs = 30_000;
    private const double WorthNoting = 2;
    private readonly object gate = new();
    private readonly List<Slot> slots = new();
    private long recordingWaitsUntil, checksWaitUntil;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS buffering_events(
          id TEXT PRIMARY KEY, at_ms INTEGER NOT NULL, kind TEXT NOT NULL, title TEXT NOT NULL,
          channel TEXT NOT NULL, seconds REAL NOT NULL, switched INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS buffering_recent ON buffering_events(at_ms DESC);
        """);

    internal sealed class Slot : IDisposable
    {
        private readonly StreamBoard board;
        private readonly CancellationTokenSource stop;
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly StreamKind Kind;
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string? Job;
        internal readonly Action? OnBump;
        internal readonly long Started = Environment.TickCount64, StartedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        internal readonly string Title;
        internal string Channel;
        internal bool Bumped;
        // Playing from the backup provider, which has a limit of its own.
        internal bool Backup;
        // Open, but nobody is watching right now. The first to go when a stream is needed.
        internal volatile bool Idle;
        internal long SampleAt = Environment.TickCount64, SampleBytes, LastBytesAt = Environment.TickCount64;
        internal double BitsPerSecond, Waited, Pending;
        internal string? Trouble;
        internal long TroubleAt;
        internal double TroubleSeconds;

        internal Slot(StreamBoard board, StreamKind kind, string? job, string channel, string title, Action? onBump, CancellationToken ct)
        {
            this.board = board; Kind = kind; Job = job; Channel = channel; Title = title; OnBump = onBump;
            stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Token = stop.Token;
        }
        internal CancellationToken Token { get; }
        internal Task Released => released.Task;
        // Done once whatever had this stream before has closed it.
        internal Task Clear { get; init; } = Task.CompletedTask;

        internal void Note(int bytes, double waited) => board.Note(this, bytes, waited);
        internal void Use(string channelId) { var name = board.ChannelName(channelId); lock (board.gate) Channel = name; }
        internal void Switched() => board.MarkSwitched(this);
        internal void Stop() { try { stop.Cancel(); } catch (ObjectDisposedException) { } }

        public void Dispose()
        {
            lock (board.gate) if (!board.slots.Remove(this)) return;
            released.TrySetResult();
            stop.Dispose();
        }
    }

    internal int Used { get { lock (gate) return Open; } }
    private int Open => slots.Count(s => !s.Backup);

    // Hands a recording's stream over to the backup provider. False when that one has none to spare either.
    internal bool ToBackup(Slot slot, int limit)
    {
        lock (gate)
        {
            if (slot.Backup) return true;
            if (slots.Count(s => s.Backup) >= limit) return false;
            slot.Backup = true; slot.Channel = "Backup provider";
            return true;
        }
    }

    // And back. False while every stream of the main provider is taken; something else is then told to stop.
    internal bool ToMain(Slot slot)
    {
        Slot? victim;
        lock (gate)
        {
            if (!slot.Backup) return true;
            if (Open < IngestPolicy.Max) { slot.Backup = false; recordingWaitsUntil = 0; return true; }
            recordingWaitsUntil = Environment.TickCount64 + RecordingWaitMs;
            victim = Victim();
        }
        if (victim is not null) { victim.OnBump?.Invoke(); victim.Stop(); }
        return false;
    }

    // Caller holds the gate. A check first, then a channel nobody is watching, then whatever started last.
    private Slot? Victim()
    {
        if (slots.Exists(s => s.Bumped)) return null;
        var victim = slots.Where(s => s.Kind != StreamKind.Recording)
            .OrderByDescending(s => s.Kind == StreamKind.Check).ThenByDescending(s => s.Idle).ThenByDescending(s => s.Started).FirstOrDefault();
        if (victim is not null) victim.Bumped = true;
        return victim;
    }

    // For anything but a recording. Null when no stream is spare. Only a feed check, or a channel nobody is watching any more, is stopped for it.
    internal Slot? TryOpen(StreamKind kind, string channelId, string title, Action? onBump, CancellationToken ct)
    {
        var channel = ChannelName(channelId);
        Slot? spare = null, slot;
        lock (gate)
        {
            var free = IngestPolicy.Max - Open - (Environment.TickCount64 < recordingWaitsUntil ? 1 : 0);
            if (free <= 0)
            {
                spare = slots.Find(s => s.Kind == StreamKind.Check && !s.Bumped) ?? slots.Find(s => s.Idle && !s.Bumped);
                if (spare is null || free < 0) return null;
                spare.Bumped = true;
            }
            slot = new(this, kind, null, channel, title, onBump, ct) { Clear = spare?.Released ?? Task.CompletedTask };
            slots.Add(slot);
        }
        spare?.Stop();
        return slot;
    }

    // One feed check at a time, or two for the weekly scan. limit: how many streams may be open at once, counting this check.
    internal Slot? TryCheck(int limit, CancellationToken ct, int checks = 1, string? channelId = null)
    {
        var channel = channelId is null ? "" : ChannelName(channelId);
        lock (gate)
        {
            if (slots.Count(s => s.Kind == StreamKind.Check) >= checks || Open >= limit || Environment.TickCount64 < Math.Max(recordingWaitsUntil, checksWaitUntil)) return null;
            var slot = new Slot(this, StreamKind.Check, null, channel, "Checking a channel", null, ct);
            slots.Add(slot);
            return slot;
        }
    }

    // Null when every stream is taken. Something else has then been told to stop; ask again in a second.
    internal Slot? OpenRecording(string jobId, string channelId, string title)
    {
        var channel = ChannelName(channelId);
        Slot? victim = null;
        lock (gate)
        {
            if (Open < IngestPolicy.Max)
            {
                recordingWaitsUntil = 0;
                var slot = new Slot(this, StreamKind.Recording, jobId, channel, title, null, default);
                slots.Add(slot);
                return slot;
            }
            recordingWaitsUntil = Environment.TickCount64 + RecordingWaitMs;
            victim = Victim();
        }
        if (victim is not null) { victim.OnBump?.Invoke(); victim.Stop(); }
        return null;
    }

    // The provider says the account is full: give back anything a recording could use, and check no feeds for a while.
    internal void ProviderFull()
    {
        Slot? spare;
        lock (gate)
        {
            checksWaitUntil = Environment.TickCount64 + 600_000;
            spare = slots.Find(s => s.Kind == StreamKind.Check && !s.Bumped) ?? slots.Find(s => s.Kind != StreamKind.Recording && s.Idle && !s.Bumped);
            if (spare is not null) spare.Bumped = true;
        }
        if (spare is null) return;
        spare.OnBump?.Invoke(); spare.Stop();
    }

    internal Slot? Recording(string jobId) { lock (gate) return slots.Find(s => s.Job == jobId); }
    internal void CloseRecording(string jobId) => Recording(jobId)?.Dispose();

    private string ChannelName(string channelId) =>
        store.Db.Scalar<string>("SELECT name FROM channels WHERE id=?", channelId) is { } name ? GuideMatch.DisplayName(name) : "";

    private void Note(Slot slot, int bytes, double waited)
    {
        (string Id, bool New, Slot Slot, double Seconds)? save = null;
        var now = Environment.TickCount64;
        lock (gate)
        {
            slot.SampleBytes += bytes;
            slot.LastBytesAt = now;
            if (now - slot.SampleAt >= 5000)
            {
                slot.BitsPerSecond = slot.SampleBytes * 8000.0 / (now - slot.SampleAt);
                slot.SampleAt = now; slot.SampleBytes = 0;
            }
            if (waited <= 0) return;
            slot.Waited += waited;
            slot.Pending += waited;
            // Trouble within half a minute of the last is the same event, only longer.
            var same = slot.Trouble is not null && now - slot.TroubleAt < SameTroubleMs;
            if (slot.Pending < WorthNoting) return;
            if (!same) { slot.Trouble = Guid.NewGuid().ToString("N"); slot.TroubleSeconds = 0; }
            slot.TroubleSeconds += slot.Pending;
            slot.Pending = 0;
            slot.TroubleAt = now;
            save = (slot.Trouble!, !same, slot, slot.TroubleSeconds);
        }
        if (save is not { } item) return;
        try
        {
            if (!item.New) { store.Db.Execute("UPDATE buffering_events SET seconds=? WHERE id=?", item.Seconds, item.Id); return; }
            store.Db.Execute("INSERT INTO buffering_events(id,at_ms,kind,title,channel,seconds) VALUES(?,?,?,?,?,?)",
                item.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Name(item.Slot.Kind), item.Slot.Title, item.Slot.Channel, item.Seconds);
            store.Db.Execute("DELETE FROM buffering_events WHERE id NOT IN (SELECT id FROM buffering_events ORDER BY at_ms DESC,id LIMIT 200)");
        }
        catch (NativeSqliteException) { /* Statistics never interrupt a stream. */ }
    }

    private void MarkSwitched(Slot slot)
    {
        string? id;
        lock (gate) { id = slot.Trouble; slot.Trouble = null; }
        if (id is not null) store.Db.Execute("UPDATE buffering_events SET switched=1 WHERE id=?", id);
    }

    internal static string Name(StreamKind kind) => kind switch
    {
        StreamKind.Recording => "recording", StreamKind.Plex => "plex", _ => "check"
    };

    internal object Report()
    {
        object[] streams; int used;
        lock (gate)
        {
            var now = Environment.TickCount64;
            used = Open;
            streams = slots.OrderBy(s => s.Started).Select(s => (object)new
            {
                id = s.Id, kind = Name(s.Kind), title = s.Title, channel = s.Channel, startedMs = s.StartedMs, idle = s.Idle, backup = s.Backup,
                megabitsPerSecond = now - s.LastBytesAt > 10_000 ? 0 : Math.Round(s.BitsPerSecond / 1_000_000, 1),
                waitedSeconds = Math.Round(s.Waited, 1), buffering = s.Trouble is not null && now - s.TroubleAt < SameTroubleMs
            }).ToArray();
        }
        var buffering = store.Db.Query("SELECT id,at_ms,kind,title,channel,seconds,switched FROM buffering_events ORDER BY at_ms DESC,id LIMIT 20")
            .Select(r => new { id = r["id"], atMs = r["at_ms"], kind = r["kind"], title = r["title"], channel = r["channel"],
                seconds = Math.Round(Convert.ToDouble(r["seconds"]), 1), switched = (long)r["switched"]! == 1 }).ToArray();
        return new { limit = IngestPolicy.Max, used, streams, buffering };
    }
}
