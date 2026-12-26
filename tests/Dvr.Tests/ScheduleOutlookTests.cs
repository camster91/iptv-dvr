using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class ScheduleOutlookTests
{
    private const long H = 3_600_000;
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("outlook-no-overlap-no-warning", () =>
            Require(ScheduleOutlook.Clashes([new("a", "A", 0, H), new("b", "B", H, 2 * H)], 1).Count == 0, "back-to-back flagged"));
        yield return ("outlook-two-overlap-within-limit-is-overlap", () =>
        {
            var c = ScheduleOutlook.Clashes([new("a", "A", 0, 2 * H), new("b", "B", H, 3 * H)], 2);
            Require(c.Count == 1 && c[0].Level == "overlap" && c[0].StartMs == H && c[0].EndMs == 2 * H && c[0].Count == 2, "overlap window wrong");
        });
        yield return ("outlook-over-limit-is-over", () =>
        {
            var c = ScheduleOutlook.Clashes([new("a", "A", 0, 2 * H), new("b", "B", H, 3 * H)], 1);
            Require(c.Count == 1 && c[0].Level == "over", "over-limit not flagged");
        });
        yield return ("outlook-flags-more-than-the-limit", () =>
        {
            var five = Enumerable.Range(0, 5).Select(i => new OutlookJob("j" + i, "J", 0, H)).ToArray();
            Require(ScheduleOutlook.Clashes(five, 4)[0].Level == "over", "a fifth stream was not flagged");
            Require(ScheduleOutlook.Clashes(five.Take(4), 4)[0].Level == "overlap", "4 streams flagged at limit 4");
        });
        yield return ("outlook-merges-continuous-stretch", () =>
        {
            // c starts inside a+b, so the stretch splits into a+b, then a+b+c, then a+b again.
            var c = ScheduleOutlook.Clashes([new("a", "A", 0, 4 * H), new("b", "B", 0, 4 * H), new("c", "C", H, 2 * H)], 4);
            Require(c.Count == 3 && c[1].Count == 3 && c[0].EndMs == H && c[2].StartMs == 2 * H, "stretches: " + c.Count);
        });
        yield return ("outlook-read-reports-clash-and-default-size", () => WithStore((store, now) =>
        {
            Job(store, "a", "c", now + H, now + 3 * H);
            Job(store, "b", "c", now + 2 * H, now + 4 * H);
            Job(store, "x", "c", now + 2 * H, now + 4 * H, state: "conflict");
            Job(store, "old", "c", now - 4 * H, now - 3 * H, state: "complete");
            var json = JsonSerializer.Serialize(ScheduleOutlook.Read(store, new StorageGate(store)));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Require(root.GetProperty("clashes").GetArrayLength() == 1, "clashes: " + json);
            Require(root.GetProperty("clashes")[0].GetProperty("level").GetString() == "over", "level (limit 1): " + json);
            Require(root.GetProperty("notBooked").GetArrayLength() == 1, "notBooked: " + json);
            Require(root.GetProperty("disk").GetProperty("bytesPerHour").GetInt64() == ScheduleOutlook.DefaultBytesPerHour, "size default: " + json);
            Require(Math.Abs(root.GetProperty("disk").GetProperty("upcomingHours").GetDouble() - 4) < 0.05, "hours: " + json);
        }));
    }
}
