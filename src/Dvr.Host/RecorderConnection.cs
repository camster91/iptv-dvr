using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dvr.Core;

namespace Dvr.Host;

// One connection to the provider: read it, feed the cutter, notice trouble and say whether to try again.
internal sealed partial class RecorderService
{
    private async Task<AttemptResult> CaptureAttempt(Uri uri, string epoch, string recordingId, int epochNumber,
        string leaseId, RecordingEnd end, StorageGate.CaptureWriteBudget writeBudget, Action<DateTimeOffset> noteMedia,
        CancellationToken appCt, StreamBoard.Slot? stream = null, Func<string, Task<bool>>? betterReady = null, PictureWatch? picture = null, FeedDamage? damage = null)
    {
        Task? watching = null;
        var flow = new FlowMeter();
        Task<bool>? switching = null;
        var slate = new KnownProviderSlate();
        bool unavailable = false;
        Process? process = null; var localClosed = true; CancellationTokenSource? indexerStop = null; Task? indexer = null;
        using var untilEnd = CancellationTokenSource.CreateLinkedTokenSource(appCt, end.Over);
        using var precheck = CancellationTokenSource.CreateLinkedTokenSource(untilEnd.Token);
        try
        {
            if (DateTimeOffset.UtcNow >= end) return new(true, false, true, "scheduled-end", null);
            precheck.CancelAfter(FeedPrecheckBudget);
            using var client = await SafeHttp.CreateAsync(uri, allowLoopback, Timeout.InfiniteTimeSpan, precheck.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,precheck.Token);
            {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(false, false, true, "source-auth-rejected", null);
            if ((int)response.StatusCode is 423 or 429 or 509) return new(false, false, true, "source-connection-limited", ParseRetryAfter(response));
            if ((int)response.StatusCode >= 500) return new(false, true, true, "source-transient-http", ParseRetryAfter(response));
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Recording source returned HTTP {Status}", (int)response.StatusCode);
                return new(false, false, true, "source-http-rejected", ParseRetryAfter(response), (int)response.StatusCode,
                    response.StatusCode == HttpStatusCode.Found ? response.Headers.Location : null);
            }
            var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            if (mediaType.Contains("mpegurl") || mediaType.Contains("html") || mediaType.Contains("json")) return new(false, false, true, "direct-mpegts-required", null);
            await using var source = await response.Content.ReadAsStreamAsync(precheck.Token);
            // Inspect two MPEG-TS sync positions before starting FFmpeg. Forward the
            // same bytes and stream after the probe, keeping this a single upstream GET.
            var firstBytes = new byte[64 * 1024];
            int length;
            try { length = await source.ReadAtLeastAsync(firstBytes,376,throwOnEndOfStream:false,precheck.Token); }
            catch (IOException ex) { throw new HttpRequestException("source-connection-failed", ex); }
            if (length == 0) return new(false,true,true,"source-empty",null);
            if (!LooksLikeTransportStream(firstBytes.AsSpan(0,length)))
                return new(false,false,true,"direct-mpegts-signature-required",null);
            if (unavailable = slate.Observe(firstBytes.AsSpan(0,length))) return new(false,true,true,KnownProviderSlate.Code,null);
            precheck.CancelAfter(Timeout.InfiniteTimeSpan);
            var buffer = firstBytes;
            var firstPacketAt = DateTimeOffset.UtcNow;
            stream?.Note(length, flow.Observe(firstBytes.AsSpan(0, length), Environment.TickCount64));
            if (!writeBudget.CanAccept(length)) return new(false, false, true, StorageLimit, null);
            damage?.Observe(firstBytes.AsSpan(0, length));
            process = StartFfmpeg(epoch,leaseId);
            indexerStop = CancellationTokenSource.CreateLinkedTokenSource(appCt); indexer = IndexSegments(epoch, recordingId, epochNumber, indexerStop.Token);
            if (picture is not null) watching = WatchPicture(picture, epoch, indexerStop.Token);
            await WriteWithIdleTimeout(process.StandardInput.BaseStream,firstBytes.AsMemory(0,length),untilEnd.Token);
            noteMedia(firstPacketAt);
            var readAt = Environment.TickCount64;
            var askAgainAt = 0L;
            // ffmpeg adds a line to this list for every piece of video it has saved.
            var saved = Path.Combine(epoch, "index.m3u8");
            var (savedAt, grewAt, lookAt) = (default(DateTime), readAt, readAt);
            while (DateTimeOffset.UtcNow < end)
            {
                flow.Blocked(Environment.TickCount64 - readAt);
                var read = await ReadWithIdleTimeout(source, buffer, untilEnd.Token);
                readAt = Environment.TickCount64;
                if (read == 0) return new(false, true, true, "source-closed", null);
                if (unavailable = slate.Observe(buffer.AsSpan(0, read))) return new(false, true, true, KnownProviderSlate.Code, null);
                if (!writeBudget.CanAccept(read)) return new(false, false, true, StorageLimit, null);
                await WriteWithIdleTimeout(process.StandardInput.BaseStream,buffer.AsMemory(0,read),untilEnd.Token);
                var waited = flow.Observe(buffer.AsSpan(0, read), readAt);
                damage?.Observe(buffer.AsSpan(0, read));
                stream?.Note(read, waited);
                if (readAt - lookAt >= 2000)
                {
                    lookAt = readAt;
                    if (File.GetLastWriteTimeUtc(saved) is var at && at != savedAt) (savedAt, grewAt) = (at, readAt);
                    // A scrambled or broken channel keeps sending data that never becomes video.
                    else if (readAt - grewAt > noVideoAfter.TotalMilliseconds) return new(false, true, true, FeedUnplayable, null);
                }
                var poor = flow.Poor(Environment.TickCount64);
                var broken = picture?.Trouble;
                // An answer about a backup is only good for the trouble it was asked for.
                if (switching is { IsCompleted: true } && !poor && broken is null) switching = null;
                var trouble = broken ?? (poor && waited > 0 ? FeedBuffering : null);
                if (trouble is null || betterReady is null || Environment.TickCount64 < askAgainAt) continue;
                // Finding a backup may wait on a guide update, so this feed keeps recording meanwhile.
                if (switching is null) switching = betterReady(trouble);
                else if (switching.IsCompleted)
                {
                    if (switching.IsCompletedSuccessfully && switching.Result) return new(false, true, true, trouble, null);
                    // None now. A guide update may bring one, and a failed look says nothing about the next.
                    switching = null; askAgainAt = Environment.TickCount64 + 30_000;
                }
            }
            return new(true, false, true, "scheduled-end", null);
            }
        }
        catch (IdleTimeoutException) { return new(false, true, true, "source-stalled", null); }
        catch (TimeoutException) { return new(false, true, true, "worker-input-stalled", null); } // a busy PC; a new worker carries on
        catch (OperationCanceledException) when (precheck.IsCancellationRequested && !untilEnd.IsCancellationRequested)
        { return new(false,true,true,"source-precheck-timeout",null); }
        // The scheduled timer is authoritative even when it fires just before
        // the wall clock reaches the exact millisecond boundary.
        catch (OperationCanceledException) when (untilEnd.IsCancellationRequested && !appCt.IsCancellationRequested)
        { return new(true, false, true, "scheduled-end", null); }
        catch (OperationCanceledException) when (appCt.IsCancellationRequested) { throw; }
        catch (HttpRequestException) { return new(false, true, true, "source-connection-failed", null); }
        catch (ProcessOwnershipUncertainException) { store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=?",leaseId);return new(false,false,false,"worker-ownership-uncertain",null); }
        // ffmpeg gave up on it before saving anything.
        catch (IOException) when (process is not null && !File.Exists(Path.Combine(epoch, "index.m3u8")) && process.WaitForExit(1000)) { return new(false, true, true, FeedUnplayable, null); }
        catch (Exception ex) { logger.LogWarning("Capture attempt ended {Code}", RedactedCode(ex)); return new(false, true, true, RedactedCode(ex), null); }
        finally
        {
            if (unavailable) indexerStop?.Cancel();
            if (process is not null) { supervisor.ForgetCapture(process); try { process.StandardInput.Close(); } catch { } localClosed = await StopExactProcess(process); if(localClosed)MarkWorkerExited(leaseId);else store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=?", leaseId); process.Dispose(); }
            indexerStop?.Cancel(); if (indexer is not null) try { await indexer; } catch (OperationCanceledException) { }
            if (watching is not null) await watching;
            if (!unavailable) await IndexSegmentsOnce(epoch, recordingId, epochNumber);
            store.Db.Execute("UPDATE recording_epochs SET ended_ms=COALESCE(ended_ms,?) WHERE recording_id=? AND epoch=?",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId,epochNumber); indexerStop?.Dispose();
        }
    }

    private async Task WatchPicture(PictureWatch picture, string epoch, CancellationToken ct)
    {
        try { await picture.Follow(epoch, config, supervisor, pictureCheckEvery, ct); }
        catch (OperationCanceledException) { }
        // Watching is an extra: whatever goes wrong with it, the recording carries on.
        catch (Exception ex) { logger.LogWarning("Picture check stopped {Code}", RedactedCode(ex)); }
    }

    private static async Task WriteWithIdleTimeout(Stream target,ReadOnlyMemory<byte> value,CancellationToken outer)
    {
        await target.WriteAsync(value,outer).AsTask().WaitAsync(NoProgressTimeout,outer);
        await target.FlushAsync(outer).WaitAsync(NoProgressTimeout,outer);
    }

    private async Task<int> ReadWithIdleTimeout(Stream source, byte[] buffer, CancellationToken outer)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(outer); idle.CancelAfter(NoProgressTimeout);
        try { return await source.ReadAsync(buffer, idle.Token); } catch (OperationCanceledException) when (!outer.IsCancellationRequested) { throw new IdleTimeoutException(); }
        // The provider broke the connection off. That is the feed's fault, unlike trouble with our own files.
        catch (IOException ex) { throw new HttpRequestException("source-connection-failed", ex); }
    }

    // Only the picture and every sound track. Teletext and picture subtitles make ffmpeg refuse to record at all,
    // and ad-marker data makes it refuse to save the finished file. Closed captions travel inside the picture.
    internal static readonly string[] PictureAndSound = ["-map", "0:v?", "-map", "0:a?", "-c", "copy"];

    private Process StartFfmpeg(string epoch,string leaseId,string inputFormat="mpegts")
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in (string[])["-hide_banner", "-loglevel", "warning", "-nostdin", "-f", inputFormat, "-i", "pipe:0", .. PictureAndSound, "-f", "hls", "-hls_time", "4", "-hls_list_size", "0", "-hls_playlist_type", "event", "-hls_flags", "temp_file", "-hls_segment_filename", Path.Combine(epoch, "segment-%06d.ts"), Path.Combine(epoch, "index.m3u8")]) start.ArgumentList.Add(arg);
        var process = StartOwnedWorker(start,leaseId,"capture",ffmpeg);_ = DrainDiagnostics(process.StandardError);return process;
    }

    private Process StartOwnedWorker(ProcessStartInfo start,string leaseId,string phase,string expectedPath)
    {
        var generation=store.Db.Transaction(()=>{if(store.Db.Execute("UPDATE ingest_leases SET worker_generation=worker_generation+1,worker_phase=?,worker_state='starting',child_pid=NULL,child_started_ms=NULL,child_path=? WHERE id=? AND state='active'",phase,expectedPath,leaseId)!=1)throw new InvalidOperationException("producer-fence-not-active");return store.Db.Scalar<long>("SELECT worker_generation FROM ingest_leases WHERE id=?",leaseId);});
        try{return supervisor.Start(start,phase,p=>
        {
            var childPid=p.Id;
            var childStartedMs=new DateTimeOffset(p.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
            if(store.Db.Execute("UPDATE ingest_leases SET child_pid=?,child_started_ms=?,child_path=? WHERE id=? AND state='active' AND worker_generation=?",childPid,childStartedMs,expectedPath,leaseId,generation)!=1)
                throw new InvalidOperationException("producer-fence-not-active");
        },()=>
        {
            if(store.Db.Execute("UPDATE ingest_leases SET worker_state='running' WHERE id=? AND state='active' AND worker_generation=?",leaseId,generation)!=1)
                throw new InvalidOperationException("producer-fence-not-active");
        },()=>store.Db.Execute("UPDATE ingest_leases SET worker_state='exited' WHERE id=? AND worker_generation=?",leaseId,generation),phase=="capture" ? _=>store.Db.Transaction(()=>
        {
            var row=store.Db.Query("SELECT * FROM ingest_leases WHERE id=? AND state='active' AND worker_state='running' AND worker_phase='capture' AND worker_generation=? AND released_ms IS NULL AND local_closed_ms IS NULL",leaseId,generation).SingleOrDefault();
            return row is null ? null : CaptureWorkerIdentity.Read(row);
        }) : null);}
        catch(ProcessOwnershipUncertainException){store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=? AND worker_generation=?",leaseId,generation);throw;}
    }

    private void MarkWorkerExited(string leaseId)=>store.Db.Execute("UPDATE ingest_leases SET worker_state='exited' WHERE id=? AND state='active'",leaseId);

    private async Task<bool> StopExactProcess(Process process)
    {
        try { if (!process.HasExited) { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); try { await process.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { process.Kill(true); using var killed = new CancellationTokenSource(TimeSpan.FromSeconds(10)); await process.WaitForExitAsync(killed.Token); } } return process.HasExited; }
        catch { return false; }
    }

    private async Task IndexSegments(string epoch, string recordingId, int epochNumber, CancellationToken ct)
    { while (!ct.IsCancellationRequested) { await IndexSegmentsOnce(epoch, recordingId, epochNumber); await Task.Delay(500, ct); } }

    private Task IndexSegmentsOnce(string epoch, string recordingId, int epochNumber)
    {
        var manifest = Path.Combine(epoch, "index.m3u8"); if (!File.Exists(manifest)) return Task.CompletedTask; string[] lines; try { lines = File.ReadAllLines(manifest); } catch (IOException) { return Task.CompletedTask; }
        var ordinal = 0;
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXTINF:", StringComparison.Ordinal)) continue;
            if (!double.TryParse(lines[i].AsSpan(8).TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) || duration <= 0) continue;
            var name = lines[++i].Trim(); if (name.Length == 0 || name.StartsWith('#') || Path.IsPathRooted(name) || name.Contains("..", StringComparison.Ordinal)) continue;
            var path = Path.Combine(epoch, name); if (!File.Exists(path)) continue; var info = new FileInfo(path); if (info.Length <= 0) continue;
            var relative = Path.Combine(".working", recordingId, Path.GetFileName(epoch), name).Replace('\\', '/'); var id = StableId(recordingId + "|" + epochNumber + "|" + ordinal); var identity=OwnedFileDeletion.ReadFile(path);
            store.Db.Transaction(() =>
            {
                store.Db.Execute("INSERT OR IGNORE INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id) VALUES(?,?,?,?,?,?,?,?,?,?)", id, recordingId, epochNumber, ordinal, relative, duration, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), info.Length,identity.Volume,identity.FileId);
                store.Db.Execute("UPDATE recordings SET has_media=1,version=version+1 WHERE id=? AND status='growing' AND deletion_state='none' AND has_media=0 AND EXISTS (SELECT 1 FROM recording_segments WHERE id=? AND recording_id=? AND epoch=? AND ordinal=? AND relative_path=? AND duration_seconds>0 AND byte_length=? AND byte_length>0 AND file_volume=? AND file_id=?)", recordingId, id, recordingId, epochNumber, ordinal, relative, info.Length, identity.Volume, identity.FileId);
            }); ordinal++;
        }
        return Task.CompletedTask;
    }

    private static async Task<string> DrainTail(StreamReader reader){var tail=new Queue<string>();while(await reader.ReadLineAsync() is { } line){tail.Enqueue(line.Length>200?line[..200]:line);if(tail.Count>3)tail.Dequeue();}return string.Join(" | ",tail);}
    private static async Task DrainDiagnostics(StreamReader reader){while(await reader.ReadLineAsync() is not null){}}

    internal static bool LooksLikeTransportStream(ReadOnlySpan<byte> value) { for (var offset = 0; offset < Math.Min(188, value.Length); offset++) if (value[offset] == 0x47 && offset + 188 < value.Length && value[offset + 188] == 0x47) return true; return false; }
    // A missing channel or an error page instead of a picture is often over within minutes; the show may still be on.
    private static bool MayComeBack(AttemptResult result) => result.HttpStatus is 404 or 410 ||
        result.Code is "direct-mpegts-required" or "direct-mpegts-signature-required";

    private static bool ShouldRefreshDelivery(AttemptResult result) =>
        result.RetryAfter is null && (result.HttpStatus is 404 or 410 ||
            result.Code is "source-closed" or "source-empty" or "source-stalled" or
                "source-header-timeout" or "source-precheck-timeout" or "source-connection-failed");

    private const string StorageLimit = "storage-limit-reached";
    internal const string FeedBuffering = "source-buffering", FeedUnplayable = "source-unplayable";

    internal static bool CanSwitchFeed(string code, bool retryable, TimeSpan? retryAfter, int sourceFailures, int? httpStatus)
    {
        if (retryAfter is not null) return false;
        if (code == "source-http-rejected") return httpStatus is 302 or 404 or 410;
        if (code is KnownProviderSlate.Code or FeedBuffering or FeedUnplayable or PictureWatch.Frozen or PictureWatch.Silent or "source-precheck-timeout" or "direct-mpegts-required" or "direct-mpegts-signature-required") return true;
        return retryable && sourceFailures >= 2 && code is ("source-transient-http" or "source-header-timeout" or "source-precheck-timeout" or
            "source-empty" or "source-closed" or "source-stalled" or "source-connection-failed");
    }
    internal static IPNetwork? ReadProviderRedirectNetwork(string? value) =>
        IPNetwork.TryParse(value, out var network) && network.PrefixLength == 24 &&
        network.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        !InputPolicy.IsForbiddenAddress(network.BaseAddress) ? network : null;

    internal static Uri? ResolveRedirect(Uri source, Uri? location, bool allowLoopback, out string admission,
        IReadOnlySet<string>? approvedHttpHosts = null, IPNetwork? approvedHttpNetwork = null)
    {
        admission = "redirect-location-missing";
        if (location is null)
            return null;
        admission = "redirect-location-invalid";
        if (!Uri.TryCreate(source, location, out var target))
            return null;
        try
        {
            var isHttp = target.Scheme == Uri.UriSchemeHttp;
            var approvedHost = approvedHttpHosts?.Contains(target.DnsSafeHost) == true ||
                (approvedHttpNetwork is { } network && IPAddress.TryParse(target.DnsSafeHost, out var address) &&
                    network.Contains(address) && !InputPolicy.IsForbiddenAddress(address));
            var approvedHttp = isHttp && target.Port == 80 && approvedHost;
            // Where the owner allows links without encryption, a redirect to one is followed as it is.
            var checkHttps = isHttp && !InputPolicy.AllowHttp && (source.Scheme == Uri.UriSchemeHttps || approvedHttp);
            var candidate = checkHttps
                ? new UriBuilder(target) { Scheme = Uri.UriSchemeHttps, Port = target.IsDefaultPort ? -1 : target.Port }.Uri
                : target;
            // CaptureAttempt opens a fresh SafeHttp client, which validates and pins the destination's DNS.
            var approved = InputPolicy.ParseSourceUrl(candidate.AbsoluteUri, allowLoopback);
            admission = approvedHttp ? "approved-provider-http" : checkHttps ? "https-upgrade" : "url-approved";
            return approvedHttp ? target : approved;
        }
        catch (ArgumentException)
        {
            admission = "redirect-url-policy";
            return null;
        }
    }
    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter?.Delta is { } delta ? TimeSpan.FromSeconds(Math.Clamp(delta.TotalSeconds, 1, 120)) : response.Headers.RetryAfter?.Date is { } date ? TimeSpan.FromSeconds(Math.Clamp((date - DateTimeOffset.UtcNow).TotalSeconds, 1, 120)) : null;
    internal static TimeSpan LongOutageDelay(double seconds = 30) => TimeSpan.FromMilliseconds(seconds * 1000 * (0.8 + RandomNumberGenerator.GetInt32(0, 401) / 1000.0));

    private static TimeSpan JitteredBackoff(int attempt) { var seconds = new[] { 1, 2, 4, 8, 16, 30 }[Math.Min(attempt, 5)]; return TimeSpan.FromMilliseconds(seconds * 1000 * (0.8 + RandomNumberGenerator.GetInt32(0, 401) / 1000.0)); }
    private static string StableId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
    private static string RedactedCode(Exception ex) => ex is InvalidOperationException or ScheduleException ? ex.Message.Split(':')[0] : ex.GetType().Name;
    private sealed record AttemptResult(bool ReachedEnd, bool Retryable, bool LocalClosed, string Code, TimeSpan? RetryAfter,
        int? HttpStatus = null, Uri? RedirectLocation = null);
    private sealed class IdleTimeoutException : Exception;
}
