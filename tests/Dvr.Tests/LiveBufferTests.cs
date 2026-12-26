using Dvr.Host;
using static R43Fixture;

internal static class LiveBufferTests
{
    // One picture: a packet with a clock stamp, marked as a full picture or not.
    private static byte[] Picture(double seconds, bool full, int counter)
    {
        var p = new byte[188];
        Array.Fill(p, (byte)0xFF);
        p[0] = 0x47; p[1] = 0x41; p[2] = 0; p[3] = (byte)(0x30 | counter & 15); p[4] = 1; p[5] = (byte)(full ? 0x40 : 0);
        var pes = p.AsSpan(6);
        var stamp = (long)(seconds * 90000) & ((1L << 33) - 1);
        pes[0] = 0; pes[1] = 0; pes[2] = 1; pes[3] = 0xE0; pes[4] = 0; pes[5] = 0; pes[6] = 0x80; pes[7] = 0x80; pes[8] = 5;
        pes[9] = (byte)(0x21 | (stamp >> 30 & 7) << 1); pes[10] = (byte)(stamp >> 22); pes[11] = (byte)(1 | (stamp >> 15 & 0x7F) << 1);
        pes[12] = (byte)(stamp >> 7); pes[13] = (byte)(1 | (stamp & 0x7F) << 1);
        return p;
    }

    private static byte[] ReadAll(LiveBuffer buffer, long from)
    {
        var all = new List<byte>();
        for (; buffer.Get(from).Piece is { } piece; from++) all.AddRange(piece.Data);
        return all.ToArray();
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("live-buffer-joins-connections-without-a-break", () =>
        {
            var buffer = new LiveBuffer();
            for (var i = 0; i < 10; i++) buffer.Append(Picture(1 + i, i % 2 == 0, i));
            Require(Math.Abs(buffer.NextStart - 10.04) < 0.001, "next start " + buffer.NextStart);
            var number = buffer.Start(100)!.Value.Number;
            // A new connection counts its packets from nought again, and arrives in odd-sized parts.
            var second = Enumerable.Range(0, 5).SelectMany(i => Picture(buffer.NextStart + i, i == 0, i)).ToArray();
            foreach (var part in second.Chunk(77)) buffer.Append(part);
            Require(Math.Abs(buffer.Clock - 13.04) < 0.001, "clock " + buffer.Clock);
            var sent = ReadAll(buffer, number);
            Require(sent.Length == 15 * 188, "sent " + sent.Length);
            for (var i = 0; i < 15; i++) Require((sent[i * 188 + 3] & 15) == i % 16, "packet counter broke at " + i);
        });
        yield return ("live-buffer-starts-viewers-on-a-full-picture", () =>
        {
            var buffer = new LiveBuffer(keepSeconds: 10);
            buffer.Append(Picture(1, false, 0));
            Require(buffer.Start(4) is null, "started without a full picture");
            for (var i = 0; i < 40; i++) buffer.Append(Picture(2 + i, i % 3 == 0, i + 1));
            var start = buffer.Start(4)!.Value;
            var piece = buffer.Get(start.Number).Piece!;
            Require(piece.Key && buffer.Clock - piece.Clock is >= 4 and < 7, $"started {buffer.Clock - piece.Clock}s behind");
            Require(buffer.Get(0).Behind, "old video still kept");
            var end = buffer.Get(1000);
            Require(end.Piece is null && !end.Behind && !end.Ended && !end.More.IsCompleted, "nothing more yet");
            buffer.End();
            Require(end.More.IsCompleted && buffer.Get(1000).Ended, "end not noticed");
        });
        yield return ("live-buffer-clock-survives-wrapping-round", () =>
        {
            var buffer = new LiveBuffer();
            const double wrap = (1L << 33) / 90000.0;
            for (var i = -3; i < 3; i++) buffer.Append(Picture((wrap + i) % wrap, true, i + 3));
            Require(Math.Abs(buffer.Clock - 5) < 0.01, "clock " + buffer.Clock);
        });
        yield return ("channel-nobody-watches-gives-up-its-stream-first", () => WithStore((store, _) =>
        {
            var board = new StreamBoard(store); // one stream in tests
            var kept = board.TryOpen(StreamKind.Plex, "a", "A", null, default)!;
            Require(board.TryOpen(StreamKind.Plex, "b", "B", null, default) is null, "took a stream someone is watching");
            kept.Idle = true;
            var next = board.TryOpen(StreamKind.Plex, "b", "B", null, default);
            Require(next is not null && kept.Token.IsCancellationRequested && !next.Clear.IsCompleted, "stream opened before the old one closed");
            kept.Dispose();
            Require(next!.Clear.IsCompleted && board.Used == 1, "not handed over");
        }));
    }
}
