namespace Dvr.Host;

// A provider can drop, rename or switch off the very copy a booking was made on. The show is still on, so the booking
// moves to the station's best other copy.
internal static class BookedChannel
{
    // The reasons a booked channel is refused that another copy, or a later look, can put right.
    internal static bool Refused(Exception ex) => ex is InvalidOperationException { Message: "programme-channel-unavailable" or "channel-disabled" or "provider-guide-station-mismatch" };

    internal static bool Move(DvrStore store, string jobId) => store.Db.Transaction(() =>
    {
        var job = store.Db.Query("SELECT j.channel_id,p.airing_id FROM jobs j JOIN programmes p ON p.id=j.programme_id WHERE j.id=? AND j.state='scheduled'", jobId).SingleOrDefault();
        if (job?["airing_id"] is not string airing || FeedCaptureHistory.Primary(store, airing)?["id"] is not string feed || feed == (string)job["channel_id"]!) return false;
        var programme = GuideCatalog.Materialize(store.Db, feed, airing);
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE programme_id=? AND id<>?)", programme, jobId) == 1) return false;
        store.Db.Execute("UPDATE jobs SET channel_id=?,programme_id=?,version=version+1 WHERE id=?", feed, programme, jobId);
        store.Db.Execute("UPDATE OR IGNORE series_episode_claims SET programme_id=? WHERE job_id=?", programme, jobId);
        store.Db.Execute("DELETE FROM preroll_checks WHERE job_id=?", jobId);
        return true;
    });
}
