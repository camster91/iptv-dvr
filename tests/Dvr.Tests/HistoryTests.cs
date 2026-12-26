using System.Net;
using System.Text.Json;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class HistoryTests
{
    private const long Hour = 3_600_000;

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("history-says-what-went-wrong-and-what-fixed-itself", () => WithStore((store, now) =>
        {
            void Past(string id, string state, string title) => Job(store, id, "c", now - 3 * Hour, now - 2 * Hour, state, title: title);
            HistoryEntry? Of(string title) => History.List(store, now).SingleOrDefault(e => e.Title == title);
            SeedSource(store, "s", "Main", [("c", "abc", "US: ABC 7 HD"), ("d", "abc", "US: ABC 7 FHD")], [], DateTimeOffset.UtcNow);

            Past("ok", "complete", "Good Show"); Past("off", "missed", "Slept Through"); Past("dead", "failed", "No Picture");
            Require(Of("Good Show") is null, "a good recording is listed");
            Require(Of("Slept Through") is { Kind: History.Problem } missed && missed.Text.Contains("was off"), "missed");
            Require(Of("No Picture")!.Text.Contains("no picture"), Of("No Picture")!.Text);

            Past("cut", "partial", "Cut Out");
            void Gap(string recording, long ms, string cause = "source-closed") => store.Db.Execute("INSERT INTO gaps(id,recording_id,start_ms,end_ms,precision,cause) VALUES(?,?,?,?,'estimated',?)", Guid.NewGuid().ToString("N"), recording, now - 3 * Hour, now - 3 * Hour + ms, cause);
            Gap("r-cut", 5_000); Require(Of("Cut Out") is null, "a lost second is not worth telling");
            Gap("r-cut", 235_000); Require(Of("Cut Out")!.Text.StartsWith("About 4 minutes are missing. The channel"), Of("Cut Out")!.Text);
            Past("full", "partial", "Disk Full"); Gap("r-full", 0, "storage-limit-reached"); Require(Of("Disk Full")!.Text.Contains("ran out of recording space"), "disk");
            Past("quiet", "complete", "Silent"); store.Db.Execute("INSERT INTO recording_checks(recording_id,code,detail,checked_ms) VALUES('r-quiet',?,'12',?)", ShowCheck.Quiet, now);
            Require(Of("Silent")!.Text.Contains("no sound"), "check");
            store.Db.Execute("UPDATE recording_checks SET dismissed=1"); Require(Of("Silent") is null, "a dismissed check came back");
            Past("stop", "partial", "Stopped By Me"); Gap("r-stop", 600_000); store.Db.Execute("INSERT INTO stopped_recordings(recording_id,at_ms) VALUES('r-stop',?)", now);
            Require(Of("Stopped By Me") is null, "stopping one yourself is not trouble");

            // Booked again, and then saved after all.
            Job(store, "again", "c", now + Hour, now + 2 * Hour, title: "No Picture");
            store.Db.Execute("INSERT INTO redo_bookings(recording_id,job_id,at_ms) VALUES('r-dead','again',?)", now);
            Require(Of("No Picture") is { Kind: History.Problem } waiting && waiting.Text.Contains("booked again for"), "booked again");
            store.Db.Execute("UPDATE jobs SET state='complete' WHERE id='again'");
            Require(Of("No Picture") is { Kind: History.Fixed } done && done.Text.Contains("recorded again on"), "recorded again");

            store.Db.Execute("INSERT INTO booking_moves(job_id,at_ms,from_ms,to_ms) VALUES('ok',?,?,?)", now - 4 * Hour, now - 5 * Hour, now - 3 * Hour);
            Require(Of("Good Show") is { Kind: History.Fixed } moved && moved.Text.Contains("booking moved with it"), "move");
            store.Db.Execute("DELETE FROM booking_moves");
            store.Db.Execute("INSERT INTO preroll_checks(job_id,checked_ms,channel_id,outcome,code,switched_channel_id) VALUES('ok',?,'c','alive','x','d')", now - 3 * Hour);
            Require(Of("Good Show") is null, "a better copy is not a repair");
            store.Db.Execute("UPDATE preroll_checks SET outcome='dead'");
            Require(Of("Good Show")!.Text.Contains("just before the start"), "check before the start");
            Require(History.List(store, now + 40 * 24 * Hour).Count == 0, "old news stays");
        }));
        yield return ("alerts-tell-once-and-only-about-new-trouble", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now); var post = new Post(); var places = new Alerts.Places("123:abcdefghijk", "42", new Uri("https://discord.com/api/webhooks/1/secret"));
            string? Round(Alerts.Places to) => Alerts.Round(store, to, post, at, default).GetAwaiter().GetResult();
            Job(store, "old", "c", now - 3 * Hour, now - 2 * Hour, "failed", title: "Before");
            Round(new(null, null, null)); Require(post.Sent.Count == 0, "sent without anywhere to send it");
            Round(places); Require(post.Sent.Count == 0, "old trouble was sent when alerts were set up: " + string.Join("|", post.Sent));
            Job(store, "new", "c", now - 3 * Hour, now - 2 * Hour, "failed", title: "Lost & Found");
            Job(store, "just", "c", now - Hour, now - 60_000, "failed", title: "Just Now");
            post.Status = HttpStatusCode.InternalServerError;
            Require(Round(places) is { } problem && !problem.Contains("secret") && !problem.Contains("abcdefghijk"), "no word about a refusal, or a token in it");
            post.Sent.Clear(); post.Status = HttpStatusCode.OK;
            Require(Round(places) is null && post.Sent.Count == 2, "not tried again: " + post.Sent.Count);
            Require(post.Sent.All(s => !s.Contains("Just") && !s.Contains("Before")) && JsonDocument.Parse(post.Sent[1]).RootElement.GetProperty("content").GetString()!.Contains("Lost & Found"), string.Join("|", post.Sent));
            Round(places); Require(post.Sent.Count == 2, "told twice");
        }));
        yield return ("alert-settings-are-checked-and-work-at-once", () => WithStore((store, now) =>
        {
            void Save(object values) => AppSettings.Save(store.StateRoot, store.MediaRoot, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(values))!);
            string Try(object values) { try { Save(values); return "saved"; } catch (FindException e) { return e.Code; } }
            var config = new ConfigurationBuilder().Build();
            Require(!Alerts.To(store, config).Any, "on by itself");
            Require(Try(new { TelegramBotToken = "123/../x" }) == "setting-invalid:TelegramBotToken" && Try(new { TelegramChatId = "me and you" }) == "setting-invalid:TelegramChatId" && Try(new { AlertWebhook = "file:///etc" }) == "setting-invalid:AlertWebhook", "bad value taken");
            Save(new { TelegramBotToken = "123:abcdefghijk", TelegramChatId = "-10042" }); Require(Alerts.To(store, config) is { Telegram: true, Webhook: null }, "Telegram");
            Save(new { TelegramChatId = "", AlertWebhook = "https://hooks.example.test/a?key=b" }); Require(Alerts.To(store, config) is { Telegram: false, Webhook: not null }, "webhook");
            Require(!JsonSerializer.Serialize(AppSettings.Report(config, store.StateRoot)).Contains("key=b") && !AppSettings.WithoutTokens(store.StateRoot).Contains("key=b"), "the address came back out");
        }));
    }

    private sealed class Post : HttpMessageHandler
    {
        internal readonly List<string> Sent = [];
        internal HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(Status);
        }
    }
}
