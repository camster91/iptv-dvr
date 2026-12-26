namespace Dvr.Host;

internal sealed record ChannelReceipt(string FeedId, long FeedVersion, string SourceId,
    long SourceVersion, bool Enabled, string? GuideKey, string GuideOverrideState);
internal sealed record ChannelReply(ChannelReceipt Receipt, IReadOnlyDictionary<string, object?> Legacy);

internal sealed class ChannelCommands(DvrStore store)
{
    internal async Task<ChannelReply> UpdateAsync(MachineControlActor? actor, string id,
        long? expectedFeedVersion, string? expectedSourceId, long? expectedSourceVersion,
        bool enabled, string guideAction, string? guideKey, CancellationToken ct,string? recordingReviewId=null)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var lockedSource = store.Db.Scalar<string>(
                "SELECT source_id FROM channels WHERE id=? COLLATE BINARY", id);
            if (lockedSource is null) throw new LibraryCommandRefusal(404, "channel-not-found");
            using var sourceLock = await store.LockSourceAsync(lockedSource, ct);
            return store.Db.Transaction(() =>
            {
                actor?.RequireCurrent(store);
                ct.ThrowIfCancellationRequested();
                if (recordingReviewId is not null && (!RecordingContentReview.Held(store,recordingReviewId) ||
                    RecordingContentReview.SoleContributor(store,recordingReviewId)!=id))
                    throw new LibraryCommandRefusal(409,"recording-source-changed");
                var row = store.Db.Query("SELECT source_id,version FROM channels WHERE id=? COLLATE BINARY", id).SingleOrDefault();
                if (row is null) throw new LibraryCommandRefusal(404, "channel-not-found");
                var sourceId = (string)row["source_id"]!;
                if (sourceId != lockedSource || (expectedSourceId is not null && sourceId != expectedSourceId))
                    throw new LibraryCommandRefusal(409, "channel-source-changed");
                var source = store.Db.Query("SELECT version FROM sources WHERE id=? COLLATE BINARY", sourceId).SingleOrDefault();
                if (source is null) throw new LibraryCommandRefusal(409, "channel-source-changed");
                var feedVersion = (long)row["version"]!;
                var sourceVersion = (long)source["version"]!;
                if (expectedFeedVersion.HasValue && expectedFeedVersion != feedVersion)
                    throw new LibraryCommandRefusal(409, "channel-version-changed");
                if (expectedSourceVersion.HasValue && expectedSourceVersion != sourceVersion)
                    throw new LibraryCommandRefusal(409, "provider-version-changed");
                if (feedVersion <= 0 || feedVersion == long.MaxValue || sourceVersion <= 0)
                    throw new InvalidOperationException();
                if (guideAction is not ("preserve" or "set" or "clear" or "provider")) throw new InvalidOperationException();
                var state = guideAction switch
                {
                    "set" => "manual",
                    "clear" => "cleared",
                    "provider" => "provider",
                    _ => null
                };
                if (store.Db.Execute("UPDATE channels SET enabled=?,guide_key=CASE ? WHEN 'clear' THEN NULL WHEN 'set' THEN ? WHEN 'provider' THEN suggested_guide_key ELSE guide_key END,guide_override_state=COALESCE(?,guide_override_state),version=version+1 WHERE id=? COLLATE BINARY AND source_id=? COLLATE BINARY AND version=?",
                    enabled, guideAction, guideKey, state, id, sourceId, feedVersion) != 1)
                    throw new InvalidOperationException();
                if (guideAction!="preserve")
                    GuideCollisionGuard.Rebuild(store.Db,sourceId,store.Db.Scalar<long>("SELECT catalog_generation FROM sources WHERE id=?",sourceId),ct);
                var legacy = store.Db.Query("SELECT id,name,guide_key,suggested_guide_key,guide_override_state,enabled,version FROM channels WHERE id=? COLLATE BINARY", id).Single();
                if ((long)legacy["version"]! != feedVersion + 1) throw new InvalidOperationException();
                var receipt = new ChannelReceipt(id, (long)legacy["version"]!, sourceId,
                    sourceVersion, (long)legacy["enabled"]! == 1, legacy["guide_key"] as string,
                    (string)legacy["guide_override_state"]!);
                return new ChannelReply(receipt, legacy);
            });
        }
        catch (LibraryCommandRefusal) { throw; }
        catch (Exception) { throw new LibraryCommandOutcomeUnknown(); }
    }
}
