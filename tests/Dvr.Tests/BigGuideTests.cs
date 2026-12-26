using System.Text;
using Dvr.Host;
using static R43Fixture;

internal static class BigGuideTests
{
    // Produces a guide of any size without ever holding it.
    private sealed class Endless(string head, Func<int, string?> part) : Stream
    {
        private byte[] now = Encoding.UTF8.GetBytes(head);
        private int at, next;
        internal long Sent { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (at == now.Length)
            {
                if (part(next++) is not { } text) return 0;
                now = Encoding.UTF8.GetBytes(text); at = 0;
            }
            var size = Math.Min(count, now.Length - at);
            Array.Copy(now, at, buffer, offset, size); at += size; Sent += size;
            return size;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string Show(string channel, string title, DateTimeOffset start) =>
        $"<programme channel='{channel}' start='{start:yyyyMMddHHmmss} +0000' stop='{start.AddMinutes(30):yyyyMMddHHmmss} +0000'><title>{title}</title></programme>";

    // Everything a guide update leaves behind, without the random IDs.
    private static string Dump(DvrStore store)
    {
        const string airing = "(SELECT g.guide_key||'@'||a.start_ms||'-'||a.end_ms||'#'||a.metadata_fingerprint FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE a.id={0})";
        var queries = new[]
        {
            "SELECT g.guide_key||'|'||a.title||'|'||a.start_ms||'|'||a.end_ms||'|'||COALESCE(a.episode_key,'-')||'|'||a.category||'|'||a.current||'|'||a.generation||'|'||COALESCE(a.subtitle,'-')||'|'||COALESCE(a.description,'-')||'|'||COALESCE(a.season_number,-1)||'|'||COALESCE(a.episode_number,-1)||'|'||COALESCE(a.is_new,-1) AS v FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id",
            "SELECT 'P|'||p.channel_id||'|'||p.title||'|'||p.start_ms||'|'||p.end_ms||'|'||COALESCE(p.episode_key,'-')||'|'||p.category||'|'||p.projection_state||'|'||p.projection_origin||'|'||COALESCE(" + string.Format(airing, "p.airing_id") + ",'-') AS v FROM programmes p",
            "SELECT 'N|'||" + string.Format(airing, "n.airing_id") + "||'|'||COALESCE(n.number,-1)||'|'||COALESCE(n.booked_number,-1) AS v FROM series_airing_numbers n",
            "SELECT 'G|'||guide_key||'|'||generation||'|'||anchor_channel_id AS v FROM source_guides"
        };
        return string.Join("\n", queries.SelectMany(q => store.Db.Query(q).Select(r => (string)r["v"]!)).Order(StringComparer.Ordinal));
    }

    private static void Import(DvrStore store, (string Id, string Guide)[] feeds, CatalogImporter.GuideItem[] guide, long now, bool everything)
    {
        var m3u = "#EXTM3U\n" + string.Concat(feeds.Select(f => $"#EXTINF:-1 tvg-id=\"{f.Guide}\",{f.Id}\nhttps://synthetic.invalid/{f.Id}.ts\n"));
        var plan = FeedIdentity.Prepare(store, "s", CatalogImporter.ParseM3u(m3u).ToArray(), default);
        plan = new FeedIdentity.Plan(plan.Generation, plan.Feeds.Select(f => f with { Id = f.Presentations[0].Name }).ToArray());
        var staged = GuideCatalog.Stage(guide, default);
        store.Db.Transaction(() =>
        {
            FeedIdentity.Publish(store, "s", plan, default);
            GuideCatalog.Publish(store.Db, "s", plan, staged, now, default, everything);
            store.Db.Execute("UPDATE sources SET catalog_generation=? WHERE id='s'", plan.Generation);
        });
    }

    private static List<string> Rounds(int seed, bool everything)
    {
        var dumps = new List<string>();
        WithStore((store, _) =>
        {
            var random = new Random(seed);
            var first = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Fixture',1)");
            var feeds = Enumerable.Range(0, 14).Select(i => (Id: $"feed{i:00}", Guide: $"g{i % 6}")).ToArray();
            var shows = new Dictionary<(int Station, int Slot), CatalogImporter.GuideItem>();
            CatalogImporter.GuideItem Any(int station, int slot)
            {
                var n = random.Next(1, 6); var start = first.AddMinutes(30 * slot); var known = random.Next(3) == 0;
                return new($"g{station}", $"Show {random.Next(4)}", start, start.AddMinutes(30), known ? $"dd_progid:EP{n}.1" : null, random.Next(5) == 0 ? "movie" : "series",
                    random.Next(3) == 0 ? "Sub " + n : null, random.Next(3) == 0 ? $"S02 E{n} Text" : null, known ? 1 : null, known ? n : null, null, random.Next(4) == 0 ? true : null);
            }
            for (var round = 0; round < 12; round++)
            {
                for (var station = 0; station < 6; station++)
                    for (var slot = round; slot < round + 10; slot++)
                        if (!shows.ContainsKey((station, slot)) || random.Next(12) == 0)
                        {
                            shows[(station, slot)] = Any(station, slot);
                            if (random.Next(15) == 0) shows.Remove((station, slot));
                        }
                foreach (var old in shows.Keys.Where(k => k.Slot < round).ToArray()) shows.Remove(old);
                // Channels change station, disappear and come back.
                if (random.Next(2) == 0) feeds[random.Next(feeds.Length)].Guide = $"g{random.Next(7)}";
                var listed = feeds.Where(_ => random.Next(12) > 0).ToArray();
                Import(store, listed, shows.Values.ToArray(), first.AddMinutes(30 * round).ToUnixTimeMilliseconds(), everything);
                dumps.Add(Dump(store));
                var programmes = store.Db.Query("SELECT p.id,p.channel_id,p.start_ms,p.end_ms,p.title FROM programmes p LEFT JOIN jobs j ON j.programme_id=p.id WHERE p.projection_state='current' AND j.id IS NULL ORDER BY p.channel_id,p.start_ms,p.title");
                var pick = programmes[random.Next(programmes.Count)];
                Job(store, $"j{round}", (string)pick["channel_id"]!, (long)pick["start_ms"]!, (long)pick["end_ms"]!, programme: (string)pick["id"]!, title: (string)pick["title"]!);
            }
        });
        return dumps;
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("blank-padding-in-a-guide-is-not-an-oversized-show", () =>
        {
            static long Read(byte fill, int blocks)
            {
                var block = new byte[65536]; Array.Fill(block, fill);
                var bytes = new byte[block.Length * blocks]; for (var i = 0; i < blocks; i++) block.CopyTo(bytes, i * block.Length);
                using var stream = new BoundedMetadataStream(new MemoryStream(bytes), long.MaxValue / 2, default, between: 1_000_000);
                try { stream.CopyTo(Stream.Null); return stream.Position; } catch (InvalidOperationException ex) when (ex.Message == "metadata-too-large") { return -1; }
            }
            Require(Read((byte)' ', 40) == 40 * 65536, "blank padding was refused");
            Require(Read((byte)' ', 80) == -1 && Read((byte)'x', 40) == -1, "one part may fill the memory");
        });
        yield return ("a-big-update-gives-its-disk-space-back", () => WithStore((store, _) =>
        {
            var wal = new FileInfo(Path.Combine(store.StateRoot, "dvr.sqlite3-wal"));
            store.Db.Execute("CREATE TABLE big(id INTEGER PRIMARY KEY,x)");
            store.Db.Transaction(() => { for (var i = 0; i < 100; i++) store.Db.Execute("INSERT INTO big(x) VALUES(randomblob(?))", 1_000_000); });
            wal.Refresh(); Require(wal.Length > 90_000_000, "the update didn't grow the file, so this tests nothing");
            // The changes move into the database in the background; the first save after that gives the space back.
            var saves = 0;
            for (var wait = System.Diagnostics.Stopwatch.StartNew(); wal.Length > 67_108_864 && wait.ElapsedMilliseconds < 20_000; wal.Refresh())
            { store.Db.Execute("INSERT INTO big(x) VALUES(?)", saves++); Thread.Sleep(50); }
            Require(wal.Length <= 67_108_864, $"still {wal.Length} bytes");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM big") == 100 + saves, "rows went missing");
        }));
        yield return ("guide-update-skips-only-what-is-the-same", () =>
        {
            for (var seed = 1; seed <= 6; seed++)
            {
                var full = Rounds(seed, true); var quick = Rounds(seed, false);
                for (var i = 0; i < full.Count; i++)
                {
                    if (full[i] == quick[i]) continue;
                    var (a, b) = (full[i].Split('\n'), quick[i].Split('\n'));
                    throw new InvalidOperationException($"seed {seed}, update {i}: missing {a.Except(b).FirstOrDefault()} / extra {b.Except(a).FirstOrDefault()}");
                }
            }
        });
        yield return ("guide-of-any-size-keeps-what-is-on-soonest", () =>
        {
            var start = DateTimeOffset.UtcNow.AddHours(1);
            // 300 MB of other people's stations around ours, which are listed station by station as real guides are.
            var filler = string.Concat(Enumerable.Repeat(Show("other", new string('x', 1000), start), 1000));
            using var guide = new Endless("<tv>", i => i < 270 ? filler + (i % 90 < 80 ? Show($"c{i / 90}", $"T{i % 90}", start.AddMinutes(30 * (i % 90))) : "") : i == 270 ? "</tv>" : null);
            var stations = new GuideMatch.Stations();
            var before = GC.GetTotalMemory(true);
            var kept = CatalogImporter.ParseXmlTvAsync(guide, ["c0", "c1", "c2"], default, 120, stations).GetAwaiter().GetResult();
            Require(guide.Sent > 280_000_000, "the guide wasn't big");
            Require(GC.GetTotalMemory(true) - before < 20_000_000, "the guide was kept in memory");
            Require(kept.Length is > 60 and <= 120 && stations.Until is { } until && kept.All(x => x.Start < until), $"kept {kept.Length}");
            Require(kept.GroupBy(x => x.Channel).Select(g => g.Max(x => x.End)).Distinct().Count() == 1 && kept.Select(x => x.Channel).Distinct().Count() == 3, "one station lost more than another");
        });
        yield return ("guide-with-one-giant-programme-is-refused", () =>
        {
            var text = new string('x', 1_000_000);
            using var guide = new Endless("<tv><programme channel='c' start='20300101000000 +0000' stop='20300101003000 +0000'><title>", i => i < 200 ? text : null);
            var refused = "";
            try { CatalogImporter.ParseXmlTvAsync(guide, ["c"], default).GetAwaiter().GetResult(); } catch (InvalidOperationException ex) { refused = ex.Message; }
            Require(refused == "metadata-too-large" && guide.Sent < 40_000_000, "not refused: " + refused + " after " + guide.Sent);
        });
    }
}
