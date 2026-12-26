using System.ComponentModel;
using System.Security.Cryptography;

namespace Dvr.Host;

// Providers change their links: a new password, a new server, or channels shuffled to other numbers. The link is
// how a channel is normally recognised, so without this every change would look like a new station and leave its
// bookings, series and favourites behind on the old one. A channel is only carried over when exactly one old
// channel and exactly one new entry fit each other.
internal static class FeedRelink
{
    private sealed record Old(string Id, string Name, string? Guide, string? Stream);

    // Playlist address -> the existing channel it now belongs to. Channels still found at their own link are left out.
    internal static IReadOnlyDictionary<string, string> Find(DvrStore store, CatalogImporter.M3uItem[] entries,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> channels, Func<string, string?> known, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (channels.Count == 0) return result;
        var byId = channels.ToDictionary(row => (string)row["id"]!, StringComparer.Ordinal);
        var settled = new HashSet<string>(StringComparer.Ordinal);
        var open = new List<CatalogImporter.M3uItem>();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (known(entry.Url) is not { } id || !byId.TryGetValue(id, out var row)) open.Add(entry);
            // The link now carries another station: both its guide listing and its name changed.
            else if (Guide(row) is { Length: > 0 } was && entry.GuideId is { Length: > 0 } now && was != now &&
                (string)row["guide_override_state"]! == "provider" && GuideMatch.Exact((string)row["name"]!) != GuideMatch.Exact(entry.Name)) open.Add(entry);
            else settled.Add(id);
        }
        if (open.Count == 0 || settled.Count == byId.Count) return result;

        var wanted = store.Db.Query("SELECT DISTINCT channel_id FROM jobs WHERE state='scheduled' UNION SELECT channel_id FROM series_rules WHERE enabled=1 UNION SELECT channel_id FROM series_subscriptions")
            .Select(row => (string)row["channel_id"]!).ToHashSet(StringComparer.Ordinal);
        var lost = new List<Old>();
        foreach (var (id, row) in byId)
        {
            ct.ThrowIfCancellationRequested();
            if (settled.Contains(id) || (string)row["catalog_state"]! != "active" && !wanted.Contains(id)) continue;
            string? stream = null;
            try { stream = StreamNumber(store.Secrets.Get((string)row["stream_ref"]!)); }
            catch (Exception ex) when (ex is IOException or Win32Exception or CryptographicException or FormatException or InvalidOperationException && ex is not NativeSqliteException) { }
            lost.Add(new(id, (string)row["name"]!, Guide(row), stream));
        }

        // The strongest proof first. Each step only looks at what the earlier ones left over.
        Match(o => o.Stream is null || string.IsNullOrEmpty(o.Guide) ? null : $"{o.Stream}\n{o.Guide}", e => StreamNumber(e.Url) is { } n && e.GuideId is { Length: > 0 } g ? $"{n}\n{g}" : null);
        Match(o => o.Stream is null ? null : $"{o.Stream}\n{Name(o.Name)}", e => StreamNumber(e.Url) is { } n ? $"{n}\n{Name(e.Name)}" : null);
        Match(o => string.IsNullOrEmpty(o.Guide) ? null : $"{o.Guide}\n{Name(o.Name)}", e => string.IsNullOrEmpty(e.GuideId) ? null : $"{e.GuideId}\n{Name(e.Name)}");
        Match(o => string.IsNullOrEmpty(o.Guide) || Plain(o.Name) is not { } p ? null : $"{o.Guide}\n{p}", e => string.IsNullOrEmpty(e.GuideId) || Plain(e.Name) is not { } p ? null : $"{e.GuideId}\n{p}");
        // Without a listing on either side the full name is all there is.
        Match(o => string.IsNullOrEmpty(o.Guide) ? Name(o.Name) : null, e => string.IsNullOrEmpty(e.GuideId) ? Name(e.Name) : null);

        // Nothing better turned up: the channel stays with its own link.
        return result.Where(pair => known(pair.Key) != pair.Value).ToDictionary(StringComparer.Ordinal);

        void Match(Func<Old, string?> oldKey, Func<CatalogImporter.M3uItem, string?> newKey)
        {
            var before = lost.Select(o => (Key: oldKey(o), Item: o)).Where(x => x.Key is not null).ToLookup(x => x.Key!, x => x.Item, StringComparer.Ordinal);
            var after = open.Select(e => (Key: newKey(e), Item: e)).Where(x => x.Key is not null).ToLookup(x => x.Key!, x => x.Item, StringComparer.Ordinal);
            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in before)
            {
                ct.ThrowIfCancellationRequested();
                if (group.Count() != 1 || after[group.Key].Count() != 1) continue;
                result[after[group.Key].Single().Url] = group.Single().Id;
                taken.Add(group.Single().Id);
            }
            if (taken.Count == 0) return;
            lost.RemoveAll(o => taken.Contains(o.Id));
            open.RemoveAll(e => result.ContainsKey(e.Url));
        }
    }

    private static string? Guide(IReadOnlyDictionary<string, object?> row) => row["suggested_guide_key"] as string ?? row["guide_key"] as string;
    private static string Name(string name) => name.Trim().ToUpperInvariant();
    private static string? Plain(string name) => GuideMatch.Exact(name) is { Length: > 0 } plain ? plain : null;

    // "https://host/live/user/password/12345.ts" is stream 12345, whoever is asking and wherever it is served.
    internal static string? StreamNumber(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var last = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
        return last.Length is > 0 and <= 20 && last.All(char.IsAsciiDigit) ? last : null;
    }
}
