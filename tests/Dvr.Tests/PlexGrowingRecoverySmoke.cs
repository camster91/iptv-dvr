using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

internal static class PlexGrowingRecoverySmoke
{
    internal static async Task Run(DvrStore store,IConfiguration config,string plex)
    {
        var id=Guid.NewGuid().ToString("N");
        var job="job-"+id;
        var segment=Guid.NewGuid().ToString("N");
        var relative=$".working/{id}/epoch-000000/000000.ts";
        var path=Path.Combine(store.MediaRoot,relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes=new byte[188*10];
        for (var n=0;n<bytes.Length;n+=188) bytes[n]=0x47;
        File.WriteAllBytes(path,bytes);
        var identity=OwnedFileDeletion.ReadFile(path);
        store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,'c','Growing',0,200,'recording',?,1)",job,id);
        store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,has_media) VALUES(?,?,'Growing','growing',1)",id,job);
        store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms) VALUES(?,?,1,'active',1)",job,job);
        store.Db.Execute("""
            INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id)
            VALUES(?,?,0,0,?,6,1,?,?,?)
            """,segment,id,relative,bytes.Length,identity.Volume,identity.FileId);
        var name=PlexNames.Path("Growing",id,null,null,null,TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch,HomeTime.Zone),"");
        var preview=PlexNames.Full(plex,name+" (Recording).ts");
        PlexExportWorker NewWorker() => new(store,new StorageGate(store),config,NullLogger<PlexExportWorker>.Instance);
        async Task ExportAlongsideCapture(string name, bool roomForBoth)
        {
            var final = Guid.NewGuid().ToString("N");
            var relativeFinal = $"Other/{name}.mkv";
            var source = Path.Combine(store.MediaRoot,relativeFinal);
            var content = new byte[64 * 1024];
            Random.Shared.NextBytes(content);
            File.WriteAllBytes(source,content);
            var owned = OwnedFileDeletion.ReadFile(source);
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media,published_path,published_volume,published_file_id) VALUES(?,?,?,'complete',1,1,?,?,?)",
                final,"job-"+final,name,relativeFinal,owned.Volume,owned.FileId);
            store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,'.working/overlap',?,'published',?,?,?,1,1)",
                final,relativeFinal,owned.Volume,owned.FileId,content.Length);
            var prior = config["Dvr:PlexExportQuotaBytes"];
            config["Dvr:PlexExportQuotaBytes"] = (StorageGate.MeasureUsed(plex) + content.Length +
                (roomForBoth ? 2*bytes.Length : bytes.Length)).ToString();
            try
            {
                await NewWorker().ExportAsync(default); // No separate preview tick.
                if (!File.ReadAllBytes(Path.Combine(plex,name+".mkv")).SequenceEqual(content) ||
                    File.Exists(preview) != roomForBoth)
                    throw new InvalidOperationException("overlapping-final-and-growing-export");
            }
            finally { config["Dvr:PlexExportQuotaBytes"] = prior; }
        }
        await ExportAlongsideCapture("Reserved final",false);
        await ExportAlongsideCapture("Concurrent final",true);
        var worker=NewWorker();
        var before=OwnedFileDeletion.ReadFile(preview);
        var stage=Path.Combine(plex,store.Db.Scalar<string>("SELECT stage FROM plex_growing_exports WHERE recording_id=?",id)!);
        File.Move(preview,stage);
        store.Db.Execute("UPDATE plex_growing_exports SET state='staged' WHERE recording_id=?",id);
        // No new segment or reader exists to wake recovery of the already-committed first slice.
        await worker.UpdateGrowingFilesAsync(default);
        if (OwnedFileDeletion.ReadFile(preview)!=before || !File.ReadAllBytes(preview).SequenceEqual(bytes))
            throw new InvalidOperationException("first-stage-not-recovered");

        var finalRelative=$"Other/Growing - {id[..8]}.mkv";
        var original=Path.Combine(store.MediaRoot,finalRelative);
        File.WriteAllBytes(original,bytes);
        var finalId=OwnedFileDeletion.ReadFile(original);
        store.Db.Execute("UPDATE ingest_leases SET state='released',released_ms=200 WHERE job_id=?",job);
        store.Db.Execute("UPDATE jobs SET state='complete' WHERE id=?",job);
        store.Db.Execute("UPDATE recordings SET status='complete',finished_ms=200,published_path=?,published_volume=?,published_file_id=? WHERE id=?",
            finalRelative,finalId.Volume,finalId.FileId,id);
        store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,'.working/out',?,'published',?,?,?,1,1)",
            id,finalRelative,finalId.Volume,finalId.FileId,bytes.Length);
        var priorQuota=config["Dvr:PlexExportQuotaBytes"];
        config["Dvr:PlexExportQuotaBytes"]=(StorageGate.MeasureUsed(plex)+bytes.Length-500).ToString();
        var delivered=PlexNames.Full(plex,name+".mkv");
        try
        {
            using (var reader=File.OpenRead(preview))
            {
                await worker.ExportAsync(default);
                if (!File.Exists(preview) || File.Exists(delivered)) throw new InvalidOperationException("open-reader-not-preserved");
            }
            await worker.ExportAsync(default);
            if (File.Exists(preview) || !File.ReadAllBytes(delivered).SequenceEqual(bytes) || OwnedFileDeletion.ReadFile(original)!=finalId)
                throw new InvalidOperationException("final-did-not-reclaim-preview-headroom");
        }
        finally { config["Dvr:PlexExportQuotaBytes"]=priorQuota; }
        await SeveralAtOnce(store,config,plex);
    }

    // Three recordings at once; the first can't continue (its video restarted). The others still get previews.
    private static async Task SeveralAtOnce(DvrStore store,IConfiguration config,string plex)
    {
        var bytes=new byte[188*10];
        for (var n=0;n<bytes.Length;n+=188) bytes[n]=0x47;
        void Segment(string id,int epoch)
        {
            var relative=$".working/{id}/epoch-{epoch:000000}/000000.ts";
            var path=Path.Combine(store.MediaRoot,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path,bytes);
            var identity=OwnedFileDeletion.ReadFile(path);
            store.Db.Execute("""
                INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id)
                VALUES(?,?,?,0,?,6,1,?,?,?)
                """,Guid.NewGuid().ToString("N"),id,epoch,relative,bytes.Length,identity.Volume,identity.FileId);
        }
        store.Db.Execute("DROP INDEX IF EXISTS one_unreleased"); // as the host does when it may record several shows at once
        var ids=new List<string>();
        for (var i=0;i<3;i++)
        {
            var id=Guid.NewGuid().ToString("N"); ids.Add(id);
            store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,?,'Together',?,900,'recording',?,1)","job-"+id,"c"+i,300+i,id);
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,has_media) VALUES(?,?,'Together','growing',1)",id,"job-"+id);
            store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms) VALUES(?,?,?,'active',1)","job-"+id,"job-"+id,10+i);
            Segment(id,0);
        }
        var worker=new PlexExportWorker(store,new StorageGate(store),config,NullLogger<PlexExportWorker>.Instance);
        await worker.UpdateGrowingFilesAsync(default);
        Segment(ids[0],1);
        await worker.UpdateGrowingFilesAsync(default);
        var live=store.Db.Scalar<long>("SELECT COUNT(*) FROM plex_growing_exports WHERE state='live' AND recording_id IN (?,?,?)",ids[0],ids[1],ids[2]);
        if (live!=3 || Directory.GetFiles(plex,"Together*(Recording).ts",SearchOption.AllDirectories).Length!=3)
            throw new InvalidOperationException($"previews for recordings at the same time: {live} of 3");
        foreach (var id in ids)
        {
            store.Db.Execute("UPDATE ingest_leases SET state='released',released_ms=900 WHERE job_id=?","job-"+id);
            store.Db.Execute("UPDATE recordings SET deletion_state='deleted' WHERE id=?",id);
        }
        await worker.UpdateGrowingFilesAsync(default);
    }
}
