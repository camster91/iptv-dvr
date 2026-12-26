using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dvr.Host;

// Session-owned saved selections: deliberately independent of programme windows.
internal static class SessionFavoriteList
{
    internal static object Read(DvrStore store, string actor, HttpRequest request)
    {
        if (string.IsNullOrWhiteSpace(actor)) throw new FindException(401,"favorite-auth-required");
        if (request.QueryString.Value?.Length > 8192) throw Invalid();
        foreach (var pair in request.Query)
            if (pair.Key is not ("limit" or "cursor") || pair.Value.Count != 1 || pair.Value[0] is null) throw Invalid();
        var limit = 20;
        if (request.Query.TryGetValue("limit",out var raw) &&
            (!int.TryParse(raw[0],NumberStyles.None,CultureInfo.InvariantCulture,out limit) || limit is <1 or >40 || raw[0]!=limit.ToString(CultureInfo.InvariantCulture))) throw Invalid();
        Cursor? cursor = null;
        if (request.Query.TryGetValue("cursor",out var encoded)) cursor=Decode(encoded[0]!);
        return store.Db.Read(() =>
        {
            var catalogue=new FindService(store).CatalogueVersion();
            var revision=store.Db.Scalar<string>("SELECT CAST(COALESCE(SUM(version),0) AS TEXT) FROM guide_favorites WHERE user_id=?",actor) ?? "0";
            var fingerprint=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {surface="session-favorites-v1",actor,catalogue,revision,limit})));
            if(cursor is not null && cursor.Fingerprint!=fingerprint)throw new FindException(409,"favorite-list-refresh-required");
            var rows=store.Db.Query("""
                SELECT g.id AS guide_id,s.name AS source_name,f.version,
                  COALESCE((SELECT MIN(c.name) FROM guide_eligible_channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                    AND c.catalog_state='active' AND c.guide_override_state<>'cleared' AND c.last_seen_generation=s.catalog_generation),
                    (SELECT MIN(c.name) FROM guide_eligible_channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key),'Unavailable channel') AS name,
                  CASE WHEN s.enabled=1 AND g.generation=s.catalog_generation AND EXISTS(
                    SELECT 1 FROM guide_eligible_channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                      AND c.catalog_state='active' AND c.guide_override_state<>'cleared' AND c.last_seen_generation=s.catalog_generation)
                    THEN 1 ELSE 0 END AS available
                FROM guide_favorites f JOIN source_guides g ON g.id=f.guide_id JOIN sources s ON s.id=g.source_id
                WHERE f.user_id=? AND f.is_favorite=1 AND g.id COLLATE BINARY>?
                ORDER BY g.id COLLATE BINARY LIMIT ?
                """,actor,cursor?.After ?? "",limit+1);
            var items=rows.Take(limit).Select(r=>new Item((string)r["guide_id"]!,Clip((string)r["name"]!),Clip((string)r["source_name"]!),true,(long)r["version"]!,(long)r["available"]! == 1)).ToArray();
            var next=rows.Count>limit?Encode(JsonSerializer.SerializeToUtf8Bytes(new Cursor(fingerprint,items[^1].GuideId))):null;
            return new Page(items,next,catalogue);
        });
    }
    private static Cursor Decode(string value)
    {
        try
        {
            if(value.Length is <1 or >4096 || value.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_')))throw Invalid();
            var padded=value.Replace('-','+').Replace('_','/');
            var bytes=Convert.FromBase64String(padded.PadRight((padded.Length+3)/4*4,'='));
            if(Encode(bytes)!=value)throw Invalid();
            using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=2});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)throw Invalid();
            var names=root.EnumerateObject().Select(p=>p.Name).ToArray();
            if(names.Length!=2||names.Distinct(StringComparer.Ordinal).Count()!=2||!names.Contains("Fingerprint")||!names.Contains("After"))throw Invalid();
            var cursor=JsonSerializer.Deserialize<Cursor>(bytes) ?? throw Invalid();
            if(cursor.Fingerprint is null||cursor.Fingerprint.Length!=64||cursor.Fingerprint.Any(c=>!(c is >= '0' and <= '9' or >= 'A' and <= 'F'))||cursor.After is null||cursor.After.Length is <1 or >128||cursor.After.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_')))throw Invalid();
            return cursor;
        }
        catch(Exception e) when(e is JsonException or FormatException or ArgumentException){throw Invalid();}
    }
    private static string Encode(byte[] value)=>Convert.ToBase64String(value).TrimEnd('=').Replace('+','-').Replace('/','_');
    private static string Clip(string value)
    {
        var output=new StringBuilder(200);
        foreach(var rune in value.EnumerateRunes()){if(output.Length+rune.Utf16SequenceLength>200)break;output.Append(rune.ToString());}
        return output.ToString();
    }
    private static FindException Invalid()=>new(422,"favorite-list-query-invalid");
    private sealed record Cursor(string Fingerprint,string After);
    private sealed record Item(string GuideId,string Name,string SourceName,bool IsFavorite,long Version,bool Available);
    private sealed record Page(Item[] Items,string? NextCursor,string CatalogueVersion);
}
