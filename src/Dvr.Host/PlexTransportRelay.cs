using System.Diagnostics;
using System.Text.Json;

namespace Dvr.Host;

// Normalize a single viewer's transport clock. All input is verified, sealed
// local media from the same recording, including bytes inspected by FFprobe.
internal sealed class PlexTransportRelay : IAsyncDisposable
{
    internal sealed record Format(string Description, byte[] Discontinuity);
    private readonly Process process;
    private readonly CancellationTokenSource pipe;
    private readonly Task output, errors;
    private readonly string format;

    private static ProcessStartInfo Tool(IConfiguration config,string setting,params string[] args)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(config[setting]!))
        { UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    internal static async Task<Format?> Inspect(Stream media,IConfiguration config,ProcessSupervisor supervisor,CancellationToken ct)
    {
        // Limit both the work and the formats for which we promise continuity.
        // A missing configuration hash or a partial stream description requires retuning.
        var sample = new byte[Math.Min(media.Length, 188L * 4096)];
        await media.ReadExactlyAsync(sample,ct);
        var counters = new Dictionary<int,int>();
        for (int i=0;i+188<=sample.Length;i+=188)
        {
            if (sample[i]!=0x47 || (sample[i+1]&0x80)!=0 || (sample[i+3]&0xc0)!=0) return null;
            int pid=(sample[i+1]&31)<<8 | sample[i+2];
            if (pid!=8191 && (sample[i+3]&0x10)!=0) counters.TryAdd(pid, (sample[i+3]-1)&15);
            if (counters.Count>16) return null;
        }
        if (counters.Count==0) return null;
        var fields="stream=index,id,codec_type,codec_name,profile,level,width,height,pix_fmt,field_order,r_frame_rate,sample_aspect_ratio,color_range,color_space,color_primaries,color_transfer,sample_rate,channels,channel_layout,time_base,extradata_hash";
        var start=Tool(config,"Dvr:FfprobePath","-v","error","-protocol_whitelist","pipe","-probesize","512000",
            "-analyzeduration","1000000","-f","mpegts","-show_data_hash","sha256","-show_entries",fields,"-of","json","pipe:0");
        using var probe=supervisor.Start(start,"plex-format-probe");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var json=probe.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors=probe.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            try { await probe.StandardInput.BaseStream.WriteAsync(sample,timeout.Token); } catch(IOException) { }
            probe.StandardInput.Close();
            await probe.WaitForExitAsync(timeout.Token);
            if (probe.ExitCode!=0) return null;
            using var document=JsonDocument.Parse(await json);
            if (!document.RootElement.TryGetProperty("streams",out var streams) || streams.ValueKind!=JsonValueKind.Array) return null;
            if (streams.GetArrayLength() is <1 or >2) return null;
            string? Value(JsonElement stream,string key) => stream.TryGetProperty(key,out var item) ? item.ToString() : null;
            var video=streams[0];
            if (Value(video,"codec_name")!="h264" || Value(video,"extradata_hash") is not {Length:71} ||
                Value(video,"width") is null or "0" || Value(video,"height") is null or "0") return null;
            if (streams.GetArrayLength()==2 && (Value(streams[1],"codec_name")!="aac" || Value(streams[1],"profile")!="LC" ||
                Value(streams[1],"sample_rate") is null or "0" || Value(streams[1],"channel_layout") is null or "unknown")) return null;
            // A TS adaptation-only packet declares each PID discontinuous without
            // adding payload or consuming a continuity-counter increment (ISO/IEC 13818-1).
            byte[] markers=new byte[counters.Count*188];
            Array.Fill(markers,(byte)0xff);
            int pos=0;
            foreach (var (pid,counter) in counters)
            {
                markers[pos]=0x47; markers[pos+1]=(byte)(pid>>8); markers[pos+2]=(byte)pid;
                markers[pos+3]=(byte)(0x20|counter); markers[pos+4]=183; markers[pos+5]=0x80; pos+=188;
            }
            return new(streams.GetRawText(),markers);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (JsonException) { return null; }
        finally
        {
            try { if (!probe.HasExited) probe.Kill(true); } catch(InvalidOperationException) { }
            await probe.WaitForExitAsync();
            try { await Task.WhenAll(json,errors); } catch(OperationCanceledException) { }
        }
    }

    internal static async Task<bool> CleanBoundarySegment(Stream media,IConfiguration config,ProcessSupervisor supervisor,CancellationToken ct)
    {
        if (media.Length is <=0 or >32*1024*1024) return false;
        var start=Tool(config,"Dvr:FfmpegPath","-v","error","-xerror","-err_detect","explode","-threads","2",
            "-protocol_whitelist","pipe","-f","mpegts","-i","pipe:0","-map","0:v:0","-map","0:a:0?","-f","null","pipe:1");
        using var check=supervisor.Start(start,"plex-switch-check");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var output=check.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var errors=check.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            await media.CopyToAsync(check.StandardInput.BaseStream,65536,timeout.Token);
            check.StandardInput.Close();
            await check.WaitForExitAsync(timeout.Token);
            return check.ExitCode==0;
        }
        catch (IOException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        finally
        {
            try { if(!check.HasExited) check.Kill(true); } catch(InvalidOperationException) { }
            await check.WaitForExitAsync();
            await Task.WhenAll(output,errors);
        }
    }

    internal PlexTransportRelay(Format initial,IConfiguration config,ProcessSupervisor supervisor,Stream destination,CancellationToken ct)
    {
        format=initial.Description;
        var start=Tool(config,"Dvr:FfmpegPath","-v","error","-protocol_whitelist","pipe","-dts_delta_threshold","0.5",
            "-probesize","262144","-analyzeduration","1000000","-f","mpegts","-i","pipe:0","-map","0:v:0",
            "-map","0:a:0?","-c","copy","-muxdelay","0","-muxpreload","0","-flush_packets","1","-f","mpegts","pipe:1");
        process=supervisor.Start(start,"plex-tuner-remux");
        pipe=CancellationTokenSource.CreateLinkedTokenSource(ct);
        errors=process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        output=Send(destination);
    }
    private async Task Send(Stream destination)
    {
        try
        {
            var bytes=new byte[64*1024];
            int count;
            while ((count=await process.StandardOutput.BaseStream.ReadAsync(bytes,pipe.Token))>0)
            {
                await destination.WriteAsync(bytes.AsMemory(0,count),pipe.Token);
                await destination.FlushAsync(pipe.Token);
            }
        }
        finally { pipe.Cancel(); }
    }
    internal bool Matches(Format? next) => next?.Description==format;
    internal ValueTask Switch(Format next) => process.StandardInput.BaseStream.WriteAsync(next.Discontinuity,pipe.Token);
    internal Task Write(Stream data) => data.CopyToAsync(process.StandardInput.BaseStream,65536,pipe.Token);
    public async ValueTask DisposeAsync()
    {
        try
        {
            process.StandardInput.Close();
            // Flush remaining frames only while the original request is still admitted.
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2),pipe.Token);
            await output.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch(Exception e) when(e is IOException or OperationCanceledException or TimeoutException) { }
        finally
        {
            pipe.Cancel();
            try { if(!process.HasExited) process.Kill(true); } catch(InvalidOperationException) { }
            await process.WaitForExitAsync();
            try { await Task.WhenAll(output,errors); } catch(Exception e) when(e is IOException or OperationCanceledException) { }
            process.Dispose();pipe.Dispose();
        }
    }
}
