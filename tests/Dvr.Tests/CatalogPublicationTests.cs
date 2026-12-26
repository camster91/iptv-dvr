using Dvr.Host;
using Microsoft.Extensions.Configuration;

internal static class CatalogPublicationTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("catalog-existing-v2-installs-window-index-without-row-rewrite", () => WithConfig(config =>
        {
            using (var store = new DvrStore(config))
            {
                store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Fixture',1)");
                store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c','s','legacy-key','Fixture','unused',0)");
                // Owned fixture only: reconstruct the actual v2 schema boundary.
                Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_intents") == 0, "Fixture intent table must be unused");
                store.Db.Execute("DROP TABLE recording_intents");
                store.Db.Execute("UPDATE catalog_schema SET version=2 WHERE id=1");
                store.Db.Execute("DROP INDEX programme_projection_window");
            }
            using (var reopened = new DvrStore(config))
            {
                Require(reopened.Db.Scalar<long>("SELECT version FROM catalog_schema WHERE id=1") == 3, "Owned v2 fixture was not upgraded to v3");
                Require(reopened.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='recording_intents'") == 1, "Intent table missing after v2 upgrade");
                Require(reopened.Db.Scalar<long>("SELECT COUNT(*) FROM recording_intents") == 0, "Migration invented receipts");
                Require(reopened.Db.Scalar<long>("SELECT version FROM sources WHERE id='s'") == 1, "Migration changed source version");
                Require(reopened.Db.Scalar<long>("SELECT COUNT(*) FROM channels WHERE id='c' AND source_id='s' AND stream_ref='unused' AND enabled=0") == 1, "Migration changed exact feed references");
                Require(reopened.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='programme_projection_window'") == 1, "Existing v2 database did not receive the additive index");
                Require(reopened.Db.Scalar<string>("SELECT source_key FROM channels WHERE id='c'") == "legacy-key", "Index installation rewrote channel identity");
                Require(reopened.Db.Scalar<long>("SELECT version FROM channels WHERE id='c'") == 1, "Index installation mutated a catalogue row");
            }
        }));
        yield return ("catalog-existing-v3-reinstalls-window-index-idempotently", () => WithConfig(config =>
        {
            using (var store = new DvrStore(config))
            {
                store.Db.Execute("INSERT INTO sources(id,name,enabled,version) VALUES('s','Fixture',1,7)");
                store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,version) VALUES('c','s','legacy-key','Fixture','unused',0,9)");
                store.Db.Execute("DROP INDEX programme_projection_window");
            }
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var reopened = new DvrStore(config);
                Require(reopened.Db.Scalar<long>("SELECT version FROM catalog_schema WHERE id=1") == 3, "Existing v3 marker changed");
                Require(reopened.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='programme_projection_window'") == 1, "Existing v3 window index missing");
                Require(reopened.Db.Scalar<long>("SELECT version FROM sources WHERE id='s'") == 7, "Existing v3 source changed");
                Require(reopened.Db.Scalar<long>("SELECT version FROM channels WHERE id='c' AND source_key='legacy-key' AND source_id='s'") == 9, "Existing v3 feed changed");
                Require(reopened.Db.Scalar<long>("SELECT COUNT(*) FROM recording_intents") == 0, "Reopen invented receipts");
            }
        }));
        yield return ("catalog-cancel-before-success-rolls-back-complete-publication", () => WithConfig(config =>
        {
            using var store = new DvrStore(config);
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Fixture',1)");
            const string url = "https://synthetic.invalid/never-open.ts";
            var item = new CatalogImporter.M3uItem(FeedIdentity.ParserKey(url), "g", "Fixture", url);
            using var cancelled = new CancellationTokenSource();
            var plan = FeedIdentity.Prepare(store,"s",new[] { item },cancelled.Token);
            var start = DateTimeOffset.UtcNow.AddHours(1);
            var airings = GuideCatalog.Stage(new[] { new CatalogImporter.GuideItem("g","Fixture",start,start.AddHours(1),null,"other") },cancelled.Token);
            var refused = false;
            try
            {
                store.Db.Transaction(() =>
                {
                    FeedIdentity.Publish(store,"s",plan,cancelled.Token);
                    GuideCatalog.Publish(store.Db,"s",plan,airings,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),cancelled.Token);
                    cancelled.Cancel();
                    cancelled.Token.ThrowIfCancellationRequested();
                    store.Db.Execute("UPDATE sources SET catalog_generation=1 WHERE id='s'");
                });
            }
            catch (OperationCanceledException) { refused = true; }
            Require(refused,"Publication ignored cancellation before success");
            foreach (var table in new[] { "channels", "feed_identity_aliases", "feed_presentations", "source_guides", "guide_airings", "programmes", "stream_secrets", "jobs", "recordings" })
                Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM " + table) == 0, "Cancelled publication left business rows in " + table);
            Require(store.Db.Scalar<long>("SELECT catalog_generation FROM sources WHERE id='s'") == 0,"Cancelled source generation advanced");
        }));
    }

    private static void WithConfig(Action<IConfiguration> test)
    {
        var root=Path.Combine(TestFolders.Scratch,"dvr-verify-catalog-publication-"+Guid.NewGuid().ToString("N"));
        var names=new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT" };
        var saved=names.ToDictionary(x=>x,Environment.GetEnvironmentVariable);
        try
        {
            foreach(var name in names) Environment.SetEnvironmentVariable(name,null);
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { { "Dvr:StateRoot",Path.Combine(root,"state") },{ "Dvr:MediaRoot",Path.Combine(root,"media") } }).Build();
            test(config);
        }
        finally
        {
            foreach(var name in names) Environment.SetEnvironmentVariable(name,saved[name]);
            if(Directory.Exists(root)) Directory.Delete(root,true);
        }
    }
    private static void Require(bool condition,string message) { if(!condition) throw new InvalidOperationException(message); }
}
