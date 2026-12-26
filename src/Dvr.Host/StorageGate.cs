using System.ComponentModel;
using System.Diagnostics;
using System.Security;

namespace Dvr.Host;

internal sealed class StorageGate(DvrStore store)
{
    internal string? ConfigurationIssue() => ConfigurationIssue(store.Db.Query("SELECT reserve_bytes,quota_bytes,storage_approved,root_volume,root_file_id FROM settings WHERE id=1").Single());

    internal string? ConfigurationIssue(IReadOnlyDictionary<string, object?> settings)
    {
        if (settings["storage_approved"] is not long approved || approved != 1
            || settings["reserve_bytes"] is not long || settings["quota_bytes"] is not long)
            return "storage-policy-not-configured";
        if (settings["root_volume"] is not string volume || string.IsNullOrEmpty(volume)
            || settings["root_file_id"] is not string fileId || string.IsNullOrEmpty(fileId))
            return "storage-root-identity-unavailable";
        try
        {
            return OwnedFileDeletion.ReadDirectory(store.MediaRoot) == new FileIdentity(volume, fileId)
                ? null : "storage-root-identity-changed";
        }
        catch (InvalidOperationException)
        {
            return "storage-root-unverifiable";
        }
        catch (Exception exception) when (ObservationUnavailable(exception))
        {
            return "storage-observation-unavailable";
        }
    }

    // Drive capacity does not establish root consent and does not enumerate or create the root.
    internal long? AvailableFreeBytes()
    {
        try { return Volumes.FreeBytes(store.MediaRoot); }
        catch (Exception exception) when (ObservationUnavailable(exception)) { return null; }
    }

    internal StorageStatus Check(long additionalBytes = 0)
    {
        var settings = store.Db.Query("SELECT reserve_bytes,quota_bytes,storage_approved,root_volume,root_file_id FROM settings WHERE id=1").Single();
        var issue = ConfigurationIssue(settings);
        if (issue is not null) return new(false, issue, 0, 0);
        var reserve = (long)settings["reserve_bytes"]!;
        var quota = Math.Min((long)settings["quota_bytes"]!, store.CaptureQuotaCap ?? store.ArchiveVolumeCap ?? long.MaxValue);
        try
        {
            var used = MeasureUsed(store.MediaRoot);
            var archive = store.Db.Query("SELECT path,volume,file_id FROM segment_archive_root WHERE id=1").SingleOrDefault();
            if (archive?["path"] is string archivePath && Volumes.Same(archivePath,store.MediaRoot) &&
                !archivePath.StartsWith(Path.TrimEndingDirectorySeparator(store.MediaRoot)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            {
                var reserved = store.Db.Scalar<long>("SELECT COALESCE(SUM(bytes),0) FROM segment_archives WHERE state<>'deleted'");
                var measured = Directory.Exists(archivePath) && OwnedFileDeletion.ReadDirectory(archivePath)==new FileIdentity((string)archive["volume"]!,(string)archive["file_id"]!)
                    ? MeasureUsed(archivePath) : 0;
                used += Math.Max(reserved,measured);
            }
            var available = AvailableFreeBytes();
            if (available is null) return new(false, "storage-observation-unavailable", used, 0);
            issue = ConfigurationIssue(settings);
            if (issue is not null) return new(false, issue, used, available.Value);
            var quotaHeadroom = quota - used;
            var diskHeadroom = available.Value - reserve;
            var capacity = Math.Max(0, Math.Min(quotaHeadroom, diskHeadroom));
            if (additionalBytes > quotaHeadroom) return new(false, "dvr-quota-exceeded", used, available.Value, capacity);
            if (additionalBytes > diskHeadroom) return new(false, "free-space-reserve-reached", used, available.Value, capacity);
            return new(true, null, used, available.Value, capacity);
        }
        catch (Exception exception) when (ObservationUnavailable(exception))
        {
            return new(false, "storage-observation-unavailable", 0, 0);
        }
    }

    internal StorageStatus CheckCapture(string? recordingId, long additionalBytes = 0)
    {
        var spool = recordingId == null ? null : CaptureSpool.Find(store,recordingId);
        if (spool == null) return Check(additionalBytes);
        var policy = store.Db.Query("SELECT storage_approved,reserve_bytes FROM settings WHERE id=1").Single();
        if (policy["storage_approved"] is not 1L || policy["reserve_bytes"] is not long reserve)
            return new(false,"storage-policy-not-configured",0,0);
        try
        {
            var path = CaptureSpool.Verify(spool);
            var used = MeasureUsed(path);
            var free = Volumes.FreeBytes(path);
            var capacity = Math.Max(0,Math.Min((long)spool["quota"]!-used,free-reserve));
            var ok = additionalBytes <= capacity && capacity > 0;
            return new(ok,ok ? null : "capture-spool-full",used,free,capacity);
        }
        catch (Exception ex) when (CaptureSpool.Unavailable(ex)) { return new(false,"capture-spool-unavailable",0,0); }
    }

    internal CaptureWriteBudget CreateCaptureWriteBudget(string? recordingId = null) => new(this,recordingId);

    internal sealed class CaptureWriteBudget(StorageGate storage,string? recordingId = null)
    {
        private static readonly TimeSpan ObservationInterval = TimeSpan.FromSeconds(1);
        private const long MuxerHeadroom = 1024 * 1024;
        private long observedAt;
        private long remainingBytes;

        internal bool CanAccept(int sourceBytes)
        {
            var now = Stopwatch.GetTimestamp();
            if (observedAt == 0 || Stopwatch.GetElapsedTime(observedAt, now) >= ObservationInterval)
            {
                var observation = storage.CheckCapture(recordingId);
                if (!observation.Allowed) return false;
                remainingBytes = observation.AdditionalCapacityBytes;
                observedAt = Stopwatch.GetTimestamp();
            }

            // Debit each write between full inventories. Allow room for TS muxing
            // overhead and output already buffered in the producer.
            var reservedBytes = 2L * sourceBytes;
            if (remainingBytes < MuxerHeadroom + reservedBytes) return false;
            remainingBytes -= reservedBytes;
            return true;
        }
    }

    private static bool ObservationUnavailable(Exception exception) => exception is IOException
        or UnauthorizedAccessException or Win32Exception or SecurityException
        or ArgumentException or NotSupportedException or OverflowException;

    internal static long MeasureUsed(string root)
    {
        if(!Directory.Exists(root))return 0;var options=new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=true,ReturnSpecialDirectories=false};
        return Directory.EnumerateFiles(root,"*",options).Sum(path=>{try{return new FileInfo(path).Length;}catch{return 0L;}});
    }
}

internal sealed record StorageStatus(bool Allowed, string? Reason, long UsedBytes, long AvailableBytes, long AdditionalCapacityBytes = 0);
