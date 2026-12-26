using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using static R43Fixture;

internal static class GuideGridTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("guide-grid-gets-more-programmes-per-channel", () => WithStore((store, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            SeedSource(store, "s", "P", [("f", "cbc.ca", "CBC")],
                Enumerable.Range(0, 6).Select(i => ("cbc.ca", "Show " + i, i * 30, 30, (string?)null)).ToArray(), now);
            store.Db.Execute("UPDATE channels SET enabled=1");
            store.Db.Execute("INSERT INTO users(id,username,password_hash,created_ms) VALUES('u','u','x',0)");
            var service = new FindService(store);
            QueryCollection Q(params (string, string)[] pairs) => new(pairs.ToDictionary(p => p.Item1, p => new StringValues(p.Item2)));
            var from = now.ToUnixTimeMilliseconds().ToString(); var to = now.AddHours(4).ToUnixTimeMilliseconds().ToString();
            var list = service.Guide(Q(("fromUtcMs", from), ("toUtcMs", to)), "u");
            Require(list.Items.Single().Programmes.Count == 3, "list view should keep 3");
            var grid = service.Guide(Q(("fromUtcMs", from), ("toUtcMs", to), ("perChannel", "12")), "u");
            Require(grid.Items.Single().Programmes.Count >= 5, "grid got " + grid.Items.Single().Programmes.Count);
            try { service.Guide(Q(("fromUtcMs", from), ("toUtcMs", to), ("perChannel", "99")), "u"); throw new Exception("99 accepted"); }
            catch (FindException) { }
        }));
        yield return ("guide-is-in-the-order-of-the-channel-numbers", () => WithStore((store, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            var feeds = Enumerable.Range(0, 47).Select(i => ($"f{i}", $"key{i}", $"Station {(char)('Z' - i % 26)}{i}")).ToArray();
            SeedSource(store, "s", "P", feeds, feeds.Take(45).Select(f => (f.Item2, "Show", 0, 60, (string?)null)).ToArray(), now);
            store.Db.Execute("INSERT INTO users(id,username,password_hash,created_ms) VALUES('u','u','x',0)");
            // Three have a number; "10" comes after "9", and channels without one follow by name.
            foreach (var (id, number) in new[] { ("f5", "10"), ("f40", "9"), ("f12", "2.1") }) store.Db.Execute("INSERT INTO channel_numbers(channel_id,number) VALUES(?,?)", id, number);
            var service = new FindService(store);
            string[] All(string listings)
            {
                var names = new List<string>(); string? cursor = null;
                do
                {
                    var asked = new Dictionary<string, StringValues> { ["listings"] = listings };
                    if (cursor is not null) asked["cursor"] = cursor;
                    var page = service.Guide(new QueryCollection(asked), "u"); names.AddRange(page.Items.Select(x => x.Name)); cursor = page.NextCursor;
                } while (cursor is not null);
                return names.ToArray();
            }
            string[] Expected(int count) => new[] { feeds[12], feeds[40], feeds[5] }.Concat(feeds.Take(count).Where((_, i) => i is not (5 or 12 or 40)).OrderBy(f => f.Item3, StringComparer.OrdinalIgnoreCase)).Select(f => f.Item3).ToArray();
            Require(All("with").SequenceEqual(Expected(45)), "with listings: " + string.Join(",", All("with")));
            Require(All("all").SequenceEqual(Expected(47)), "all channels: " + string.Join(",", All("all")));
        }));
    }
}
