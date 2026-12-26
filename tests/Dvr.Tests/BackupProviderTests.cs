using Dvr.Host;
using static R43Fixture;

internal static class BackupProviderTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("backup-provider-finds-the-same-station-only", () =>
        {
            BackupProvider.Entry[] list = [new("USA | CNN SD", "https://b/1"), new("CNN FHD", "https://b/2"), new("CNN International", "https://b/3"), new("UK: CNN HD", "https://b/4"), new("US: CNN HD", "https://b/5"), new("TSN 2", "https://b/6")];
            Require(string.Join(",", BackupProvider.Find("US: CNN HD", list).Select(x => x.Url[^1])) == "5,1,2" ||
                string.Join(",", BackupProvider.Find("US: CNN HD", list).Select(x => x.Url[^1])) == "5,2", "found " + string.Join(",", BackupProvider.Find("US: CNN HD", list).Select(x => x.Name)));
            Require(!BackupProvider.Find("TSN 1", list).Any(), "another channel number");
            Require(!BackupProvider.Find("4K", list).Any(), "a name with nothing in it");
        });
        yield return ("backup-provider-is-kept-secret-and-out-of-sight", () => WithStore((store, _) =>
        {
            const string link = "https://spare.example/get.php?username=u&password=hidden";
            var refused = false;
            try { BackupProvider.Save(store, new("Spare", null, 1), false); } catch (FindException) { refused = true; }
            Require(refused, "saved without a link");
            BackupProvider.Save(store, new("Spare", link, 2), false);
            Require(BackupProvider.Streams(store) == 0, "usable before its list was read");
            var importer = new CatalogImporter(store, new SchedulingService(store), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                (_, _, _, _) => Task.FromResult(new HttpClient(new Answer(Playlist((null, "CNN HD", "https://spare.example/live/1.ts"), (null, "Other", "https://spare.example/live/2.ts"))))));
            BackupProvider.RefreshAsync(store, importer, false, default).GetAwaiter().GetResult();
            Require(BackupProvider.Streams(store) == 2, "not ready: " + System.Text.Json.JsonSerializer.Serialize(BackupProvider.Report(store)));
            SeedSource(store, "src", "Main", [("a", "a", "US: CNN FHD")], [], DateTimeOffset.UtcNow);
            Require(BackupProvider.Copies(store, "a", false).Single().ToString() == "https://spare.example/live/1.ts", "copy");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM sources") == 1 && store.Db.Scalar<long>("SELECT COUNT(*) FROM channels") == 1, "backup shows up as a provider");
            Require(!System.Text.Json.JsonSerializer.Serialize(BackupProvider.Report(store)).Contains("hidden"), "password shown");
            // Fewer streams than asked for when the account says so.
            store.Db.Execute("UPDATE backup_provider SET max_connections=1");
            Require(BackupProvider.Streams(store) == 1, "went over the account's own limit");
            BackupProvider.Save(store, new("Spare 2", null, 1), false);
            Require(BackupProvider.Copies(store, "a", false).Count == 1, "renaming lost the list");
            BackupProvider.Remove(store);
            Require(BackupProvider.Copies(store, "a", false).Count == 0 && store.Db.Scalar<long>("SELECT COUNT(*) FROM stream_secrets WHERE reference LIKE 'db:backup%'") == 0, "left behind");
        }));
        yield return ("backup-provider-is-never-the-main-account-again", () => WithStore((store, _) =>
        {
            const string main = "https://tv.example/get.php?username=me&password=secret&type=m3u_plus";
            Provider(store, "s", "Main", main, "https://tv.example/guide.xml");
            foreach (var same in new[] { main, "https://other.example:8443/get.php?type=m3u&password=secret&username=me", "https://TV.example/get.php?username=me&password=new" })
            {
                var code = "";
                try { BackupProvider.Save(store, new("Spare", same, 4), true); } catch (FindException ex) { code = ex.Message; }
                Require(code == "backup-provider-same-account", "the main account was accepted as its own backup: " + code);
            }
            const string spare = "https://spare.example/get.php?username=me&password=different";
            BackupProvider.Save(store, new("Spare", spare, 2), true);
            store.Db.Execute("UPDATE backup_provider SET channels=5");
            Require(BackupProvider.Streams(store) == 2, "a real second account was turned down");
            // The main provider is switched to that account later.
            store.Db.Execute("UPDATE sources SET playlist_ref=?", store.Secrets.Put("playlist-new", spare));
            Require(BackupProvider.Streams(store) == 0, "streams on one account counted twice");
        }));
        yield return ("backup-provider-says-when-it-ends-and-again-when-it-has", () => WithStore((store, now) =>
        {
            store.Db.Execute("INSERT INTO backup_provider(id,name,streams,expires_ms) VALUES(1,'Spare',1,?)", now + 86_400_000);
            HealthWarning At(double days) => BackupProvider.Warnings(store, DateTimeOffset.FromUnixTimeMilliseconds(now).AddDays(days)).Single();
            Require(At(0).Text.Contains("ends within a week") && At(2).Text.Contains("has expired"), "wrong words");
            // One message is sent for each key.
            Require(At(0).Key == At(0.5).Key && At(0).Key != At(2).Key, "the second message would never be sent");
        }));
        yield return ("backup-provider-streams-have-their-own-limit", () => WithStore((store, _) => StreamBoardTests.Limit(2, () =>
        {
            var board = new StreamBoard(store);
            var one = board.OpenRecording("1", "x", "One")!; var two = board.OpenRecording("2", "x", "Two")!;
            Require(board.OpenRecording("3", "x", "Three") is null, "over the main limit");
            Require(board.ToBackup(one, 1) && board.Used == 1, "main stream not given back");
            Require(!board.ToBackup(two, 1), "over the backup's limit");
            var three = board.OpenRecording("3", "x", "Three");
            Require(three is not null && !board.ToMain(one), "went back over the main limit");
            three!.Dispose();
            Require(board.ToMain(one) && board.Used == 2, "couldn't go back");
            one.Dispose(); two.Dispose();
        })));
    }

    private sealed class Answer(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(text) });
    }
}
