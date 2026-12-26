using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class ProviderWatchTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("provider-refusals-are-retried-gently", () =>
        {
            Require(ProviderWatch.Refusal("source-connection-limited") && ProviderWatch.Refusal("source-auth-rejected") && !ProviderWatch.Refusal("source-closed"), "wrong kinds");
            var waits = Enumerable.Range(1, 12).Select(n => ProviderWatch.Wait(n, null).TotalSeconds).ToArray();
            Require(waits[0] is >= 25 and <= 35 && waits[3] > 150 && waits.All(w => w <= 345), "waits: " + string.Join(",", waits));
            Require(ProviderWatch.Wait(1, TimeSpan.FromSeconds(90)).TotalSeconds == 90, "ignored what the provider asked for");
            Require(ProviderWatch.Wait(1, TimeSpan.FromHours(9)).TotalSeconds == 300, "waits for hours");
        });
        yield return ("provider-account-address-comes-from-the-playlist-link", () =>
        {
            var address = ProviderWatch.AccountAddress(new Uri("https://tv.example/get.php?username=a%26b&password=c&type=m3u_plus"));
            Require(address?.ToString() == "https://tv.example/player_api.php?username=a%26b&password=c", address?.ToString() ?? "none");
            Require(ProviderWatch.AccountAddress(new Uri("https://tv.example/list.m3u")) is null, "guessed");
            Require(ProviderWatch.AccountAddress(new Uri("https://tv.example/get.php?username=a")) is null, "no password");
        });
        yield return ("provider-account-reads-every-panel-style", () =>
        {
            ProviderAccount? Read(string json) => ProviderWatch.Parse(JsonDocument.Parse(json).RootElement);
            Require(Read("""{"user_info":{"auth":1,"status":"Active","exp_date":"1800000000","max_connections":"4"}}""") == new ProviderAccount("active", 1_800_000_000_000, 4), "text numbers");
            Require(Read("""{"user_info":{"auth":1,"status":"Expired","exp_date":1700000000,"max_connections":2}}""") == new ProviderAccount("expired", 1_700_000_000_000, 2), "numbers");
            Require(Read("""{"user_info":{"auth":1,"exp_date":null}}""") == new ProviderAccount("active", null, null), "no end date");
            Require(Read("""{"user_info":{"auth":0}}""")?.Status == "refused", "refused");
            Require(Read("[]") is null && Read("""{"user_info":[]}""") is null, "not an account");
        });
        yield return ("provider-warnings-come-early-and-once-per-step", () => WithStore((store, now) =>
        {
            var utc = DateTimeOffset.FromUnixTimeMilliseconds(now);
            SeedSource(store, "src", "Main", [("a", "a", "A HD"), ("b", "b", "B HD"), ("c", "c", "C HD")], [], utc);
            store.Db.Execute("UPDATE sources SET playlist_ref='x' WHERE id='src'");
            void Expires(double days) => store.Db.Execute("INSERT INTO provider_accounts(source_id,checked_ms,status,expires_ms) VALUES('src',?,'active',?) ON CONFLICT(source_id) DO UPDATE SET expires_ms=excluded.expires_ms", now, now + (long)(days * 86_400_000));
            Expires(30);
            Require(ProviderWatch.Warnings(store, utc).Count == 0, "too early");
            Expires(12.5);
            var far = ProviderWatch.Warnings(store, utc).Single();
            Require(!far.Urgent && far.Text.Contains("13 days left"), far.Text);
            Require(HealthWarnings.Unsent(store, [far], now).Count == 1, "not sent");
            HealthWarnings.Sent(store, [far], now);
            Require(HealthWarnings.Unsent(store, [far], now).Count == 0, "sent twice");
            Expires(2);
            var near = ProviderWatch.Warnings(store, utc).Single();
            Require(near.Urgent && near.Key != far.Key && HealthWarnings.Unsent(store, [near], now).Count == 1, "closer date not repeated");
            Expires(-1);
            Require(ProviderWatch.Warnings(store, utc).Single().Text.Contains("ended on"), "ended account not reported");
            Require(WeeklyHealthNote.Compose(store, new StorageGate(store), utc).Contains("ended on"), "weekly note silent");
        }));
        yield return ("provider-with-a-poor-picture-is-not-down", () => WithStore((store, now) =>
        {
            SeedSource(store, "src", "Main", [("a", "a", "A"), ("b", "b", "B"), ("c", "c", "C"), ("d", "d", "D")], [], DateTimeOffset.UtcNow);
            void Sample(string channel, string? error) => store.Db.Execute("INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) VALUES(?,0,?,?,60,?)", Guid.NewGuid().ToString("N"), channel, now - 60_000, error);
            bool Down() => ProviderWatch.Warnings(store, DateTimeOffset.FromUnixTimeMilliseconds(now)).Any(w => w.Text.Contains("seems to be down"));
            Sample("a", FeedDamage.Broken); Sample("b", FeedDamage.Slipped); Sample("c", FeedDamage.Broken);
            Require(!Down(), "three recordings that were saved were called an outage");
            Sample("a", "source-stalled"); Sample("b", "source-stalled"); Sample("d", "source-stalled");
            Require(!Down(), "pictures were still arriving");
            store.Db.Execute("DELETE FROM feed_capture_samples WHERE source_error<>'source-stalled'");
            Require(Down(), "a real outage was missed");
        }));
        yield return ("provider-outage-and-full-account-are-told-apart", () => WithStore((store, now) =>
        {
            var utc = DateTimeOffset.FromUnixTimeMilliseconds(now);
            SeedSource(store, "src", "Main", [("a", "a", "A HD"), ("b", "b", "B HD"), ("c", "c", "C HD")], [], utc);
            void Sample(string channel, string? error) => store.Db.Execute("INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) VALUES(?,0,?,?,60,?)", Guid.NewGuid().ToString("N"), channel, now - 60_000, error);
            Sample("a", "source-closed"); Sample("b", "source-closed");
            Require(ProviderWatch.Warnings(store, utc).Count == 0, "two channels aren't an outage");
            Sample("c", "source-closed");
            Require(ProviderWatch.Warnings(store, utc).Single().Text.Contains("seems to be down"), "outage missed");
            Sample("a", null);
            Require(ProviderWatch.Warnings(store, utc).Count == 0, "one works, so it isn't an outage");
            ProviderWatch.Note(store, "a", ProviderWatch.Full); ProviderWatch.Note(store, "b", ProviderWatch.Full);
            Require(ProviderWatch.Warnings(store, utc).Single().Text.Contains("extra streams"), "full account missed");
        }));
        yield return ("provider-full-frees-checks-but-never-recordings", () => WithStore((store, now) =>
        {
            var board = new StreamBoard(store);
            var recording = board.OpenRecording("job", "x", "Show")!;
            using var check = board.TryCheck(4, default);
            if (IngestPolicy.Max > 1) Require(check is not null, "no check to stop");
            board.ProviderFull();
            Require(check is null || check.Token.IsCancellationRequested, "check kept its stream");
            check?.Dispose();
            Require(!recording.Token.IsCancellationRequested && board.TryCheck(4, default) is null, "checks went on while the account is full");
        }));
    }
}
