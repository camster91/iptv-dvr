using System.Text;

if (args.Length is < 2 or > 3 || !int.TryParse(args[0], out var port) || !File.Exists(args[1]) || (args.Length==3&&!int.TryParse(args[2],out _))) return 2;
var fixture = await File.ReadAllBytesAsync(args[1]);
var programmeSeconds=args.Length==3?int.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture):24;
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.ClearProviders();
var app = builder.Build();
var streamRequests = 0;
var activeStreams = 0;var peakActiveStreams=0;
app.MapGet("/playlist.m3u", () => Results.Text($"#EXTM3U\n#EXTINF:-1 tvg-id=\"synthetic.channel\" tvg-name=\"Synthetic Channel\",Synthetic Channel\nhttp://127.0.0.1:{port}/stream.ts\n", "application/vnd.apple.mpegurl"));
app.MapGet("/guide.xml", () =>
{
    var now = DateTimeOffset.UtcNow;
    var start = now.AddSeconds(-2).ToString("yyyyMMddHHmmss zzz").Replace(":", "", StringComparison.Ordinal);
    var stop = now.AddSeconds(programmeSeconds).ToString("yyyyMMddHHmmss zzz").Replace(":", "", StringComparison.Ordinal);
    var value = $"<?xml version=\"1.0\"?><tv><channel id=\"synthetic.channel\"><display-name>Synthetic Channel</display-name></channel><programme channel=\"synthetic.channel\" start=\"{start}\" stop=\"{stop}\"><title>Synthetic Recovery Test</title><category>Series</category><episode-num system=\"dd_progid\">synthetic.1</episode-num></programme></tv>";
    return Results.Text(value, "application/xml", Encoding.UTF8);
});
app.MapGet("/stream.ts", async (HttpContext context) =>
{
    var request = Interlocked.Increment(ref streamRequests);
    var active=Interlocked.Increment(ref activeStreams);int observed;do{observed=peakActiveStreams;if(active<=observed)break;}while(Interlocked.CompareExchange(ref peakActiveStreams,active,observed)!=observed);
    Console.WriteLine($"STREAM_OPEN request={request} active={active} peak={peakActiveStreams}");
    try
    {
        context.Response.ContentType = "video/mp2t";
        for (var i = 0; i < 2; i++){await context.Response.Body.WriteAsync(fixture);await context.Response.Body.FlushAsync();await Task.Delay(450);}
    }
    finally{var remaining=Interlocked.Decrement(ref activeStreams);Console.WriteLine($"STREAM_CLOSED request={request} active={remaining} peak={peakActiveStreams}");}
});
app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"READY {port}"));
await app.RunAsync();
return 0;
