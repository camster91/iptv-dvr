using System.Globalization;
using System.Xml;

namespace Dvr.Host;

// Why: added, top-ca, top-us, top-uk, favourite, recorded or watched.
internal sealed record PlexChannel(int Number, string Name, string GuideId, string Feed, string Why = "added", string? Quality = null);

// The provider's channels as a tuner Plex can watch, one entry per station. Everyone watching
// the same station shares one provider stream (see LiveChannel); the provider's address is never shown.
internal sealed class PlexChannels(DvrStore store, StreamBoard streams, IConfiguration config, ProcessSupervisor supervisor, ILogger<PlexChannels>? logger = null) : IDisposable
{
    // Plex accepts up to 480 channels, and the DVR's own recording channel is one of them.
    internal const int MostChannels = 479;
    private const int FirstNumber = 101;
    private const int FeedsToTry = 3;
    private static readonly TimeSpan GuideAhead = TimeSpan.FromDays(3);
    private static readonly TimeSpan ListLife = TimeSpan.FromMinutes(5);
    private readonly bool enabled = config.GetValue("Dvr:PlexChannels", true);
    private readonly object gate = new();
    private IReadOnlyList<PlexChannel> list = [];
    private long listedAt = long.MinValue;

    // Numbers stay reserved for a station, so Plex's own channel setup never points at another one.
    internal static void Initialize(NativeSqlite db) =>
        db.Execute("""
            CREATE TABLE IF NOT EXISTS plex_channels(guide_id TEXT PRIMARY KEY,number INTEGER NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS plex_channel_choices(guide_id TEXT PRIMARY KEY,choice TEXT NOT NULL CHECK(choice IN ('add','remove')),changed_ms INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS plex_channel_views(guide_id TEXT PRIMARY KEY,minutes REAL NOT NULL,last_ms INTEGER NOT NULL);
            """);

    // Stations with listings only: the ones the owner added, the big networks of three countries, then favourites and
    // stations recorded before, then the most watched in Plex. Anything the owner took out stays out.
    internal IReadOnlyList<PlexChannel> List()
    {
        if (!enabled) return [];
        lock (gate)
        {
            if (listedAt != long.MinValue && Environment.TickCount64 - listedAt < ListLife.TotalMilliseconds) return list;
            // Finding them takes a while, so nothing is held up for that. Only a station without a number is written down.
            var chosen = store.Db.Read(() => Choose(Stations(null)));
            IReadOnlyList<PlexChannel> Number()
            {
                var next = Math.Max(FirstNumber, store.Db.Scalar<long>("SELECT COALESCE(MAX(number),0)+1 FROM plex_channels"));
                var channels = new List<PlexChannel>(chosen.Count);
                foreach (var (station, why) in chosen)
                {
                    var number = station.Number ?? next;
                    if (station.Number is null) store.Db.Execute("INSERT INTO plex_channels(guide_id,number) VALUES(?,?)", station.GuideId, next++);
                    channels.Add(new((int)number, station.Name, station.GuideId, station.Feed, why, station.Quality));
                }
                return channels;
            }
            list = chosen.All(x => x.Station.Number is not null) ? Number() : store.Db.Transaction(Number);
            // Nothing yet means the channels are still to be loaded. Look again the next time.
            listedAt = list.Count > 0 ? Environment.TickCount64 : long.MinValue;
            return list;
        }
    }

    internal sealed record Station(string GuideId, string Feed, string Name, string RawName, string? Group, string GuideKey, long? Number, string? Choice,
        bool Favourite, bool Recorded, double Watched, double Tier, string? Quality);

    // Every station with listings, and its best copy.
    private Station[] Stations(string? guideId) => store.Db.Query("""
        WITH copies AS (
          SELECT g.id AS guide_id,g.source_id,g.guide_key,c.id,c.name,q.height,
        """ + FeedQuality.Tier + """
          AS tier,(c.id=g.anchor_channel_id) AS anchor
          FROM source_guides g JOIN sources s ON s.id=g.source_id
          JOIN guide_eligible_channels c ON c.source_id=g.source_id AND c.guide_key=g.guide_key AND c.enabled=1
            AND c.catalog_state='active' AND c.guide_override_state<>'cleared' AND c.last_seen_generation=s.catalog_generation
        """ + FeedQuality.Join + """
          WHERE s.enabled=1 AND g.generation=s.catalog_generation AND (?1 IS NULL OR g.id=?1)
            AND EXISTS(SELECT 1 FROM guide_airings a WHERE a.guide_id=g.id AND a.current=1 AND a.end_ms>?2)
        ), ranked AS (
          SELECT copies.*,ROW_NUMBER() OVER (PARTITION BY guide_id ORDER BY anchor DESC,id) AS first,MAX(tier) OVER (PARTITION BY guide_id) AS best,
            MAX(height) OVER (PARTITION BY guide_id) AS best_height FROM copies
        )
        SELECT r.*,p.number,x.choice,COALESCE(w.minutes,0.0) AS minutes,
          (SELECT f.group_title FROM feed_presentations f WHERE f.channel_id=r.id AND f.group_title IS NOT NULL ORDER BY f.generation DESC LIMIT 1) AS group_title,
          EXISTS(SELECT 1 FROM guide_favorites f WHERE f.guide_id=r.guide_id AND f.is_favorite=1) AS favourite,
          EXISTS(SELECT 1 FROM jobs j JOIN channels o ON o.id=j.channel_id WHERE o.source_id=r.source_id AND o.guide_key=r.guide_key) AS recorded
        FROM ranked r LEFT JOIN plex_channels p ON p.guide_id=r.guide_id LEFT JOIN plex_channel_choices x ON x.guide_id=r.guide_id
        LEFT JOIN plex_channel_views w ON w.guide_id=r.guide_id WHERE r.first=1
        ORDER BY r.name COLLATE NOCASE,r.guide_id
        """, guideId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Select(r => new Station((string)r["guide_id"]!, (string)r["id"]!,
            GuideMatch.DisplayName((string)r["name"]!), (string)r["name"]!, r["group_title"] as string, (string)r["guide_key"]!, r["number"] as long?, r["choice"] as string,
            (long)r["favourite"]! == 1, (long)r["recorded"]! == 1, Convert.ToDouble(r["minutes"]), Convert.ToDouble(r["best"]), FeedQuality.Label(r["best_height"] as long?))).ToArray();

    internal static List<(Station Station, string Why)> Choose(IReadOnlyList<Station> stations)
    {
        var chosen = new List<(Station, string)>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        void Add(Station station, string why) { if (chosen.Count < MostChannels && station.Choice != "remove" && used.Add(station.GuideId)) chosen.Add((station, why)); }
        foreach (var station in stations.Where(s => s.Choice == "add")) Add(station, "added");
        var countries = stations.ToDictionary(s => s.GuideId, s => TopStations.Country(s.RawName, s.Group, s.GuideKey), StringComparer.Ordinal);
        foreach (var country in new[] { "CA", "US", "UK" })
        {
            // One station for each network: the one whose name fits best, then the one with the best picture.
            // One without any country in its name or group counts only when no station of that country fits.
            var found = stations.Where(s => s.Choice != "remove" && (countries[s.GuideId] ?? country) == country)
                .Select(s => (Station: s, Match: TopStations.Find(country, s.RawName), Sure: countries[s.GuideId] == country)).Where(x => x.Match is not null)
                .GroupBy(x => x.Match!.Entry.Rank).OrderBy(g => g.Key)
                .Select(g => g.OrderByDescending(x => x.Sure).ThenBy(x => x.Match!.Fit).ThenByDescending(x => x.Station.Tier).ThenBy(x => x.Station.GuideId, StringComparer.Ordinal).First().Station);
            foreach (var station in found.Where(s => !used.Contains(s.GuideId)).Take(TopStations.PerCountry).ToArray()) Add(station, "top-" + country.ToLowerInvariant());
        }
        foreach (var station in stations.Where(s => s.Favourite)) Add(station, "favourite");
        foreach (var station in stations.Where(s => s.Recorded)) Add(station, "recorded");
        foreach (var station in stations.Where(s => s.Watched >= 5).OrderByDescending(s => s.Watched)) Add(station, "watched");
        return chosen;
    }

    // True when the station exists and has listings (or is only being taken out or put back to automatic).
    internal bool Pick(string guideId, string? choice)
    {
        var known = store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM source_guides WHERE id=?)", guideId) == 1;
        if (!known || choice == "add" && Stations(guideId).Length == 0) return false;
        if (choice is null) store.Db.Execute("DELETE FROM plex_channel_choices WHERE guide_id=?", guideId);
        else store.Db.Execute("INSERT INTO plex_channel_choices(guide_id,choice,changed_ms) VALUES(?,?,?) ON CONFLICT(guide_id) DO UPDATE SET choice=excluded.choice,changed_ms=excluded.changed_ms",
            guideId, choice, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        lock (gate) listedAt = long.MinValue;
        return true;
    }

    internal object Report()
    {
        var items = List().Select(c => new { number = c.Number, name = c.Name, guideId = c.GuideId, why = c.Why, quality = c.Quality }).ToArray();
        var removed = store.Db.Query("""
            SELECT x.guide_id,COALESCE(c.name,g.guide_key) AS name FROM plex_channel_choices x JOIN source_guides g ON g.id=x.guide_id
            LEFT JOIN channels c ON c.id=COALESCE(g.anchor_channel_id,(SELECT MIN(e.id) FROM channels e WHERE e.source_id=g.source_id AND e.guide_key=g.guide_key))
            WHERE x.choice='remove' ORDER BY name COLLATE NOCASE
            """).Select(r => new { guideId = (string)r["guide_id"]!, name = GuideMatch.DisplayName((string)r["name"]!) }).ToArray();
        return new { enabled, limit = MostChannels, items, removed };
    }

    private void Watched(string guideId, double minutes)
    {
        if (minutes < 1) return;
        try
        {
            store.Db.Execute("""
                INSERT INTO plex_channel_views(guide_id,minutes,last_ms) VALUES(?,?,?)
                ON CONFLICT(guide_id) DO UPDATE SET minutes=minutes+excluded.minutes,last_ms=excluded.last_ms
                """, guideId, minutes, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (NativeSqliteException) { /* Only used to choose channels. */ }
    }

    internal static string GuideName(PlexChannel channel) => "dvr.channel." + channel.Number.ToString(CultureInfo.InvariantCulture);

    // Channels must all come before programmes in an XMLTV file, hence the two steps.
    internal async Task WriteChannels(XmlWriter xml)
    {
        foreach (var channel in List())
        {
            await xml.WriteStartElementAsync(null, "channel", null);
            await xml.WriteAttributeStringAsync(null, "id", null, GuideName(channel));
            await xml.WriteElementStringAsync(null, "display-name", null, XmlText(channel.Name));
            await xml.WriteElementStringAsync(null, "display-name", null, channel.Number.ToString(CultureInfo.InvariantCulture));
            await xml.WriteEndElementAsync();
        }
    }

    internal async Task WriteProgrammes(XmlWriter xml, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        static string Stamp(object? ms) => DateTimeOffset.FromUnixTimeMilliseconds((long)ms!).ToString("yyyyMMddHHmmss '+0000'", CultureInfo.InvariantCulture);
        foreach (var channel in List())
        {
            ct.ThrowIfCancellationRequested();
            foreach (var row in store.Db.Query("""
                SELECT title,subtitle,description,category,episode_key,season_number,episode_number,start_ms,end_ms FROM guide_airings
                WHERE guide_id=? AND current=1 AND end_ms>? AND start_ms<? ORDER BY start_ms,id
                """, channel.GuideId, now.ToUnixTimeMilliseconds(), (now + GuideAhead).ToUnixTimeMilliseconds()))
            {
                await xml.WriteStartElementAsync(null, "programme", null);
                await xml.WriteAttributeStringAsync(null, "channel", null, GuideName(channel));
                await xml.WriteAttributeStringAsync(null, "start", null, Stamp(row["start_ms"]));
                await xml.WriteAttributeStringAsync(null, "stop", null, Stamp(row["end_ms"]));
                await xml.WriteElementStringAsync(null, "title", null, XmlText((string)row["title"]!));
                if (row["subtitle"] is string { Length: > 0 } subtitle) await xml.WriteElementStringAsync(null, "sub-title", null, XmlText(subtitle));
                if (row["description"] is string { Length: > 0 } description) await xml.WriteElementStringAsync(null, "desc", null, XmlText(description));
                var kind = row["category"] as string;
                if (kind is "tv" or "movie") await xml.WriteElementStringAsync(null, "category", null, kind == "tv" ? "Series" : "Movie");
                const string prefix = "xmltv_ns:";
                var episode = row["episode_key"] is string key && key.StartsWith(prefix, StringComparison.Ordinal) ? key[prefix.Length..] :
                    row["season_number"] is long season and > 0 && row["episode_number"] is long number and > 0
                        ? FormattableString.Invariant($"{season - 1}.{number - 1}.") : null;
                if (episode is not null)
                {
                    await xml.WriteStartElementAsync(null, "episode-num", null);
                    await xml.WriteAttributeStringAsync(null, "system", null, "xmltv_ns");
                    await xml.WriteStringAsync(XmlText(episode));
                    await xml.WriteEndElementAsync();
                }
                await xml.WriteEndElementAsync();
            }
        }
    }

    private static string XmlText(string value) => value.All(XmlConvert.IsXmlChar) ? value : string.Concat(value.Where(XmlConvert.IsXmlChar));

    internal async Task Tune(HttpContext ctx, int number, Action<HttpContext, string> unavailable, CancellationToken ct)
    {
        if (List().FirstOrDefault(c => c.Number == number) is not { } channel) { ctx.Response.StatusCode = 404; return; }
        using var activity = store.Activity.TryEnter(out _);
        if (activity is null) { unavailable(ctx, "803 System Busy"); return; }
        LiveChannel? live;
        while (true)
        {
            lock (gate)
            {
                if (!open.TryGetValue(channel.GuideId, out live) || live.Closed.IsCompleted)
                {
                    open.Remove(channel.GuideId);
                    live = OpenLive(channel);
                    if (live is null) break;
                    open[channel.GuideId] = live;
                }
                if (live.Join()) break;
            }
            await live.Closed.WaitAsync(ct);
        }
        if (live is null) { unavailable(ctx, "805 All Tuners In Use"); return; }
        var since = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!await live.Ready(ct)) { unavailable(ctx, live.Bumped ? "805 All Tuners In Use" : "807 No Video Data"); return; }
            ctx.Response.ContentType = "video/mp2t";
            await live.Send(ctx.Response.Body, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException) { /* The viewer left, or stopped reading. */ }
        finally { live.Leave(); Watched(channel.GuideId, live.Worked ? since.Elapsed.TotalMinutes : 0); }
    }

    private readonly Dictionary<string, LiveChannel> open = new(StringComparer.Ordinal);
    private readonly TimeSpan warm = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Dvr:PlexWarmSeconds", 30), 0, 300));

    // Null when every provider stream is taken.
    private LiveChannel? OpenLive(PlexChannel channel)
    {
        if (streams.TryOpen(StreamKind.Plex, channel.Feed, Airing(channel)?["title"] as string ?? "", null, default) is not { } slot) return null;
        return new(store, config, supervisor, slot, () => Feeds(channel, Airing(channel)?["id"] as string), warm, logger);
    }

    private IReadOnlyDictionary<string, object?>? Airing(PlexChannel channel)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return store.Db.Query("SELECT id,title FROM guide_airings WHERE guide_id=? AND current=1 AND start_ms<=? AND end_ms>? ORDER BY start_ms DESC,id LIMIT 1",
            channel.GuideId, now, now).SingleOrDefault();
    }

    public void Dispose()
    {
        LiveChannel[] all;
        lock (gate) all = open.Values.ToArray();
        foreach (var live in all) live.Stop();
        Task.WaitAll(all.Select(l => l.Closed).ToArray(), TimeSpan.FromSeconds(3));
    }

    // The best copy of the station by its track record, then the others.
    private string[] Feeds(PlexChannel channel, string? airing)
    {
        if (airing is null || FeedCaptureHistory.Primary(store, airing) is not { } best) return [channel.Feed];
        var first = (string)best["id"]!;
        return [first, .. FeedCaptureHistory.Candidates(store, airing, first).Select(f => f.Id).Take(FeedsToTry - 1)];
    }
}
