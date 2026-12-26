using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Dvr.Core;

namespace Dvr.Host;

internal sealed class CatalogImporter(DvrStore store, SchedulingService scheduler, IConfiguration config,
    Func<Uri, bool, TimeSpan, CancellationToken, Task<HttpClient>>? metadataClientFactory = null,
    ILogger<CatalogImporter>? logger = null)
{
    internal sealed record LastAttempt(long At, int Candidates, int Parsed, string? Error);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,LastAttempt> recent = new();
    internal LastAttempt? Since(string id,long tick) =>
        recent.TryGetValue(id,out var result) && result.At >= tick ? result : null;
    internal ImportResult LegacyCounts(LastAttempt attempt) =>
        new(attempt.Candidates,attempt.Parsed,store.Db.Scalar<long>("SELECT COUNT(*) FROM programmes"));

    private readonly bool allowLoopback = bool.TryParse(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"), out var env) ? env : config.GetValue("Dvr:AllowSyntheticLoopback", false);

    public async Task<ImportResult> ImportAsync(string sourceId, CancellationToken cancellationToken)
    {
        using var sourceLock = await store.LockSourceForUpdateAsync(sourceId, cancellationToken);
        PublicationResult publication;
        try { publication = await ImportLockedAsync(sourceId, cancellationToken, includeLegacyCount: true); }
        catch (Exception ex)
        {
            // Still inside the source lock: a later successful import cannot be overwritten.
            store.Db.Execute("UPDATE sources SET last_import_error=? WHERE id=?", ImportFailure.Code(ex), sourceId);
            throw;
        }
        return publication.LegacyResult!;
    }

    internal async Task<LocalMcpImportReceipt> ImportForLocalMcpAsync(string sourceId, long expectedVersion, CancellationToken cancellationToken)
    {
        if (!LocalMcpMetadataService.ValidSourceId(sourceId))
            throw new LocalMcpMetadataException(422, "provider-id-invalid");
        if (expectedVersion <= 0)
            throw new LocalMcpMetadataException(422, "provider-version-invalid");
        cancellationToken.ThrowIfCancellationRequested();
        // This preliminary existence check only bounds unknown-ID gate allocation.
        if (store.Db.Scalar<long>("SELECT COUNT(*) FROM sources WHERE id=?", sourceId) == 0)
            throw new LocalMcpMetadataException(404, "provider-not-found");

        using var sourceLock = await store.LockSourceForUpdateAsync(sourceId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var source = store.Db.Query("SELECT enabled,version FROM sources WHERE id=?", sourceId).SingleOrDefault()
            ?? throw new LocalMcpMetadataException(404, "provider-not-found");
        if ((long)source["enabled"]! != 1)
            throw new LocalMcpMetadataException(409, "provider-disabled");
        if ((long)source["version"]! != expectedVersion)
            throw new LocalMcpMetadataException(409, "provider-version-changed");
        cancellationToken.ThrowIfCancellationRequested();

        // Admission failures above never enter legacy import error accounting.
        PublicationResult publication;
        try { publication = await ImportLockedAsync(sourceId, cancellationToken, includeLegacyCount: false); }
        catch (Exception ex)
        {
            store.Db.Execute("UPDATE sources SET last_import_error=? WHERE id=?", ImportFailure.Code(ex), sourceId);
            throw;
        }

        // COMMIT has returned successfully; use the receipt captured inside publication.
        // No post-commit cancellation check: elapsed time cannot undo publication.
        return publication.Receipt;
    }

    internal async Task<LocalMcpImportReceipt> ImportForMachineActorAsync(
        MachineControlActor actor, string sourceId, long expectedVersion, CancellationToken cancellationToken, string? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!LocalMcpMetadataService.ValidSourceId(sourceId))
            throw new LocalMcpMetadataException(422, "provider-id-invalid");
        if (expectedVersion <= 0)
            throw new LocalMcpMetadataException(422, "provider-version-invalid");
        cancellationToken.ThrowIfCancellationRequested();
        var authority = new MachineImportAuthority(actor, expectedVersion, sessionId);
        try
        {
            // Authorize even the missing-source result before allocating a retained gate.
            store.Db.Transaction(() => { RequireMachineSource(sourceId, authority, false); });
            using var sourceLock = await store.LockSourceForUpdateAsync(sourceId, cancellationToken);
            // The private kernel performs admission under the native transaction after this wait.
            // Deliberately omit machine failure accounting: native transaction exceptions do
            // not establish a safe rollback boundary for subsequent SQL or secret cleanup.
            var publication = await ImportLockedAsync(sourceId, cancellationToken, false, authority);
            return publication.Receipt;
        }
        catch (NativeSqliteException ex)
        {
            logger?.LogWarning("Machine guide import native failure ({Message})", ex.Message);
            // No follow-on SQL, failure accounting, or compensating secret deletion.
            throw new LibraryCommandOutcomeUnknown();
        }
    }

    private sealed record MachineImportAuthority(MachineControlActor Actor, long ExpectedVersion, string? SessionId);

    private IReadOnlyDictionary<string, object?> RequireMachineSource(
        string sourceId, MachineImportAuthority authority, bool admission = true)
    {
        authority.Actor.RequireCurrent(store);
        if (authority.SessionId is { } session)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sessions WHERE id=? AND user_id=? AND revoked_ms IS NULL AND idle_expires_ms>? AND absolute_expires_ms>?)",
                session,authority.Actor.UserId,now,now) == 0) throw new LibraryCommandRefusal(401,"session-expired");
        }
        var source = store.Db.Query("SELECT id,enabled,version,playlist_ref,epg_ref FROM sources WHERE id=? COLLATE BINARY", sourceId).SingleOrDefault();
        if (source is null || source["id"] is not string id || !string.Equals(id, sourceId, StringComparison.Ordinal))
            throw new LibraryCommandRefusal(404, "provider-not-found");
        if (!admission) return source;
        if (source["enabled"] is not long enabled || enabled != 1)
            throw new LibraryCommandRefusal(409, "provider-disabled");
        if (source["version"] is not long version || version != authority.ExpectedVersion)
            throw new LibraryCommandRefusal(409, "provider-version-changed");
        if (version == long.MaxValue)
            throw new LibraryCommandRefusal(409, "provider-version-changed");
        return source;
    }

    private readonly record struct PublicationResult(ImportResult? LegacyResult, LocalMcpImportReceipt Receipt, int Candidates, int Parsed);

    private async Task<PublicationResult> ImportLockedAsync(string sourceId, CancellationToken cancellationToken, bool includeLegacyCount,
        MachineImportAuthority? authority = null)
    {
        try
        {
            var result = await ImportAndPublishAsync(sourceId,cancellationToken,includeLegacyCount,authority);
            recent[sourceId] = new(System.Diagnostics.Stopwatch.GetTimestamp(),result.Candidates,result.Parsed,null);
            return result;
        }
        catch (Exception ex) when (ex is not LibraryCommandRefusal && ex.Message != "source-not-found")
        {
            var code = ex is LibraryCommandOutcomeUnknown ? "machine-command-outcome-unknown" :
                ex is OperationCanceledException ? "metadata-refresh-cancelled" : ImportFailure.Code(ex);
            recent[sourceId] = new(System.Diagnostics.Stopwatch.GetTimestamp(),0,0,code);
            throw;
        }
    }

    private async Task<PublicationResult> ImportAndPublishAsync(string sourceId,CancellationToken cancellationToken,
        bool includeLegacyCount,MachineImportAuthority? authority)
    {
        var source = authority is null
            ? store.Db.Query("SELECT playlist_ref,epg_ref FROM sources WHERE id=?", sourceId).SingleOrDefault() ?? throw new InvalidOperationException("source-not-found")
            : store.Db.Transaction(() =>
            {
                var admitted = RequireMachineSource(sourceId, authority);
                cancellationToken.ThrowIfCancellationRequested();
                return admitted;
            });
        var playlistRef = source["playlist_ref"] as string ?? throw new InvalidOperationException("playlist-not-configured");
        var epgRef = source["epg_ref"] as string ?? throw new InvalidOperationException("epg-not-configured");
        var playlistUri = InputPolicy.ParseSourceUrl(store.Secrets.Get(playlistRef), allowLoopback);
        var epgUri = InputPolicy.ParseSourceUrl(store.Secrets.Get(epgRef), allowLoopback);

        Action? dispatchAuthority = null;
        if (authority is not null)
            dispatchAuthority = () => store.Db.Transaction(() =>
            {
                RequireMachineSource(sourceId, authority);
                cancellationToken.ThrowIfCancellationRequested();
            });

        var playlist = await GetBoundedString(playlistUri, 128 * 1024 * 1024, cancellationToken, dispatchAuthority);
        var candidates = Entries(playlist);
        if (candidates.Length == 0) throw new InvalidOperationException("playlist-empty");
        cancellationToken.ThrowIfCancellationRequested();
        var blocks = TimeBlocks.State(store.Db, sourceId);
        var plan = authority is null
            ? FeedIdentity.Prepare(store, sourceId, candidates, cancellationToken)
            : store.Db.Transaction(() =>
            {
                RequireMachineSource(sourceId, authority);
                cancellationToken.ThrowIfCancellationRequested();
                // Prepare may initialize the persistent native identity singleton.
                // The current-authority transaction covers that effect; it cannot undo it.
                return FeedIdentity.Prepare(store, sourceId, candidates, cancellationToken);
            });
        var relevant = plan.Feeds.Select(x => x.GuideKey).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToHashSet(StringComparer.Ordinal);
        GuideItem[] guide;
        string? mainError = null;
        var stations = new GuideMatch.Stations();
        var backups = BackupGuides.Any(store, sourceId);
        try
        {
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            budget.CancelAfter(TimeSpan.FromMinutes(30));
            try
            {
                try
                {
                    guide = await ReadMetadata(epgUri, GuideMaximum, budget.Token,
                        stream => ParseXmlTvAsync(stream, relevant, budget.Token, stations: stations), dispatchAuthority);
                }
                catch (XmlException ex) when (IsIncompleteXml(ex))
                {
                    // Some providers truncate their compressed response. Try an
                    // uncompressed transfer once within the same import budget.
                    guide = await ReadMetadata(epgUri, GuideMaximum, budget.Token,
                        stream => ParseXmlTvAsync(stream, relevant, budget.Token, stations: stations), dispatchAuthority, identityEncoding: true);
                }
            }
            catch (XmlException ex)
            {
                logger?.LogWarning("Guide XML rejected at line {Line}, column {Column}, category {Category}",
                    ex.LineNumber, ex.LinePosition, DescribeXmlFailure(ex));
                if (IsIncompleteXml(ex)) throw new InvalidOperationException("guide-incomplete-xml", ex);
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("guide-processing-timeout");
            }
        }
        if (NearlyEmpty(sourceId, guide, relevant)) throw new InvalidOperationException("guide-nearly-empty");
        }
        // With a backup guide the update goes on: from what was known, plus whatever the backup has.
        catch (Exception ex) when (backups && !cancellationToken.IsCancellationRequested && ex is not (LibraryCommandRefusal or LibraryCommandOutcomeUnknown or NativeSqliteException or LocalMcpMetadataException))
        {
            mainError = ImportFailure.Code(ex);
            logger?.LogWarning("The provider's guide could not be read ({Code}); using backup guides", mainError);
            guide = BackupGuides.Kept(store.Db, sourceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        if (stations.Until is { } until) logger?.LogWarning("The guide has more programmes than fit; keeping those before {Until:u}", until);
        var listed = stations.Useful();
        if (listed.Count == 0) listed = store.Db.Query("SELECT guide_key,name FROM guide_stations WHERE source_id=?", sourceId).Select(r => new GuideMatch.Station((string)r["guide_key"]!, (string)r["name"]!)).ToArray();
        var extra = backups ? await BackupGuides.ReadAsync(store, sourceId, plan, listed, allowLoopback, (uri, file, token) => ReadMetadata(uri, BackupGuideMaximum, token, async stream =>
        {
            await using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
            await stream.CopyToAsync(output, token);
            return true;
        }, dispatchAuthority), cancellationToken) : [];
        if (mainError is not null && extra.Count == 0) throw new InvalidOperationException(mainError);
        var merged = GuideMerge.Combine(guide, extra.Select(x => (x.Id, x.Items)).ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cancellationToken);
        guide = merged.Items;
        // A channel the provider left without listings can be matched to a station only the backup guide has.
        var ownKeys = listed.Select(x => x.Key).Concat(relevant).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var offered = listed.Concat(extra.SelectMany(x => x.Stations).Where(x => !ownKeys.Contains(x.Key))).Distinct().Take(GuideMatch.MaximumStations).ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        if (authority is not null)
            store.Db.Transaction(() =>
            {
                RequireMachineSource(sourceId, authority);
                cancellationToken.ThrowIfCancellationRequested();
            });
        var publishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var canonical = GuideCatalog.Stage(TimeBlocks.AddTo(store.Db, sourceId, plan, guide, publishedAt), cancellationToken);
        using var streamLock = await store.LockStreamsAsync(sourceId, cancellationToken);
        // From here on nobody can open or book a time block. One that was while the guide came in still has to go in.
        if (TimeBlocks.State(store.Db, sourceId) != blocks)
        {
            plan = FeedIdentity.WithBlocks(store.Db, sourceId, plan);
            canonical = GuideCatalog.Stage(TimeBlocks.AddTo(store.Db, sourceId, plan, guide, publishedAt), cancellationToken);
        }
        // Transaction<T> returns the captured objects only after COMMIT succeeds.
        var publicationStarted = false;
        try
        {
        return store.Db.Transaction(() =>
        {
            if (authority is not null) RequireMachineSource(sourceId, authority);
            cancellationToken.ThrowIfCancellationRequested();
            // Once writes begin, any exception has an uncertain native outcome.
            publicationStarted = true;
            FeedIdentity.Publish(store, sourceId, plan, cancellationToken);
            GuideCatalog.Publish(store.Db, sourceId, plan, canonical, publishedAt, cancellationToken);
            TimeBlocks.Retire(store.Db, sourceId, publishedAt);
            GuideMatch.SaveStations(store.Db, sourceId, offered, cancellationToken);
            BackupGuides.Save(store.Db, sourceId, merged, mainError, publishedAt);
            GuideCollisionGuard.Rebuild(store.Db,sourceId,plan.Generation,cancellationToken);
            BookingMoves.Follow(store.Db, sourceId, publishedAt);
            scheduler.MaterializeSourceInTransaction(sourceId, publishedAt, cancellationToken);
            var legacyResult = includeLegacyCount
                ? new ImportResult(candidates.Length, guide.Length, store.Db.Scalar<long>("SELECT COUNT(*) FROM programmes"))
                : null;
            cancellationToken.ThrowIfCancellationRequested();
            if (authority is null)
                store.Db.Execute("UPDATE sources SET last_import_ms=?,last_import_error=NULL,catalog_generation=?,version=version+1 WHERE id=?", publishedAt, plan.Generation, sourceId);
            else
            {
                var nextVersion = checked(authority.ExpectedVersion + 1);
                var changed = store.Db.Execute("UPDATE sources SET last_import_ms=?,last_import_error=NULL,catalog_generation=?,version=? WHERE id=? COLLATE BINARY AND enabled=1 AND version=?",
                    publishedAt, plan.Generation, nextVersion, sourceId, authority.ExpectedVersion);
                if (changed != 1) throw new InvalidOperationException("provider-publication-cas-failed");
            }
            var published = store.Db.Query("SELECT id,version,last_import_ms FROM sources WHERE id=?", sourceId).Single();
            var receipt = new LocalMcpImportReceipt((string)published["id"]!,
                (long)published["version"]!, (long)published["last_import_ms"]!, true);
            return new PublicationResult(legacyResult, receipt,candidates.Length,guide.Length);
        });
        }
        catch (Exception ex) when (authority is not null && publicationStarted)
        {
            logger?.LogWarning("Guide publication failed after writes began ({Type}: {Message})", ex.GetType().Name, ex.Message);
            // No follow-on SQL, failure accounting, or compensating secret deletion.
            throw new LibraryCommandOutcomeUnknown();
        }
    }

    // A provider in trouble sends a guide that is in order but has next to nothing in it. The one from before is worth more,
    // until it runs out: only what is still to come counts, so a guide that really got smaller is taken after some days.
    private bool NearlyEmpty(string sourceId, GuideItem[] guide, HashSet<string> relevant)
    {
        var now = DateTimeOffset.UtcNow;
        var had = BackupGuides.Kept(store.Db, sourceId, now.ToUnixTimeMilliseconds()).Count(x => relevant.Contains(x.Channel));
        var has = guide.Count(x => x.End > now);
        return has == 0 ? had > 0 : had >= 50 && has < had / 5;
    }

    // Guides are read as they come in and only our own stations are kept, so the size of the file hardly matters.
    // What has to fit in memory is one programme at a time. The total only stops a file that never ends.
    internal const long GuideMaximum = 16L * 1024 * 1024 * 1024;
    internal const long GuideItemMaximum = 32L * 1024 * 1024;
    // Backup guides are saved to disk first.
    private const long BackupGuideMaximum = 2L * 1024 * 1024 * 1024;

    internal Task<string> PlaylistText(Uri uri, CancellationToken ct) => GetBoundedString(uri, 128 * 1024 * 1024, ct);

    private Task<string> GetBoundedString(Uri uri, int max, CancellationToken ct, Action? dispatchAuthority = null) =>
        ReadMetadata(uri, max, ct, async stream =>
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 8192, true);
            return await reader.ReadToEndAsync(ct);
        }, dispatchAuthority);

    private async Task<T> ReadMetadata<T>(Uri uri, long max, CancellationToken ct, Func<Stream, Task<T>> consume,
        Action? dispatchAuthority = null, bool identityEncoding = false)
    {
        Func<Uri, bool, TimeSpan, CancellationToken, Task<HttpClient>> createClient = metadataClientFactory ?? SafeHttp.CreateAsync;
        using var client = await createClient(uri, allowLoopback, Timeout.InfiniteTimeSpan, ct);
        ct.ThrowIfCancellationRequested();
        dispatchAuthority?.Invoke();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (identityEncoding) request.Headers.AcceptEncoding.ParseAdd("identity, gzip;q=0, deflate;q=0");
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(TimeSpan.FromSeconds(20));
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException("metadata-header-timeout"); }
        using (response)
        {
            response.EnsureSuccessStatusCode();
            // Redirects remain disabled. Reject all non-success statuses, including 3xx.
            if (response.Content.Headers.ContentLength > max) throw new InvalidOperationException("metadata-too-large");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            using var bounded = new BoundedMetadataStream(input, max, ct);
            return await consume(bounded);
        }
    }

    internal static async Task<GuideItem[]> ParseXmlTvAsync(Stream stream, HashSet<string> relevant, CancellationToken ct, int maximumProgrammes = 500_000, GuideMatch.Stations? stations = null)
    {
        using var raw = new BoundedMetadataStream(stream, GuideMaximum, ct);
        var prefix = new byte[2];
        var count = await raw.ReadAtLeastAsync(prefix.AsMemory(), prefix.Length, false, ct);
        using var replay = new BoundedMetadataStream(raw, GuideMaximum, ct, prefix: prefix.AsMemory(0, count));
        if (count != 2 || prefix[0] != 0x1f || prefix[1] != 0x8b)
            return await ParseXmlTvDocumentAsync(replay, relevant, ct, maximumProgrammes, stations);

        using var gzip = new GZipStream(replay, CompressionMode.Decompress, leaveOpen: true);
        try { return await ParseXmlTvDocumentAsync(gzip, relevant, ct, maximumProgrammes, stations); }
        catch (InvalidDataException ex) { throw new XmlException("Invalid gzip guide.", ex); }
    }

    private static async Task<GuideItem[]> ParseXmlTvDocumentAsync(Stream stream, HashSet<string> relevant, CancellationToken ct, int maximumProgrammes, GuideMatch.Stations? stations)
    {
        var settings = new XmlReaderSettings
        {
            // XMLTV documents can declare xmltv.dtd. Ignore the declaration so
            // neither the DTD nor custom entities are resolved.
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null,
            Async = true, MaxCharactersInDocument = GuideMaximum
        };
        using var bounded = new BoundedMetadataStream(stream, GuideMaximum, ct, between: GuideItemMaximum);
        using var reader = XmlReader.Create(bounded, settings);
        RequireXmlTvRoot(await reader.MoveToContentAsync(), reader);
        var retained = new List<GuideItem>();
        var until = DateTimeOffset.MaxValue;
        while (await reader.ReadAsync())
        {
            bounded.Renew();
            ct.ThrowIfCancellationRequested();
            if (stations is not null && reader.NodeType == XmlNodeType.Element && reader.Name == "channel" && reader.GetAttribute("id") is { Length: > 0 } station)
            {
                using var names = reader.ReadSubtree();
                foreach (var name in (await XElement.LoadAsync(names, LoadOptions.None, ct)).Elements("display-name").Take(12)) stations.Add(station, name.Value);
                continue;
            }
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "programme") continue;
            var channel = reader.GetAttribute("channel") ?? string.Empty;
            var startRaw = reader.GetAttribute("start") ?? string.Empty;
            var stopRaw = reader.GetAttribute("stop") ?? string.Empty;
            // Reading a subtree leaves the parent on its end element. The outer ReadAsync
            // therefore visits the next sibling, even when programmes have no whitespace.
            using var subtree = reader.ReadSubtree();
            stations?.HasListings(channel);
            if (!relevant.Contains(channel))
            {
                while (await subtree.ReadAsync()) ct.ThrowIfCancellationRequested();
                continue;
            }
            var element = await XElement.LoadAsync(subtree, LoadOptions.None, ct);
            ct.ThrowIfCancellationRequested();
            var item = Programme(element, channel, startRaw, stopRaw);
            if (item is null) continue;
            if (item.Start >= until) continue;
            retained.Add(item);
            if (retained.Count > maximumProgrammes) until = Nearest(retained, maximumProgrammes);
        }
        ct.ThrowIfCancellationRequested();
        if (stations is not null && until < DateTimeOffset.MaxValue) stations.Until = until;
        return retained.ToArray();
    }

    // More programmes than the DVR can hold: what is on soonest matters most, so the guide just reaches less far ahead.
    // Returns the moment it now ends. A quarter of the room is freed, so this isn't done for every programme.
    private static DateTimeOffset Nearest(List<GuideItem> items, int maximum)
    {
        var over = DateTimeOffset.UtcNow.AddDays(-1);
        items.RemoveAll(x => x.End < over);
        if (items.Count <= maximum * 3L / 4) return DateTimeOffset.MaxValue;
        var starts = items.Select(x => x.Start).Order().ToArray();
        var until = starts[Math.Max(1, (int)(maximum * 3L / 4))];
        if (until <= starts[0]) throw new InvalidOperationException("guide-programme-limit");
        items.RemoveAll(x => x.Start >= until);
        return until;
    }

    private static GuideItem? Programme(XElement element, string channel, string startRaw, string stopRaw)
    {
        var title = element.Elements("title").Select(x => x.Value.Trim()).FirstOrDefault(x => x.Length > 0) ?? "Untitled";
        var category = element.Elements("category").Select(x => NormalizeCategory(x.Value)).FirstOrDefault() ?? "other";
        var episode = element.Elements("episode-num").Select(x => EpisodeIdentity.Parse((string?)x.Attribute("system"), x.Value)).FirstOrDefault(x => x is not null);
        DateTimeOffset start, end;
        try { start = XmlTvTime.ParseUtc(startRaw); end = XmlTvTime.ParseUtc(stopRaw); }
        catch (FormatException) { return null; }
        if (channel.Length == 0 || end <= start) return null;
        var numbers = EpisodeNumbers(element);
        return new GuideItem(channel, title, start, end, episode, category,
            DetailText(element, "sub-title", 200), DetailText(element, "desc", 2000),
            numbers.Season, numbers.Episode, OriginalAirDate(element),
            element.Elements("new").Any() ? true : null,
            element.Elements("previously-shown").Any() ? true : null);
    }

    internal const int MostEntries = 300_000;

    // All of the playlist or an error, never a silently shortened list.
    internal static M3uItem[] Entries(string playlist)
    {
        var entries = ParseM3u(playlist).Take(MostEntries + 1).ToArray();
        return entries.Length <= MostEntries ? entries : throw new InvalidOperationException("playlist-entry-limit");
    }

    internal static IEnumerable<M3uItem> ParseM3u(string value)
    {
        string? info = null;
        using var lines = new StringReader(value);
        while (lines.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                if (line.Length > 16_384) throw new InvalidOperationException("playlist-metadata-limit");
                info = line; continue;
            }
            if (info is null || line.Length == 0 || line.StartsWith('#')) continue;
            if (line.Length > 4096) throw new InvalidOperationException("playlist-metadata-limit");
            var comma = -1; var quoted = false;
            for (var i = 8; i < info.Length; i++)
            {
                if (info[i] == '"') quoted = !quoted;
                else if (info[i] == ',' && !quoted) { comma = i; break; }
            }
            if (comma < 0 || quoted) throw new InvalidOperationException("playlist-metadata-invalid");
            var attributes = Attributes(info[..comma]);
            var name = info[(comma + 1)..].Trim();
            if (name.Length > 1024) throw new InvalidOperationException("playlist-metadata-limit");
            attributes.TryGetValue("tvg-id", out var guide);
            attributes.TryGetValue("group-title", out var group);
            attributes.TryGetValue("tvg-language", out var language);
            attributes.TryGetValue("tvg-quality", out var quality);
            if (!attributes.TryGetValue("tvg-chno", out var number)) attributes.TryGetValue("channel-number", out number);
            if (name.Length > 0 && Uri.TryCreate(line, UriKind.Absolute, out _))
                yield return new M3uItem(FeedIdentity.ParserKey(line), guide, name, line, group, language, quality, number is { Length: > 0 and <= 16 } ? number.Trim() : null);
            info = null;
        }
    }

    private static Dictionary<string, string> Attributes(string info)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 8;
        // Skip the EXTINF duration token.
        while (i < info.Length && !char.IsWhiteSpace(info[i])) i++;
        while (i < info.Length)
        {
            while (i < info.Length && char.IsWhiteSpace(info[i])) i++;
            if (i == info.Length) break;
            var start = i;
            while (i < info.Length && !char.IsWhiteSpace(info[i]) && info[i] != '=') i++;
            var key = info[start..i];
            while (i < info.Length && char.IsWhiteSpace(info[i])) i++;
            if (i == info.Length || info[i++] != '=') throw new InvalidOperationException("playlist-metadata-invalid");
            while (i < info.Length && char.IsWhiteSpace(info[i])) i++;
            if (i == info.Length || info[i++] != '"') throw new InvalidOperationException("playlist-metadata-invalid");
            start = i;
            while (i < info.Length && info[i] != '"') i++;
            if (i == info.Length) throw new InvalidOperationException("playlist-metadata-invalid");
            var text = info[start..i++];
            if (key.Length > 128 || text.Length > 1024) throw new InvalidOperationException("playlist-metadata-limit");
            if (!result.TryAdd(key, text)) throw new InvalidOperationException("playlist-metadata-invalid");
            if (i < info.Length && !char.IsWhiteSpace(info[i])) throw new InvalidOperationException("playlist-metadata-invalid");
        }
        return result;
    }

    internal static IEnumerable<GuideItem> ParseXmlTv(Stream stream)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, Async = false, MaxCharactersInDocument = GuideMaximum };
        using var reader = XmlReader.Create(stream, settings);
        RequireXmlTvRoot(reader.MoveToContent(), reader);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "programme") continue;
            var channel = reader.GetAttribute("channel") ?? string.Empty;
            var startRaw = reader.GetAttribute("start") ?? string.Empty;
            var stopRaw = reader.GetAttribute("stop") ?? string.Empty;
            using var subtree = reader.ReadSubtree();
            var element = XElement.Load(subtree, LoadOptions.None);
            var item = Programme(element, channel, startRaw, stopRaw);
            if (item is not null) yield return item;
        }
    }

    private static void RequireXmlTvRoot(XmlNodeType node, XmlReader reader)
    {
        if (node != XmlNodeType.Element || reader.Name != "tv" || reader.NamespaceURI.Length != 0)
            throw new XmlException("Expected an XMLTV tv document.");
    }

    private static string DescribeXmlFailure(XmlException error)
    {
        var message = error.Message;
        if (message.StartsWith("Expected an XMLTV tv document.", StringComparison.Ordinal)) return "wrong-root";
        if (message.StartsWith("Invalid gzip guide.", StringComparison.Ordinal)) return "invalid-gzip";
        if (IsIncompleteXml(error)) return "truncated";
        if (message.Contains("EntityName", StringComparison.OrdinalIgnoreCase)) return "unescaped-ampersand";
        if (message.Contains("undeclared entity", StringComparison.OrdinalIgnoreCase)) return "undefined-entity";
        if (message.Contains("invalid character", StringComparison.OrdinalIgnoreCase) || message.Contains("cannot be included in a name", StringComparison.OrdinalIgnoreCase)) return "invalid-character";
        if (message.Contains("does not match the end tag", StringComparison.OrdinalIgnoreCase)) return "unmatched-tag";
        if (message.Contains("unexpected token", StringComparison.OrdinalIgnoreCase)) return "unexpected-token";
        if (message.Contains("multiple root elements", StringComparison.OrdinalIgnoreCase)) return "multiple-roots";
        if (message.Contains("invalid in the given encoding", StringComparison.OrdinalIgnoreCase)) return "invalid-encoding";
        if (message.Contains("cannot be used here", StringComparison.OrdinalIgnoreCase)) return "invalid-markup";
        if (message.Contains("hexadecimal value", StringComparison.OrdinalIgnoreCase)) return "invalid-character";
        if (message.Contains("root level", StringComparison.OrdinalIgnoreCase)) return "non-xml-prefix";
        return "malformed-xml";
    }

    private static bool IsIncompleteXml(XmlException error) =>
        error.Message.Contains("unexpected end", StringComparison.OrdinalIgnoreCase) ||
        error.Message.Contains("unclosed literal string", StringComparison.OrdinalIgnoreCase);

    private static string? DetailText(XElement element, string name, int maximum)
    {
        foreach (var child in element.Elements(name))
        {
            // XElement.Value materializes the input; all further copies are bounded.
            var value = child.Value;
            var text = new StringBuilder(maximum);
            var pendingSpace = false;
            for (var index = 0; index < value.Length && text.Length < maximum; index++)
            {
                var character = value[index];
                if (char.IsWhiteSpace(character))
                {
                    pendingSpace = text.Length > 0;
                    continue;
                }
                if (char.IsControl(character)) continue;
                var width = char.IsHighSurrogate(character) && index + 1 < value.Length
                    && char.IsLowSurrogate(value[index + 1]) ? 2 : 1;
                if (text.Length + (pendingSpace ? 1 : 0) + width > maximum) break;
                if (pendingSpace) text.Append(' ');
                pendingSpace = false;
                text.Append(character);
                if (width == 2) text.Append(value[++index]);
            }
            if (text.Length == 0) continue;
            return text.ToString();
        }
        return null;
    }

    private static string? OriginalAirDate(XElement element)
    {
        foreach (var child in element.Elements("date"))
        {
            var text = child.Value.Trim();
            string? prefix = null;
            string? format = null;
            if (text.Length >= 10 && text[4] == '-' && text[7] == '-')
            {
                prefix = text[..10];
                format = "yyyy-MM-dd";
            }
            else if (text.Length >= 8 && text[..8].All(char.IsAsciiDigit))
            {
                prefix = text[..8];
                format = "yyyyMMdd";
            }
            if (prefix is not null && DateTime.TryParseExact(prefix, format,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date))
                return date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            // XMLTV allows partial dates: "2019" or "201905" (optionally followed by a time/zone).
            var digits = text.Length >= 6 && text[..6].All(char.IsAsciiDigit) && (text.Length == 6 || !char.IsAsciiDigit(text[6])) ? 6
                : text.Length >= 4 && text[..4].All(char.IsAsciiDigit) && (text.Length == 4 || !char.IsAsciiDigit(text[4])) ? 4 : 0;
            if (digits == 0) continue;
            var year = int.Parse(text[..4], System.Globalization.CultureInfo.InvariantCulture);
            if (year < 1800 || year > 2200) continue;
            if (digits == 4) return text[..4];
            var month = int.Parse(text.AsSpan(4, 2), provider: System.Globalization.CultureInfo.InvariantCulture);
            if (month is >= 1 and <= 12) return $"{year:D4}-{month:D2}";
        }
        return null;
    }

    private static (int? Season, int? Episode) EpisodeNumbers(XElement element)
    {
        static int? Number(string value, bool zeroBased)
        {
            if (!int.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var number)) return null;
            if (zeroBased) return number >= 0 && number < int.MaxValue ? number + 1 : null;
            return number > 0 ? number : null;
        }

        foreach (var child in element.Elements("episode-num"))
        {
            var system = ((string?)child.Attribute("system"))?.Trim();
            var text = child.Value.Trim();
            if (text.Length > 128) continue;
            int? season = null, episode = null;
            if (string.Equals(system, "xmltv_ns", StringComparison.OrdinalIgnoreCase))
            {
                var parts = text.Split('.');
                if (parts.Length != 3) continue;
                // Each part may carry a total, e.g. "1/5" = item 2 of 5; only the index matters here.
                static string Index(string part) { var slash = part.IndexOf('/'); return slash < 0 ? part : part[..slash]; }
                season = Number(Index(parts[0]), true);
                episode = Number(Index(parts[1]), true);
            }
            else if (string.Equals(system, "onscreen", StringComparison.OrdinalIgnoreCase))
            {
                var match = System.Text.RegularExpressions.Regex.Match(text,
                    @"\AS([0-9]+)E([0-9]+)\z",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant |
                    System.Text.RegularExpressions.RegexOptions.NonBacktracking);
                if (!match.Success) continue;
                season = Number(match.Groups[1].Value, false);
                episode = Number(match.Groups[2].Value, false);
            }
            if (season is not null || episode is not null) return (season, episode);
        }
        return (null, null);
    }

    private static string NormalizeCategory(string value) => value.Contains("movie", StringComparison.OrdinalIgnoreCase) ? "movie" : value.Contains("series", StringComparison.OrdinalIgnoreCase) ? "tv" : "other";
    internal sealed record M3uItem(string Key, string? GuideId, string Name, string Url, string? GroupTitle = null, string? Language = null, string? AdvertisedQuality = null, string? Number = null);
    internal sealed record GuideItem(string Channel, string Title, DateTimeOffset Start, DateTimeOffset End, string? EpisodeKey, string Category,
        string? Subtitle = null, string? Description = null, int? SeasonNumber = null,
        int? EpisodeNumber = null, string? OriginalAirDate = null, bool? IsNew = null, bool? IsRepeat = null);
}

internal sealed record ImportResult(int CandidateChannels, int ParsedProgrammes, long MappedProgrammes);
