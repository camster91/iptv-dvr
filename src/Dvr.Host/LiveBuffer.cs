using System.Buffers.Binary;

namespace Dvr.Host;

// The last few seconds of one live channel, ready to hand to anyone watching it. What comes in is the
// output of one ffmpeg after another (a new one for every connection to the provider); what goes out is
// one unbroken stream: packet counters run on, and the clock never jumps back.
internal sealed class LiveBuffer(double keepSeconds = 20, long keepBytes = 96L * 1024 * 1024)
{
    internal sealed record Piece(long Number, byte[] Data, double Clock, bool Key);

    private const int Packet = 188;
    private const long ClockWrap = 1L << 33;
    private readonly object gate = new();
    private readonly LinkedList<Piece> pieces = new();
    private readonly Dictionary<int, int> counters = new();
    private readonly byte[] carry = new byte[Packet];
    private int carried, tablePid = -1;
    private byte[]? programs, streams;
    private long next, bytes, lastStamp = -1;
    private double clock;
    private TaskCompletionSource more = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool ended;

    internal double Clock { get { lock (gate) return clock; } }
    // Where the next ffmpeg's clock has to start so the picture carries on from here.
    internal double NextStart { get { lock (gate) return lastStamp < 0 ? 1 : lastStamp / 90000.0 + 0.04; } }

    internal void Append(ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            var output = new List<byte>(data.Length + Packet);
            var key = false;
            while (data.Length > 0)
            {
                if (carried > 0 || data.Length < Packet)
                {
                    var take = Math.Min(Packet - carried, data.Length);
                    data[..take].CopyTo(carry.AsSpan(carried));
                    carried += take; data = data[take..];
                    if (carried < Packet) break;
                    carried = 0;
                    Take(carry);
                }
                else { Take(data[..Packet]); data = data[Packet..]; }
            }
            Flush();
            while (pieces.Count > 1 && (bytes > keepBytes || clock - pieces.First!.Value.Clock > keepSeconds))
            { bytes -= pieces.First!.Value.Data.Length; pieces.RemoveFirst(); }
            Wake();

            void Take(ReadOnlySpan<byte> source)
            {
                Span<byte> packet = stackalloc byte[Packet];
                source.CopyTo(packet);
                if (packet[0] != 0x47) return;
                var pid = (packet[1] & 0x1F) << 8 | packet[2];
                if (pid == 0x1FFF) return;
                var payload = (packet[3] & 0x10) != 0;
                if (!counters.TryGetValue(pid, out var count)) count = 15;
                if (payload) count = count + 1 & 15;
                counters[pid] = count;
                packet[3] = (byte)(packet[3] & 0xF0 | count);
                Read(packet, pid, payload, out var starts);
                if (starts) { Flush(); key = true; }
                output.AddRange(packet);
            }
            void Flush()
            {
                if (output.Count == 0) return;
                pieces.AddLast(new Piece(next++, output.ToArray(), clock, key));
                bytes += output.Count;
                output.Clear(); key = false;
            }
        }
    }

    // Reads the clock, the tables a player needs first, and whether a full picture starts here.
    private void Read(ReadOnlySpan<byte> packet, int pid, bool payload, out bool starts)
    {
        starts = false;
        var at = 4;
        if ((packet[3] & 0x20) != 0)
        {
            var length = packet[4];
            if (length > 0) starts = (packet[5] & 0x40) != 0 && (packet[1] & 0x40) != 0;
            at = 5 + length;
        }
        if (!payload || (packet[1] & 0x40) == 0 || at >= Packet - 14) { starts = false; return; }
        if (pid == 0)
        {
            programs = packet.ToArray();
            var table = at + 1 + packet[at];
            if (table + 12 <= Packet) tablePid = (packet[table + 10] & 0x1F) << 8 | packet[table + 11];
            starts = false; return;
        }
        if (pid == tablePid) { streams = packet.ToArray(); starts = false; return; }
        var pes = packet[at..];
        if (pes[0] != 0 || pes[1] != 0 || pes[2] != 1) { starts = false; return; }
        // Sound marks every packet as a place to start; only a picture counts.
        starts &= pes[3] is >= 0xE0 and <= 0xEF;
        var flags = pes[7] >> 6;
        if (flags < 2) return;
        var from = flags == 3 && pes.Length >= 19 ? 14 : 9;
        var stamp = (long)(pes[from] >> 1 & 7) << 30 | (long)(BinaryPrimitives.ReadUInt16BigEndian(pes[(from + 1)..]) >> 1) << 15 |
            (long)(BinaryPrimitives.ReadUInt16BigEndian(pes[(from + 3)..]) >> 1);
        if (lastStamp < 0) { lastStamp = stamp; return; }
        var step = stamp - lastStamp & ClockWrap - 1;
        if (step >= ClockWrap / 2) return; // a little earlier than the newest: sound and picture take turns
        lastStamp = stamp;
        clock += step / 90000.0;
    }

    internal void End() { lock (gate) { ended = true; Wake(); } }
    private void Wake() { more.TrySetResult(); more = new(TaskCreationOptions.RunContinuationsAsynchronously); }

    // Where a new viewer starts: a full picture about "behind" seconds back, or the oldest one kept.
    internal (long Number, byte[] Tables)? Start(double behind)
    {
        lock (gate)
        {
            Piece? best = null;
            foreach (var piece in pieces)
                if (piece.Key && (best is null || piece.Clock <= clock - behind)) best = piece;
            return best is null ? null : (best.Number, [.. programs ?? [], .. streams ?? []]);
        }
    }

    // The first piece at or after this one, or a task that ends when there is more. Behind: it was already dropped.
    internal (Piece? Piece, bool Behind, bool Ended, Task More) Get(long number)
    {
        lock (gate)
        {
            if (pieces.First is { } first && number < first.Value.Number) return (null, true, ended, more.Task);
            for (var node = pieces.Last; node is not null; node = node.Previous)
                if (node.Value.Number == number) return (node.Value, false, ended, more.Task);
            return (null, false, ended, more.Task);
        }
    }
}
