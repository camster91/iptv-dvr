using System.Diagnostics;
using System.Text.Json;
using Dvr.Host;
using Microsoft.Extensions.Configuration;

internal static class CatalogImportBenchmark
{
    internal static void Run(int stations=560, int slots=36)
    {
        if (Environment.GetEnvironmentVariable("DVR_STATE_ROOT") is not null ||
            Environment.GetEnvironmentVariable("DVR_MEDIA_ROOT") is not null)
            throw new InvalidOperationException("Benchmark requires a fresh, private state root.");
        var root=Directory.CreateTempSubdirectory("dvr-catalog-timing-").FullName;
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["Dvr:StateRoot"]=Path.Combine(root,"state"),["Dvr:MediaRoot"]=Path.Combine(root,"media")
            }).Build();
            using var store=new DvrStore(config);
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Fixture',1)");
            var playlist=Enumerable.Range(0,16_340).Select(i=>
            {
                var url=$"https://fixture.invalid/{i}.ts";
                var station=i<Math.Max(1605,stations) ? i%stations : i%Math.Max(2080,stations);
                return new CatalogImporter.M3uItem(FeedIdentity.ParserKey(url),$"station-{station}",$"Station {station} HD",url);
            }).ToArray();
            var first=DateTimeOffset.UtcNow.AddHours(1);
            var detail=new string('x',138);
            var clock=Stopwatch.StartNew();
            var scheduler=new SchedulingService(store);
            string? knownAiring=null, knownProjection=null;
            foreach(var (phase,offset) in new[]{("initial",0),("roll-window",24),("repeat-1",24),("repeat-2",24)}.Take(stations>560?2:4))
            {
                var feeds=phase=="initial"?playlist:playlist[..Math.Max(1605,stations)];
                var guide=Enumerable.Range(0,stations).SelectMany(i=>Enumerable.Range(offset,slots).Select(slot=>
                {
                    var start=first.AddMinutes(30*slot);
                    return new CatalogImporter.GuideItem($"station-{i}",slot%8==0?"Shared show":$"Series {i}-{slot%4}",
                        start,start.AddMinutes(30),null,"series",$"Episode {slot}",detail);
                })).ToArray();
                var times=new Dictionary<string,long>();
                clock.Restart();
                void Measure(string key){times[key]=clock.ElapsedMilliseconds; clock.Restart();}
                var plan=FeedIdentity.Prepare(store,"s",feeds,CancellationToken.None);
                Measure("prepareFeedsMs");
                var canonical=GuideCatalog.Stage(guide,CancellationToken.None);
                Measure("stageAiringsMs");
                var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                store.Db.Transaction(()=>
                {
                    FeedIdentity.Publish(store,"s",plan,CancellationToken.None); Measure("publishFeedsMs");
                    GuideCatalog.Publish(store.Db,"s",plan,canonical,now,CancellationToken.None); Measure("publishAiringsMs");
                    GuideCollisionGuard.Rebuild(store.Db,"s",plan.Generation,CancellationToken.None); Measure("resolveStationsMs");
                    scheduler.MaterializeSourceInTransaction("s",now,CancellationToken.None); Measure("scheduleMs");
                    store.Db.Execute("UPDATE sources SET last_import_ms=?,catalog_generation=?,version=version+1 WHERE id='s'",now,plan.Generation);
                });
                Measure("commitMs");
                if(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings WHERE current=1")!=guide.Length ||
                    store.Db.Scalar<long>("SELECT COUNT(*) FROM programmes WHERE projection_state='current'")!=guide.Length ||
                    store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings WHERE current=0 AND (subtitle IS NOT NULL OR description IS NOT NULL)")!=0)
                    throw new InvalidOperationException("Current projection or retired guide metadata differed.");
                var stable=store.Db.Query("""
                    SELECT a.id,p.id AS projection FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id
                    JOIN programmes p ON p.airing_id=a.id AND p.channel_id=g.anchor_channel_id
                    WHERE g.guide_key='station-0' AND a.start_ms=? AND a.current=1 LIMIT 1
                    """,first.AddMinutes(30*30).ToUnixTimeMilliseconds()).Single();
                knownAiring??=(string)stable["id"]!;
                if(knownProjection is null || phase=="roll-window") knownProjection=(string)stable["projection"]!;
                if (!Equals(knownAiring,stable["id"])||!Equals(knownProjection,stable["projection"]))
                    throw new InvalidOperationException("Repeat import changed stable guide or projection identity.");
                Console.WriteLine(JsonSerializer.Serialize(new{phase,feeds=feeds.Length,currentAirings=guide.Length,times}));
            }
        }
        finally { Directory.Delete(root,true); }
    }
}
