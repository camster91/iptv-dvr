namespace Dvr.Host;

internal sealed record FindWindow(long FromUtcMs, long ToUtcMs);
internal sealed record LiveCaptureState(string State,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] string? RecordingId);
internal sealed record FindGroup(string Id, string Title, string Category, long NextStartUtcMs, long AiringCount);
internal sealed record GuideChannel(string Id, string Name, string SourceName, long ChannelVersions, IReadOnlyList<FindAiring> Programmes,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] bool IsFavorite = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] long FavoriteVersion = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Standalone = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? DirectFeedId = null);
internal sealed record FindAiring(string Id, string Title, long StartUtcMs, long EndUtcMs, bool EpisodeIdentityVerified, long FeedCount, string SourceName,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] string? Subtitle = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] string? Description = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] long? SeasonNumber = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] long? EpisodeNumber = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] string? OriginalAirDate = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] bool? IsNew = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] bool? IsRepeat = null, string? StationName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool TimeBlock = false);
internal sealed record FindFeed(string Id, string Name, string SourceName, string? GroupTitle, string? Language, string? AdvertisedQuality, bool Enabled,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsPreferred = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool GuideOnly = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsRecommended = false);
internal sealed record FindPage<T>(IReadOnlyList<T> Items, string? NextCursor, FindWindow Window, string CatalogueVersion);
internal sealed record FindFeedPage(IReadOnlyList<FindFeed> Items, string? NextCursor, long TotalCount, FindWindow Window, string CatalogueVersion);
internal sealed class FindException(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
}
