namespace Dvr.Host;

internal sealed record RecordingReadinessRequest(
    string AiringId, string FeedId, int PrePaddingSeconds, int PostPaddingSeconds,
    bool ActivateFeed, bool AcknowledgeUnverifiedCompatibility, bool AcknowledgeLateStart);

internal sealed record RecordingReadinessDto(
    string AiringId, string FeedId, bool ConfirmationAllowed,
    IReadOnlyList<string> Blockers, bool ActivationRequired, string Compatibility,
    bool LateStart, string CatalogueVersion, long SettingsVersion);

internal sealed record RecordingReadinessProblem(string Type, string Code, string Title, int Status);

internal sealed record RecordingIntentRequest(
    string ClientIntentKey, string AiringId, string FeedId,
    string ExpectedCatalogueVersion, long ExpectedSettingsVersion,
    bool ActivateFeed, bool AcknowledgeUnverifiedCompatibility, bool AcknowledgeLateStart,
    int PrePaddingSeconds, int PostPaddingSeconds)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal RecordingReadinessRequest Selection => new(AiringId, FeedId,
        PrePaddingSeconds, PostPaddingSeconds, ActivateFeed,
        AcknowledgeUnverifiedCompatibility, AcknowledgeLateStart);
}
internal sealed record RecordingIntentCommitted(string ClientIntentKey, string State,
    string JobId, string RecordingId, string ProgrammeId, string FeedId, string ResultCode);
internal sealed record RecordingIntentRefused(string Type, string Code, string Title,
    int Status, string ClientIntentKey, string State);
internal sealed record RecordingIntentReply(int Status, string Payload);

internal enum RecordingReadinessError
{
    QueryInvalid, PaddingInvalid, WindowInvalid, SelectionNotFound, ReviewStale, StationMismatch
}

internal sealed class RecordingReadinessException : Exception
{
    internal int Status { get; }
    internal string Code { get; }

    internal RecordingReadinessException(RecordingReadinessError error)
    {
        (Status, Code) = error switch
        {
            RecordingReadinessError.StationMismatch => (409,"provider-guide-station-mismatch"),
            RecordingReadinessError.QueryInvalid => (422, "recording-query-invalid"),
            RecordingReadinessError.PaddingInvalid => (422, "recording-padding-invalid"),
            RecordingReadinessError.WindowInvalid => (422, "recording-window-invalid"),
            RecordingReadinessError.SelectionNotFound => (404, "recording-selection-not-found"),
            RecordingReadinessError.ReviewStale => (409, "recording-review-stale"),
            _ => throw new ArgumentOutOfRangeException(nameof(error))
        };
    }
}
