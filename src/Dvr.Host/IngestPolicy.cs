namespace Dvr.Host;

// How many provider streams the DVR may use at once. Most providers count them, and block an account that uses more
// than it paid for, so it is one until the owner says otherwise.
internal static class IngestPolicy
{
    internal const int Most = 10;

    internal static int Max { get; private set; } = 1;

    internal static void Configure(IConfiguration config) => Max = Resolve(config.GetValue<int?>("Dvr:MaxConcurrentIngests"));

    internal static int Resolve(int? setting) => Math.Clamp(setting ?? 1, 1, Most);
}
