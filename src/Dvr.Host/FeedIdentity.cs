using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Dvr.Host;

internal static class FeedIdentity
{
    internal const string Kind = "exact-url-v1";
    internal sealed record Feed(string Id, string SourceKey, string Digest, string? GuideKey,
        string OverrideState, CatalogImporter.M3uItem[] Presentations, SecretStore.PreparedSecret? Secret, string? AssignedGuide = null, string? ArchiveDigest = null, bool Relinked = false)
    {
        // The listing the owner matched to this channel wins over whatever the provider sent.
        internal string? ProviderGuide => AssignedGuide ?? Presentations[0].GuideId;
    }
    internal sealed record Plan(long Generation, Feed[] Feeds);

    internal static string ParserKey(string url) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));

    internal static string Digest(byte[] key, string sourceId, string url)
    {
        using var input = new MemoryStream();
        Span<byte> size = stackalloc byte[4];
        foreach (var value in new[] { Kind, sourceId, url })
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            try
            {
                BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
                input.Write(size); input.Write(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        var payload = input.ToArray();
        try { return Convert.ToHexString(HMACSHA256.HashData(key, payload)); }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            if (input.TryGetBuffer(out var buffer)) CryptographicOperations.ZeroMemory(buffer.AsSpan());
        }
    }

    // Caller holds the source gate. This method performs no catalogue writes.
    internal static Plan Prepare(DvrStore store, string sourceId, CatalogImporter.M3uItem[] items, CancellationToken ct)
    {
        var groups = items.GroupBy(x => x.Url, StringComparer.Ordinal).ToArray();
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            // Missing and supplied guide assignments are also contradictory presentations.
            if (group.Select(x => x.GuideId).Distinct(StringComparer.Ordinal).Skip(1).Any())
                throw new InvalidOperationException("feed-guide-ambiguous");
        }
        var existing = store.Db.Query("SELECT * FROM channels WHERE source_id=?", sourceId);
        var byId = existing.ToDictionary(x => (string)x["id"]!, StringComparer.Ordinal);
        var aliases = store.Db.Query("SELECT identity_digest,channel_id FROM feed_identity_aliases WHERE source_id=? AND identity_kind=?", sourceId, Kind)
            .ToDictionary(x => (string)x["identity_digest"]!, x => (string)x["channel_id"]!, StringComparer.Ordinal);
        var accepted = GuideMatch.Accepted(store.Db, sourceId);
        var blocks = TimeBlocks.Assigned(store.Db, sourceId);
        var aliasedIds = aliases.Values.ToHashSet(StringComparer.Ordinal);
        var legacyUrls = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in existing)
        {
            ct.ThrowIfCancellationRequested();
            var id = (string)row["id"]!;
            if (aliasedIds.Contains(id)) continue;
            string url;
            try { url = store.Secrets.Get((string)row["stream_ref"]!); }
            catch (Exception ex) when (ex is not NativeSqliteException &&
                (ex is IOException or System.ComponentModel.Win32Exception or CryptographicException or FormatException or InvalidOperationException))
            { throw new InvalidOperationException("feed-legacy-secret-unavailable"); }
            if (!legacyUrls.TryGetValue(url, out var claims)) legacyUrls[url] = claims = [];
            claims.Add(id);
        }
        var key = store.Secrets.GetCatalogIdentityKey(store.Db.Scalar<long>("SELECT COUNT(*) FROM feed_identity_aliases") == 0);
        try
        {
            var relinks = FeedRelink.Find(store, groups.Select(g => g.First()).ToArray(), existing,
                url => aliases.TryGetValue(Digest(key, sourceId, url), out var known) ? known
                    : legacyUrls.TryGetValue(url, out var old) && old.Count == 1 ? old[0] : null, ct);
            var moved = relinks.Values.ToHashSet(StringComparer.Ordinal);
            var feeds = new List<Feed>();
            var selected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                var digest = Digest(key, sourceId, group.Key);
                aliases.TryGetValue(digest, out var id);
                legacyUrls.TryGetValue(group.Key, out var claims);
                var relinked = relinks.TryGetValue(group.Key, out var station);
                if (relinked) { id = station; claims = null; }
                else if (id is not null && moved.Contains(id) || claims is { Count: 1 } && moved.Contains(claims[0])) { id = null; claims = null; }
                if (claims is { Count: > 1 } || (id is not null && claims is { Count: > 0 } && claims.Any(x => x != id)))
                    throw new InvalidOperationException("feed-identity-ambiguous");
                id ??= claims?.SingleOrDefault();
                IReadOnlyDictionary<string, object?>? old = null;
                if (id is not null)
                {
                    if (!byId.TryGetValue(id, out old) || !selected.Add(id))
                        throw new InvalidOperationException("feed-identity-ambiguous");
                }
                var presentations = group.Distinct().ToArray();
                var first = presentations[0];
                var state = old?["guide_override_state"] as string ?? "provider";
                var assigned = id is null ? null : Assigned(id, first.GuideId, accepted, blocks);
                var guide = state == "provider" ? assigned ?? first.GuideId : old?["guide_key"] as string;
                SecretStore.PreparedSecret? secret = null;
                if (id is null || relinked)
                {
                    id ??= Guid.NewGuid().ToString("N");
                    selected.Add(id);
                    secret = store.Secrets.PrepareDatabaseSecret("stream-" + Guid.NewGuid().ToString("N"), group.Key);
                }
                feeds.Add(new Feed(id, old?["source_key"] as string ?? Guid.NewGuid().ToString("N"), digest, guide, state, presentations, secret, assigned, Relinked: relinked));
            }
            return new Plan(checked(store.Db.Scalar<long>("SELECT catalog_generation FROM sources WHERE id=?", sourceId) + 1), feeds.ToArray());
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // A booked block comes first; an accepted match takes over on the next update after it.
    private static string? Assigned(string id, string? provided, IReadOnlyDictionary<string, string> accepted, IReadOnlyDictionary<string, (string Key, bool Booked)> blocks)
    {
        var blocked = blocks.TryGetValue(id, out var block);
        if (blocked && block.Booked) return block.Key;
        return accepted.TryGetValue(id, out var match) ? match : blocked && string.IsNullOrEmpty(provided) ? block.Key : null;
    }

    // Time blocks can be opened and booked while a guide comes in, after the plan was made. This puts them in it.
    internal static Plan WithBlocks(NativeSqlite db, string sourceId, Plan plan)
    {
        var accepted = GuideMatch.Accepted(db, sourceId);
        var blocks = TimeBlocks.Assigned(db, sourceId);
        return plan with { Feeds = plan.Feeds.Select(feed =>
        {
            if (!blocks.ContainsKey(feed.Id) || feed.OverrideState != "provider") return feed;
            var assigned = Assigned(feed.Id, feed.Presentations[0].GuideId, accepted, blocks);
            return feed with { AssignedGuide = assigned, GuideKey = assigned ?? feed.Presentations[0].GuideId };
        }).ToArray() };
    }

    internal static void EnableUntouchedImports(NativeSqlite db)
    {
        // Channel changes increment the version. Preserve older feed choices whose history is unclear.
        db.Execute("""
            UPDATE channels SET enabled=1, version=version+1
            WHERE enabled=0 AND version=1 AND catalog_state='active' AND identity_version>0
              AND guide_override_state='provider'
              AND EXISTS (
                SELECT 1 FROM sources
                WHERE sources.id=channels.source_id AND sources.enabled=1
                  AND sources.catalog_generation=channels.last_seen_generation
              )
            """);
    }

    // Transaction-free helper: publication owns the single outer transaction.
    internal static void Publish(DvrStore store, string sourceId, Plan plan, CancellationToken ct)
    {
        var db = store.Db;
        if (!db.IsInTransaction) throw new InvalidOperationException("catalog-transaction-required");
        db.Execute("UPDATE channels SET catalog_state=CASE WHEN identity_version=0 THEN 'legacy-unresolved' ELSE 'orphan' END WHERE source_id=?", sourceId);
        // A channel that moved to a new link gives up its old one before anything else can claim it.
        foreach (var feed in plan.Feeds.Where(f => f.Relinked))
        {
            var old = db.Scalar<string>("SELECT stream_ref FROM channels WHERE id=? AND source_id=?", feed.Id, sourceId);
            db.Execute("DELETE FROM feed_identity_aliases WHERE source_id=? AND identity_kind=? AND (channel_id=? OR identity_digest=?)", sourceId, Kind, feed.Id, feed.Digest);
            store.Secrets.CommitPrepared(feed.Secret!);
            db.Execute("UPDATE channels SET stream_ref=? WHERE id=? AND source_id=?", feed.Secret!.Reference, feed.Id, sourceId);
            if (old?.StartsWith("db:", StringComparison.Ordinal) == true) store.DeleteSecretIfUnreferenced(old);
        }
        foreach (var feed in plan.Feeds)
        {
            ct.ThrowIfCancellationRequested();
            var first = feed.Presentations[0];
            if (feed.Secret is not null && !feed.Relinked)
            {
                store.Secrets.CommitPrepared(feed.Secret);
                db.Execute("INSERT INTO channels(id,source_id,source_key,guide_key,suggested_guide_key,guide_override_state,name,stream_ref,enabled,version,catalog_state,last_seen_generation,identity_version) VALUES(?,?,?,?,?,'provider',?,?,1,1,'active',?,1)",
                    feed.Id, sourceId, feed.SourceKey, feed.GuideKey, feed.ProviderGuide, first.Name, feed.Secret.Reference, plan.Generation);
            }
            else
                db.Execute("UPDATE channels SET name=?,suggested_guide_key=?,guide_key=CASE WHEN guide_override_state='provider' THEN ? ELSE guide_key END,catalog_state='active',last_seen_generation=?,identity_version=1,version=version+1 WHERE id=? AND source_id=?",
                    first.Name, feed.ProviderGuide, feed.ProviderGuide, plan.Generation, feed.Id, sourceId);
            db.Execute("INSERT INTO feed_identity_aliases(source_id,identity_kind,identity_digest,channel_id) VALUES(?,?,?,?) ON CONFLICT(source_id,identity_kind,identity_digest) DO NOTHING", sourceId, Kind, feed.Digest, feed.Id);
            if (first.Number is { Length: > 0 } number)
                db.Execute("INSERT INTO channel_numbers(channel_id,number) VALUES(?,?) ON CONFLICT(channel_id) DO UPDATE SET number=excluded.number", feed.Id, number);
            else if (feed.Secret is null || feed.Relinked) db.Execute("DELETE FROM channel_numbers WHERE channel_id=?", feed.Id);
            foreach (var item in feed.Presentations)
            {
                ct.ThrowIfCancellationRequested();
                var presentation = System.Text.Json.JsonSerializer.Serialize(new string?[] { item.GuideId, item.Name, item.GroupTitle, item.Language, item.AdvertisedQuality });
                db.Execute("INSERT INTO feed_presentations(id,source_id,channel_id,name,guide_key,group_title,language,advertised_quality,presentation_key,generation) VALUES(?,?,?,?,?,?,?,?,?,?) ON CONFLICT(channel_id,presentation_key) DO UPDATE SET generation=excluded.generation",
                    Guid.NewGuid().ToString("N"), sourceId, feed.Id, item.Name, item.GuideId, item.GroupTitle, item.Language, item.AdvertisedQuality, presentation, plan.Generation);
            }
        }
    }
}
