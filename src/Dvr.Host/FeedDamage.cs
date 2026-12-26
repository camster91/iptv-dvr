using System.Buffers.Binary;

namespace Dvr.Host;

// Counts what went missing or slipped in a feed while it was recorded, from the numbering and clocks every
// packet carries. A feed can arrive on time and still be full of holes; this puts that in its record,
// so another copy of the station is chosen next time.
internal sealed class FeedDamage
{
    internal const string Broken = "source-damaged", Slipped = "source-out-of-sync";
    // One hole now and then is ordinary. This is a visible glitch every ten seconds or so.
    internal const int MostPerMinute = 6, MinimumHoles = 12;
    internal const double MostSlip = 3, SlipSeconds = 30;
    private const int Packet = 188;

    private readonly byte[] carry = new byte[Packet];
    private int carried;
    private readonly Dictionary<int, int> numbers = [];
    private readonly Dictionary<int, bool> kinds = []; // stream number -> is it the picture
    private double? picture, sound, start;
    private double usual = double.NaN, slippedFrom = double.NaN, last;
    private bool slipped;
    private long secondsHoles, lastHoleSecond = -1;

    // Seconds of video that had at least one hole. A burst of lost packets is one glitch, not hundreds.
    internal long Holes => secondsHoles;
    internal double Seconds => start is { } from ? Math.Max(0, last - from) : 0;

    internal string? Verdict => slipped ? Slipped
        : Holes >= MinimumHoles && Holes >= Seconds / 60 * MostPerMinute ? Broken : null;

    internal void Observe(ReadOnlySpan<byte> bytes)
    {
        if (carried > 0)
        {
            var take = Math.Min(Packet - carried, bytes.Length);
            bytes[..take].CopyTo(carry.AsSpan(carried));
            carried += take;
            bytes = bytes[take..];
            if (carried < Packet) return;
            Read(carry);
            carried = 0;
        }
        while (bytes.Length > 0)
        {
            if (bytes[0] != 0x47)
            {
                var sync = bytes.IndexOf((byte)0x47);
                if (sync < 0) return;
                bytes = bytes[sync..];
            }
            if (bytes.Length < Packet) { bytes.CopyTo(carry); carried = bytes.Length; return; }
            if (bytes.Length > Packet && bytes[Packet] != 0x47) { bytes = bytes[1..]; continue; }
            Read(bytes[..Packet]);
            bytes = bytes[Packet..];
        }
    }

    private void Hole()
    {
        var second = (long)last;
        if (second == lastHoleSecond) return;
        lastHoleSecond = second;
        secondsHoles++;
    }

    private void Read(ReadOnlySpan<byte> packet)
    {
        var pid = (packet[1] & 0x1F) << 8 | packet[2];
        if (pid == 0x1FFF) return; // padding
        if ((packet[1] & 0x80) != 0) { Hole(); return; } // the sender itself marked it broken
        var extra = (packet[3] & 0x20) != 0;
        if ((packet[3] & 0x10) == 0) return; // only packets with content are numbered
        var number = packet[3] & 0x0F;
        var told = extra && packet[4] > 0 && (packet[5] & 0x80) != 0; // an announced jump is not a hole
        if (numbers.TryGetValue(pid, out var before) && !told && number != ((before + 1) & 0x0F) && number != before) Hole();
        numbers[pid] = number;

        if ((packet[1] & 0x40) == 0) return;
        var at = 4 + (extra ? packet[4] + 1 : 0);
        if (at + 14 > Packet || packet[at] != 0 || packet[at + 1] != 0 || packet[at + 2] != 1 || (packet[at + 7] & 0x80) == 0) return;
        bool? isPicture = packet[at + 3] switch { >= 0xE0 and <= 0xEF => true, (>= 0xC0 and <= 0xDF) or 0xBD => false, _ => null };
        if (isPicture is not { } video) return;
        // Follow one picture and one sound track, the first of each.
        if (!kinds.TryGetValue(pid, out _)) { if (kinds.ContainsValue(video)) return; kinds[pid] = video; }
        // The decoding time where given: shown times of pictures jump back and forth.
        var from = at + ((packet[at + 7] & 0x40) != 0 && at + 19 <= Packet ? 14 : 9);
        var clock = (((long)packet[from] >> 1 & 7) << 30 | (long)(BinaryPrimitives.ReadUInt16BigEndian(packet[(from + 1)..]) >> 1) << 15
            | (long)(BinaryPrimitives.ReadUInt16BigEndian(packet[(from + 3)..]) >> 1)) / 90000.0;
        var was = video ? picture : sound;
        if (video) picture = clock; else sound = clock;
        // A restarted clock starts the comparison again.
        if (was is { } old && Math.Abs(clock - old) > 10) { if (video) sound = null; else picture = null; usual = slippedFrom = double.NaN; start = clock - Seconds; last = clock; return; }
        start ??= clock;
        last = Math.Max(last, clock);
        if (picture is not { } p || sound is not { } s) return;
        var gap = p - s;
        if (double.IsNaN(usual)) { usual = gap; return; }
        if (Math.Abs(gap - usual) <= MostSlip) { slippedFrom = double.NaN; return; }
        if (double.IsNaN(slippedFrom)) slippedFrom = last;
        else if (last - slippedFrom >= SlipSeconds) slipped = true;
    }
}
