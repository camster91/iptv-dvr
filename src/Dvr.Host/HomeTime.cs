namespace Dvr.Host;

// The clock on the wall where the DVR stands. Nightly work, time blocks and dates in messages go by it.
internal static class HomeTime
{
    internal static TimeZoneInfo Zone { get; private set; } = TimeZoneInfo.Local;

    internal static void Configure(IConfiguration config) => Use(config["Dvr:TimeZone"]);

    internal static void Use(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) { Zone = TimeZoneInfo.Local; return; }
        try { Zone = TimeZoneInfo.FindSystemTimeZoneById(name.Trim()); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new InvalidOperationException("time-zone-unknown: " + name); }
    }

    // Windows has names of its own; everything that reads this expects "America/Toronto".
    internal static string Name => Zone.HasIanaId ? Zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(Zone.Id, out var iana) ? iana : "UTC";
}
