using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Dvr.Host;

// HTTP tuner projection for a Plex server running on this PC. Channel 1 reads an active job's
// sealed transport segments and never opens a stream; the provider's channels come from PlexChannels.
internal sealed partial class PlexRecordingTuner(DvrStore store, int port, PlexChannels? channels = null, IReadOnlySet<string>? homeHosts = null)
{
    private const string Number = "1", Name = "DVR Recording", Device = "1A1A1A1A";
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly object readerGate = new();
    private string? activeRecording;
    private CancellationTokenSource? activeRead;
    // The addresses handed to Plex start the way Plex itself reached the DVR.
    private string Address(HttpContext ctx) => homeHosts is null ? $"http://127.0.0.1:{port}" : $"http://{ctx.Request.Host}";

    // Plex can't sign in to a tuner, so when it may come from another device, only the home network is let in.
    private bool Welcome(HttpContext ctx) => homeHosts is null
        ? ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip) && ctx.Request.Host.Host is ("127.0.0.1" or "localhost")
        : HomeNetwork.Near(ctx.Connection.RemoteIpAddress) && HomeNetwork.Name(ctx.Request.Host.Host, homeHosts);

    internal static string GuideUrl(IConfiguration config)
    {
        const string guide = "https://app.plex.tv/desktop/#!/live-tv";
        const string prefix = "tv.plex.providers.epg.xmltv:";
        var machine = config["Dvr:PlexMachineIdentifier"];
        var provider = config["Dvr:PlexGuideProviderIdentifier"];
        if (machine is not { Length: 40 } || !machine.All(char.IsAsciiHexDigit) ||
            provider is null || !provider.StartsWith(prefix, StringComparison.Ordinal) ||
            provider.Length <= prefix.Length || provider.Length > prefix.Length + 19 ||
            !provider[prefix.Length..].All(char.IsAsciiDigit)) return guide;
        return $"{guide}/{machine}/{Uri.EscapeDataString(provider)}";
    }

    internal void Hold(string recording)
    {
        lock(readerGate)
            if (activeRecording==recording && RecordingContentReview.Held(store,recording)) activeRead?.Cancel();
    }

    internal string? CurrentRecording()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? reading;
        lock (readerGate) reading = activeRecording;
        // Several shows may be recording. Stay with the one being watched, otherwise the first that started.
        var recording = store.Db.Scalar<string>("""
            SELECT r.id FROM recordings r JOIN jobs j ON r.job_id=j.id AND j.recording_id=r.id
            LEFT JOIN programmes p ON p.id=j.programme_id
            WHERE r.status='growing' AND j.state='recording' AND r.deletion_state='none' AND r.has_media=1
              AND j.start_ms<=?1 AND j.end_ms>?1
              AND (p.id IS NULL OR (p.start_ms<=?1 AND p.end_ms>?1))
              AND j.id IN (SELECT job_id FROM ingest_leases WHERE state IN ('active','draining','quarantine','lost') AND state='active')
              AND EXISTS(SELECT 1 FROM recording_segments s WHERE s.recording_id=r.id)
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=r.id AND v.reason IN ('known-provider-slate','wrong-programme'))
            ORDER BY (r.id IS ?2) DESC,j.start_ms,j.id LIMIT 1
            """, now, reading);
        lock (readerGate)
            return activeRecording is null || activeRecording == recording ? recording : null;
    }

    internal async Task Handle(HttpContext ctx)
    {
        var request = ctx.Request;
        var address = Address(ctx);
        if (!Welcome(ctx) || homeHosts is null && request.Host.Port != port ||
            request.Headers["Sec-Fetch-Site"].ToString().Equals("cross-site",StringComparison.OrdinalIgnoreCase) ||
            request.Headers.Keys.Any(header => header.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                header.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
                header.StartsWith("CF-", StringComparison.OrdinalIgnoreCase)) ||
            (request.Headers.TryGetValue("Origin",out var origin) && origin.ToString() != address))
        { ctx.Response.StatusCode = 403; return; }
        if (!HttpMethods.IsGet(request.Method)) { ctx.Response.StatusCode = 405; return; }
        ctx.Response.Headers.CacheControl = "no-store";
        switch (request.Path.Value)
        {
            case "/discover.json":
                await ctx.Response.WriteAsJsonAsync(new Dictionary<string,object> {
                    ["FriendlyName"]="DVR at Home", ["Manufacturer"]="DVR at Home", ["ModelNumber"]="DVRHOST",
                    ["FirmwareName"]="dvr-at-home", ["FirmwareVersion"]="1", ["DeviceID"]=Device,
                    ["TunerCount"]=channels is null ? 1 : IngestPolicy.Max, ["BaseURL"]=address, ["LineupURL"]=address+"/lineup.json"
                },ctx.RequestAborted);
                return;
            case "/lineup_status.json":
                await ctx.Response.WriteAsJsonAsync(new Dictionary<string,object> {
                    ["ScanInProgress"]=0, ["ScanPossible"]=0, ["Source"]="Cable", ["SourceList"]=new[]{"Cable"}
                },ctx.RequestAborted);
                return;
            case "/lineup.json":
                await ctx.Response.WriteAsJsonAsync(Lineup().Select(c => new Dictionary<string,string>{
                    ["GuideNumber"]=c.Number, ["GuideName"]=c.Name, ["URL"]=address+"/auto/v"+c.Number
                }),ctx.RequestAborted);
                return;
            case "/lineup.xml":
                var lineup = new XElement("Lineup",Lineup().Select(c=>new XElement("Program",new XElement("GuideNumber",c.Number),
                    new XElement("GuideName",c.Name),new XElement("URL",address+"/auto/v"+c.Number))));
                await Xml(ctx,lineup); return;
            case "/guide.xml":
                await WriteGuide(ctx); return;
            case "/auto/v1":
            case "/tuner0/v1":
                await Tune(ctx); return;
            case { } path when channels is not null && ChannelPath().Match(path) is { Success: true } match &&
                int.TryParse(match.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var number):
                using (var duration=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted))
                {
                    if (!Duration(ctx,duration)) return;
                    await channels.Tune(ctx,number,Unavailable,duration.Token);
                }
                return;
            default: ctx.Response.StatusCode=404; return;
        }
    }

    [GeneratedRegex(@"^/(?:auto|tuner\d)/v(\d{1,6})$", RegexOptions.CultureInvariant)] private static partial Regex ChannelPath();

    private IEnumerable<(string Number,string Name)> Lineup() => new[]{(Number,Name)}.Concat(
        (channels?.List() ?? []).Select(c=>(c.Number.ToString(CultureInfo.InvariantCulture),c.Name)));

    // Plex may ask for a limited time. False when what it asked for makes no sense.
    private static bool Duration(HttpContext ctx,CancellationTokenSource stop)
    {
        if(!ctx.Request.Query.TryGetValue("duration",out var limit)) return true;
        if(!int.TryParse(limit,NumberStyles.None,CultureInfo.InvariantCulture,out var seconds) || seconds is <1 or >86400)
        { ctx.Response.StatusCode=400;return false; }
        stop.CancelAfter(TimeSpan.FromSeconds(seconds));
        return true;
    }

    // Written straight to the reply: hundreds of channels make this a large file.
    private async Task WriteGuide(HttpContext ctx)
    {
        ctx.Response.ContentType="application/xml; charset=utf-8";
        await using var xml=XmlWriter.Create(ctx.Response.Body,new XmlWriterSettings{Async=true,Encoding=new System.Text.UTF8Encoding(false),CloseOutput=false});
        var own=Guide();
        await xml.WriteStartElementAsync(null,"tv",null);
        foreach(var channel in own.Elements("channel")) await channel.WriteToAsync(xml,ctx.RequestAborted);
        if(channels is not null) await channels.WriteChannels(xml);
        foreach(var programme in own.Elements("programme")) await programme.WriteToAsync(xml,ctx.RequestAborted);
        if(channels is not null) await channels.WriteProgrammes(xml,ctx.RequestAborted);
        await xml.WriteEndElementAsync();
        await xml.FlushAsync();
    }

    private static Task Xml(HttpContext ctx,XElement root)
    {
        ctx.Response.ContentType="application/xml; charset=utf-8";
        return ctx.Response.WriteAsync(root.ToString(SaveOptions.DisableFormatting),ctx.RequestAborted);
    }
    private XElement Guide()
    {
        var now=DateTimeOffset.UtcNow;
        var rows=store.Db.Query($"""
            SELECT * FROM ({PlexProgrammeGuide.Jobs}) g
            WHERE g.state IN ('scheduled','recording') AND g.end_ms>? AND g.start_ms<?
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=g.recording_id AND v.reason IN ('known-provider-slate','wrong-programme'))
            ORDER BY g.start_ms LIMIT 256
            """,now.ToUnixTimeMilliseconds(),now.AddDays(7).ToUnixTimeMilliseconds());
        static string Stamp(object? milliseconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds!)
            .ToString("yyyyMMddHHmmss '+0000'",CultureInfo.InvariantCulture);
        static XElement Programme(IReadOnlyDictionary<string,object?> row)
        {
            string? episode=null;
            if (row["export_number"] is long number)
            {
                // Retain an official multipart identifier. Otherwise XMLTV has zero-based
                // season and episode fields and an empty third field for an unknown part.
                const string prefix="xmltv_ns:";
                episode=row["episode_key"] is string key && key.StartsWith(prefix,StringComparison.Ordinal) && key.Count(c=>c=='.')==2
                    ? key[prefix.Length..] : FormattableString.Invariant($"{number/1000-1}.{number%1000-1}.");
            }
            var category=row["category"] as string;
            return new XElement("programme",new XAttribute("channel","dvr.recording"),
                new XAttribute("start",Stamp(row["start_ms"])),new XAttribute("stop",Stamp(row["end_ms"])),
                new XElement("title",row["title"]),
                row["subtitle"] is string subtitle ? new XElement("sub-title",subtitle) : null,
                row["description"] is string description ? new XElement("desc",description) : null,
                episode is not null || category=="tv" ? new XElement("category","Series") :
                    category=="movie" ? new XElement("category","Movie") : null,
                episode is null ? null : new XElement("episode-num",new XAttribute("system","xmltv_ns"),episode));
        }
        return new XElement("tv",new XElement("channel",new XAttribute("id","dvr.recording"),new XElement("display-name",Name)),
            rows.Select(Programme));
    }
    private static void Unavailable(HttpContext ctx,string reason)
    { ctx.Response.Headers["X-HDHomeRun-Error"]=reason; ctx.Response.StatusCode=503; }

    private async Task Tune(HttpContext ctx)
    {
        if (!slot.Wait(0)) { Unavailable(ctx,"805 All Tuners In Use"); return; }
        using var duration=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        PlexTransportRelay? relay=null;
        using var activity=store.Activity.TryEnter(out _);
        try
        {
            if(activity is null){Unavailable(ctx,"803 System Busy");return;}
            if(!Duration(ctx,duration)) return;
            var ct=duration.Token;
            var recording=CurrentRecording();
            if(recording is null){Unavailable(ctx,"807 No Video Data");return;}
            lock(readerGate)
            {
                if(RecordingContentReview.Held(store,recording)){Unavailable(ctx,"807 No Video Data");return;}
                activeRecording=recording;
                activeRead=duration;
            }
            // A newly tuned viewer starts on the most recent sealed epoch.
            long epoch=store.Db.Scalar<long>("SELECT COALESCE(MAX(epoch),-1) FROM recording_segments WHERE recording_id=?",recording);
            if(epoch < 0){Unavailable(ctx,"807 No Video Data");return;}
            ctx.Response.ContentType = "video/mp2t";
            var config=ctx.RequestServices.GetRequiredService<IConfiguration>();
            var supervisor=ctx.RequestServices.GetRequiredService<ProcessSupervisor>();
            bool first=true, switching=false;
            IReadOnlyDictionary<string,object?>? priorSegment=null;
            long ordinal=-1;
            var lastProgress=Environment.TickCount64;
            while(!ct.IsCancellationRequested)
            {
                var status=store.Db.Scalar<string>("SELECT status FROM recordings WHERE id=? AND deletion_state='none' AND NOT EXISTS(SELECT 1 FROM recording_content_reviews WHERE recording_id=? AND reason IN ('known-provider-slate','wrong-programme'))",recording,recording);
                if(status is null){duration.Cancel();break;}
                var rows=store.Db.Query("""
                    SELECT id,ordinal,relative_path,file_volume,file_id,byte_length FROM recording_segments
                    WHERE recording_id=? AND epoch=? AND ordinal>? ORDER BY ordinal LIMIT 6
                    """,recording,epoch,ordinal);
                foreach(var row in rows)
                {
                    await using var data=Open(recording,row);
                    if(first || switching)
                    {
                        var format=await PlexTransportRelay.Inspect(data,config,supervisor,ct);
                        data.Position=0;
                        if(first && format is not null) relay=new(format,config,supervisor,ctx.Response.Body,ct);
                        if(switching)
                        {
                            if(relay is null || format is null || !relay.Matches(format) || priorSegment is null) return;
                            // A damaged trailing access unit can poison the receiver's decoder even if
                            // the next feed repeats identical codec parameters. Inspect owned media only.
                            await using var previous=Open(recording,priorSegment);
                            if(!relay.Matches(await PlexTransportRelay.Inspect(previous,config,supervisor,ct))) return;
                            previous.Position=0;
                            if(!await PlexTransportRelay.CleanBoundarySegment(previous,config,supervisor,ct) ||
                               !await PlexTransportRelay.CleanBoundarySegment(data,config,supervisor,ct)) return;
                            await relay.Switch(format);
                            data.Position=0;
                        }
                        first=false; switching=false;
                    }
                    if(relay is not null) await relay.Write(data);
                    else
                    {
                        await data.CopyToAsync(ctx.Response.Body,65536,ct);
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                    priorSegment=row; lastProgress=Environment.TickCount64;ordinal=(long)row["ordinal"]!;
                }
                if(rows.Count!=0)continue;
                long nextEpoch=store.Db.Scalar<long>("SELECT COALESCE(MIN(epoch),-1) FROM recording_segments WHERE recording_id=? AND epoch>?",recording,epoch);
                if(nextEpoch>=0)
                {
                    if(relay is null)break;
                    epoch=nextEpoch; ordinal=-1; switching=true; continue;
                }
                if(status is not ("growing" or "finalizing") || Environment.TickCount64-lastProgress>25000)break;
                await Task.Delay(250,ct);
            }
            if(!ctx.Response.HasStarted)Unavailable(ctx,"807 No Video Data");
        }
        catch(OperationCanceledException) { }
        catch(Exception exception) when(CaptureSpool.Unavailable(exception))
        { if(ctx.Response.HasStarted)ctx.Abort(); else Unavailable(ctx,"807 No Video Data"); }
        finally
        {
            try { if(relay is not null) await relay.DisposeAsync(); }
            finally { lock(readerGate){activeRecording=null;activeRead=null;} slot.Release(); }
        }
    }
    private Stream Open(string recording,IReadOnlyDictionary<string,object?> row) => OpenSegment(store,recording,row);

    internal static Stream OpenSegment(DvrStore store,string recording,IReadOnlyDictionary<string,object?> row)
    {
        var archive=SegmentArchive.TryOpen(store,(string)row["id"]!,out var archivedOnly);
        if(archive is not null)return archive;
        if(archivedOnly)throw new IOException("archived-source-unavailable");
        var root=CaptureSpool.Root(store,recording);
        var relative=(string)row["relative_path"]!;
        var path=Path.GetFullPath(Path.Combine(root,relative));
        var owned=Path.GetFullPath(Path.Combine(root,".working",recording))+Path.DirectorySeparatorChar;
        if(!path.StartsWith(owned,StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".ts",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("invalid-segment-location");
        return OwnedFileDeletion.OpenVerifiedRead(path,new FileIdentity((string)row["file_volume"]!,(string)row["file_id"]!),(long)row["byte_length"]!);
    }
}
