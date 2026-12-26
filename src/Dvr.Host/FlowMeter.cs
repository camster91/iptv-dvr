using System.Buffers.Binary;

namespace Dvr.Host;

// Works out how long someone watching a feed would have sat waiting. It reads the feed's own
// clock (PCR) and imagines a player: when the video that has arrived runs out, the player waits.
// A feed that arrives in bursts is fine; one that arrives slower than real time isn't.
// Without a clock to read, only a long silence counts.
internal sealed class FlowMeter
{
    internal const double PoorSeconds = 12;
    internal const long WindowMs = 60_000;
    private const double SilenceSeconds = 4;
    private const double LostJumpSeconds = 60;
    private const int Packet = 188;

    private readonly byte[] carry = new byte[Packet];
    private int carried;
    private readonly Queue<(long At, double Seconds)> waits = new();
    private double recent;
    private long? lastRead;
    private int pid = -1;
    private double lastClock;
    private long lastClockAt;
    private double offset;

    // Time this PC spent on something else before it could read again. That isn't the feed's fault,
    // so the player's clock stands still for it. Ordinary work between reads doesn't count.
    internal void Blocked(long ms) { if (ms >= 1000) blocked += ms; }
    private long blocked;

    // Seconds of waiting these bytes ended.
    internal double Observe(ReadOnlySpan<byte> bytes, long nowMs)
    {
        nowMs -= blocked;
        double waited = 0;
        if (pid < 0 && lastRead is { } before && (nowMs - before) / 1000.0 is var silence && silence >= SilenceSeconds) waited = silence;
        lastRead = nowMs;
        if (carried > 0)
        {
            var take = Math.Min(Packet - carried, bytes.Length);
            bytes[..take].CopyTo(carry.AsSpan(carried));
            carried += take;
            bytes = bytes[take..];
            if (carried == Packet) { waited += Read(carry, nowMs); carried = 0; }
        }
        while (bytes.Length > 0)
        {
            if (bytes[0] != 0x47)
            {
                var sync = bytes.IndexOf((byte)0x47);
                if (sync < 0) break;
                bytes = bytes[sync..];
            }
            if (bytes.Length < Packet) { bytes.CopyTo(carry); carried = bytes.Length; break; }
            if (bytes.Length > Packet && bytes[Packet] != 0x47) { bytes = bytes[1..]; continue; }
            waited += Read(bytes[..Packet], nowMs);
            bytes = bytes[Packet..];
        }
        if (waited > 0) { waits.Enqueue((nowMs, waited)); recent += waited; }
        Forget(nowMs);
        return waited;
    }

    internal bool Poor(long nowMs) { Forget(nowMs - blocked); return recent >= PoorSeconds; }

    private void Forget(long nowMs)
    {
        while (waits.TryPeek(out var wait) && nowMs - wait.At > WindowMs) { waits.Dequeue(); recent -= wait.Seconds; }
        if (waits.Count == 0) recent = 0;
    }

    private double Read(ReadOnlySpan<byte> packet, long nowMs)
    {
        // Only packets with an adaptation field that carries a clock.
        if ((packet[3] & 0x20) == 0 || packet[4] < 7 || (packet[5] & 0x10) == 0) return 0;
        var from = (packet[1] & 0x1F) << 8 | packet[2];
        if (pid >= 0 && from != pid && nowMs - lastClockAt < 5000) return 0;
        var clock = ((long)BinaryPrimitives.ReadUInt32BigEndian(packet[6..]) << 1 | (long)(packet[10] >> 7)) / 90000.0;
        var now = nowMs / 1000.0;
        var step = clock - lastClock;
        var silence = (nowMs - lastClockAt) / 1000.0;
        var restarted = pid != from || step < -1 || step > LostJumpSeconds || (packet[5] & 0x80) != 0;
        pid = from;
        lastClock = clock;
        lastClockAt = nowMs;
        if (restarted) { offset = now - clock; return 0; }
        // The feed went quiet and came back further on: what it skipped was never sent.
        double waited = step > 1 && silence >= step / 2 ? Math.Min(step, silence) : 0;
        var behind = now - clock - offset;
        if (behind > 0) { offset += behind; waited += behind; }
        return waited;
    }
}
