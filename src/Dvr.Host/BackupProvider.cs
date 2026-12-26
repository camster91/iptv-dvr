using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Dvr.Core;

namespace Dvr.Host;

internal sealed record BackupProviderRequest(string Name, string? PlaylistUrl, int Streams);

// A second IPTV account that is only opened when the main provider lets a recording down. Its channels never appear
// in the guide or on the Channels page, and its streams have their own limit next to the main provider's four.
internal static class BackupProvider
{
    // Stands in for a channel ID wherever a recording says where its picture came from.
    internal const string Channel = "backup-provider";
    internal const string PlaylistReference = "db:backup-provider-link", ListReference = "db:backup-provider-list";
    private const int MostCopies = 3;
    internal sealed record Entry(string Name, string Url);

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS backup_provider(id INTEGER PRIMARY KEY CHECK(id=1),name TEXT NOT NULL,streams INTEGER NOT NULL,checked_ms INTEGER,tried_ms INTEGER,error TEXT,
          channels INTEGER NOT NULL DEFAULT 0,status TEXT,expires_ms INTEGER,max_connections INTEGER,used_ms INTEGER,uses INTEGER NOT NULL DEFAULT 0);
        """);

    internal static object Report(DvrStore store) => store.Db.Query("SELECT * FROM backup_provider WHERE id=1").SingleOrDefault() is { } row
        ? new { configured = true, name = row["name"], streams = row["streams"], channels = row["channels"], checkedMs = row["checked_ms"], error = row["error"], expiresMs = row["expires_ms"], lastUsedMs = row["used_ms"], uses = row["uses"] }
        : new { configured = false };

    internal static object Save(DvrStore store, BackupProviderRequest request, bool allowLoopback)
    {
        var name = request.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 100 || name.Any(char.IsControl)) throw new FindException(422, "invalid-source-name");
        if (request.Streams is < 1 or > 4) throw new FindException(422, "backup-provider-streams-invalid");
        var known = store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM backup_provider)") == 1;
        var link = string.IsNullOrWhiteSpace(request.PlaylistUrl) ? null : request.PlaylistUrl.Trim();
        if (link is null && !known) throw new FindException(422, "playlist-not-configured");
        if (link is not null)
            try { InputPolicy.ParseSourceUrl(link, allowLoopback); }
            catch (ArgumentException ex) { throw new FindException(422, ex.Message); }
        if (link is not null && SharedWithMain(store, link)) throw new FindException(409, "backup-provider-same-account");
        store.Db.Transaction(() =>
        {
            if (link is not null)
            {
                Replace(store, PlaylistReference, link);
                store.Secrets.Delete(ListReference);
                // A new link is a new account: nothing known about the old one applies.
                store.Db.Execute("DELETE FROM backup_provider");
            }
            store.Db.Execute("INSERT INTO backup_provider(id,name,streams) VALUES(1,?,?) ON CONFLICT(id) DO UPDATE SET name=excluded.name,streams=excluded.streams", name, request.Streams);
        });
        return Report(store);
    }

    internal static object Remove(DvrStore store)
    {
        store.Db.Transaction(() =>
        {
            store.Secrets.Delete(PlaylistReference); store.Secrets.Delete(ListReference);
            store.Db.Execute("DELETE FROM backup_provider");
        });
        return Report(store);
    }

    // Secrets are written once, so a new value takes the place of the old one in the same transaction.
    private static void Replace(DvrStore store, string reference, string value)
    {
        store.Secrets.Delete(reference);
        store.Secrets.CommitPrepared(store.Secrets.PrepareDatabaseSecret(reference[3..], value));
    }

    // The main provider's own account as its backup would open streams on top of its four. Also asked each time a
    // backup is about to be used, because the main provider's link can change later.
    private static bool SharedWithMain(DvrStore store, string link)
    {
        foreach (var row in store.Db.Query("SELECT playlist_ref FROM sources WHERE playlist_ref IS NOT NULL"))
        {
            try { if (SameAccount(link, store.Secrets.Get((string)row["playlist_ref"]!))) return true; }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException) { }
        }
        return false;
    }

    // Providers have many addresses for one account, so the sign-in decides rather than the address.
    internal static bool SameAccount(string one, string other)
    {
        if (!Uri.TryCreate(one.Trim(), UriKind.Absolute, out var a) || !Uri.TryCreate(other.Trim(), UriKind.Absolute, out var b)) return false;
        if (a == b) return true;
        static (string? User, string? Password) SignIn(Uri link)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Query);
            string? Value(string key) => query.TryGetValue(key, out var value) && value.ToString() is { Length: > 0 } text ? text : null;
            return (Value("username"), Value("password"));
        }
        var (left, right) = (SignIn(a), SignIn(b));
        return left.User is not null && left.User == right.User && (left.Password == right.Password || a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase));
    }

    internal static int Streams(DvrStore store) => store.Db.Query("SELECT streams,max_connections FROM backup_provider WHERE id=1 AND channels>0").SingleOrDefault() is { } row
        && !SharedWithMain(store, store.Secrets.Get(PlaylistReference)) ? (int)Math.Min((long)row["streams"]!, row["max_connections"] as long? ?? 4) : 0;

    internal static async Task RefreshAsync(DvrStore store, CatalogImporter importer, bool allowLoopback, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            var link = store.Secrets.Get(PlaylistReference);
            var address = InputPolicy.ParseSourceUrl(link, allowLoopback);
            var entries = CatalogImporter.Entries(await importer.PlaylistText(address, ct)).Select(x => new Entry(x.Name, x.Url)).ToArray();
            if (entries.Length == 0) throw new InvalidOperationException("playlist-empty");
            var (account, _) = await ProviderWatch.AskAsync(address, allowLoopback, ct);
            var packed = Pack(entries);
            store.Db.Transaction(() =>
            {
                // Changed or removed while the list was downloading: that answer no longer counts.
                if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM backup_provider)") == 0 || store.Secrets.Get(PlaylistReference) != link) return;
                Replace(store, ListReference, packed);
                store.Db.Execute("UPDATE backup_provider SET checked_ms=?,tried_ms=?,error=NULL,channels=?,status=?,expires_ms=?,max_connections=?", now, now, entries.Length, account?.Status, account?.ExpiresMs, account?.MaxConnections);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not NativeSqliteException) { store.Db.Execute("UPDATE backup_provider SET tried_ms=?,error=?", now, ImportFailure.Code(ex)); }
    }

    private static string Pack(Entry[] entries)
    {
        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionLevel.Optimal)) JsonSerializer.Serialize(zip, entries);
        return Convert.ToBase64String(output.ToArray());
    }

    // The same station at the backup provider, best picture first. Empty when there is none.
    internal static IReadOnlyList<Uri> Copies(DvrStore store, string channelId, bool allowLoopback)
    {
        if (Streams(store) == 0 || store.Db.Scalar<string>("SELECT name FROM channels WHERE id=?", channelId) is not { } name) return [];
        using var zip = new GZipStream(new MemoryStream(Convert.FromBase64String(store.Secrets.Get(ListReference))), CompressionMode.Decompress);
        return Find(name, JsonSerializer.Deserialize<Entry[]>(zip) ?? []).Select(x =>
        {
            try { return InputPolicy.ParseSourceUrl(x.Url, allowLoopback); } catch (ArgumentException) { return null; }
        }).Where(x => x is not null).Select(x => x!).Distinct().Take(MostCopies).ToArray();
    }

    internal static IEnumerable<Entry> Find(string station, IEnumerable<Entry> entries)
    {
        var plain = GuideMatch.Exact(station);
        if (plain.Length == 0) return [];
        var country = GuideMatch.Country(station);
        // "UK: Gold" is not "US: Gold"; a list that names no country is taken at its word.
        return entries.Where(e => GuideMatch.Exact(e.Name) == plain && (country is null || GuideMatch.Country(e.Name) is not { } other || other == country))
            .OrderByDescending(e => country is not null && GuideMatch.Country(e.Name) == country).ThenByDescending(e => Picture(e.Name)).Take(MostCopies * 2);
    }

    private static int Picture(string name)
    {
        var words = name.ToUpperInvariant().Split([' ', '(', ')', '[', ']', '|', '-', ':'], StringSplitOptions.RemoveEmptyEntries);
        return words.Any(w => w is "4K" or "UHD" or "2160P") ? 4 : words.Any(w => w is "FHD" or "1080P" or "1080I") ? 3 : words.Any(w => w is "HD" or "720P") ? 2 : words.Contains("SD") ? 0 : 1;
    }

    internal static void Used(DvrStore store) => store.Db.Execute("UPDATE backup_provider SET used_ms=?,uses=uses+1", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    internal static IReadOnlyList<HealthWarning> Warnings(DvrStore store, DateTimeOffset utc)
    {
        if (store.Db.Query("SELECT * FROM backup_provider WHERE id=1").SingleOrDefault() is not { } row) return [];
        var now = utc.ToUnixTimeMilliseconds();
        if (row["expires_ms"] is long ends && ends < now + 7L * 86_400_000)
            return [new($"backup-provider-{(ends <= now ? "ended" : "ends")}-{ends}", false, ends <= now ? $"Your backup provider {row["name"]} has expired." : $"Your backup provider {row["name"]} ends within a week.")];
        if (row["error"] is not null && row["tried_ms"] is long tried && tried - (row["checked_ms"] as long? ?? 0) > 3L * 86_400_000)
            return [new("backup-provider-unreadable", false, $"Your backup provider {row["name"]} can't be reached. Check its link in Settings.")];
        return [];
    }
}

internal sealed class BackupProviderWorker(DvrStore store, CatalogImporter importer, ILogger<BackupProviderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var admission = store.Activity.TryEnter(out _);
                    if (admission is null) continue;
                    // Right after it is set up, then daily; an hour after a failure.
                    if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM backup_provider WHERE tried_ms IS NULL OR tried_ms<=?-CASE WHEN error IS NULL THEN 86400000 ELSE 3600000 END)",
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) == 1)
                        await BackupProvider.RefreshAsync(store, importer, ProviderFeed.Fixture, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning("Backup provider check failed {Type}", ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
