using Dvr.Host;
using static R43Fixture;

internal static class FeedDamageTests
{
    internal static IEnumerable<(string, Action)> Cases() =>
    [
        ("damage-clean-feed-is-clean", () => Require(Play(120) is { Holes: 0, Verdict: null } d && d.Seconds is > 110 and < 125, "a clean feed was marked")),
        ("damage-counts-lost-packets", () =>
        {
            Require(Play(120, lose: i => i % 100 == 7) is { Verdict: FeedDamage.Broken }, "a feed full of holes passed");
            Require(Play(120, lose: i => i is > 400 and < 440) is { Verdict: null, Holes: > 0 }, "one burst was held against the feed");
        }),
        ("damage-hears-sound-slip", () =>
        {
            Require(Play(120, slip: s => s > 40 ? 5 : 0) is { Verdict: FeedDamage.Slipped }, "sound five seconds off passed");
            Require(Play(120, slip: s => s is > 40 and < 50 ? 5 : 0) is { Verdict: null }, "a short slip was held against the feed");
        }),
        ("damage-lowers-the-feeds-score", Score),
    ];

    // Ten packets a second: picture and sound taking turns, each starting a new timed block, fed in awkward pieces.
    private static FeedDamage Play(int seconds, Func<int, bool>? lose = null, Func<double, double>? slip = null)
    {
        var bytes = new MemoryStream();
        for (var i = 0; i < seconds * 10; i++)
        {
            if (lose?.Invoke(i) == true) continue;
            var video = i % 2 == 0; var time = i / 10.0 - (video ? 0 : slip?.Invoke(i / 10.0) ?? 0) + 100; var p = new byte[188]; var pid = video ? 256 : 257;
            var c = (long)(time * 90000);
            p[0] = 0x47; p[1] = (byte)(0x40 | pid >> 8); p[2] = (byte)pid; p[3] = (byte)(0x10 | i / 2 % 16);
            p[6] = 1; p[7] = (byte)(video ? 0xE0 : 0xC0); p[10] = 0x80; p[11] = 0x80; p[12] = 5;
            p[13] = (byte)(0x21 | (c >> 30 & 7) << 1); p[14] = (byte)(c >> 22); p[15] = (byte)(c >> 14 | 1); p[16] = (byte)(c >> 7); p[17] = (byte)(c << 1 | 1);
            bytes.Write(p);
        }
        var damage = new FeedDamage(); var all = bytes.ToArray();
        for (var at = 0; at < all.Length; at += 1000) damage.Observe(all.AsSpan(at, Math.Min(1000, all.Length - at)));
        return damage;
    }

    private static void Score() => WithStore((store, now) =>
    {
        SeedSource(store, "s", "P", [("a", "k", "Station"), ("b", "k", "Station HD")], [("k", "Show", 10, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
        store.Db.Execute("UPDATE channels SET name='Station'");
        foreach (var (feed, damage) in new[] { ("a", FeedDamage.Broken), ("b", null) })
        {
            store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length) VALUES(?,?,0,0,'x',600,0,1000)", feed, "r" + feed);
            FeedCaptureHistory.Observe(store, feed, "r" + feed, 0, "scheduled-end", null, null, damage);
        }
        var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings")!;
        Require(FeedCaptureHistory.Primary(store, airing)!["id"] as string == "b", "the damaged copy was chosen");
    });
}
