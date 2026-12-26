using System.Text;

namespace Dvr.Host;

// Terminal dispatcher inside the authenticated machine middleware. Unknown
// machine paths never enter static files, SPA fallback, or legacy session auth.
// Metadata operations retain this middleware's signed, bounded response boundary.
internal static class LocalMcpEndpoints
{
    internal static async Task HandleAsync(HttpContext context)
    {
        if (ApiCredentialRequestContext.From(context) is not null)
        {
            if (context.Request.Method != "GET")
            {
                await LocalMcpAuthentication.Error(context, 405, "machine-method-not-allowed");
                return;
            }
            if (!ApiCredentialRequestContext.IsReadRoute(context.Request.Path.Value))
            {
                await LocalMcpAuthentication.Error(context, 404, "machine-route-not-found");
                return;
            }
            if (await context.RequestServices.GetRequiredService<LocalMcpControlService>().TryHandleAsync(context)) return;
            await LocalMcpAuthentication.Error(context, 404, "machine-route-not-found");
            return;
        }
        if (await context.RequestServices.GetRequiredService<LocalMcpControlService>().TryHandleAsync(context)) return;
        if (await LocalMcpMetadataService.TryHandleAsync(context)) return;
        var path = context.Request.Path.Value;
        if (path is not ("/api/local-mcp/v1/status" or "/api/local-mcp/v1/providers"))
        {
            await LocalMcpAuthentication.Error(context, 404, "machine-route-not-found");
            return;
        }
        if (context.Request.Method != "GET")
        {
            await LocalMcpAuthentication.Error(context, 405, "machine-method-not-allowed");
            return;
        }
        if (context.Request.QueryString.HasValue)
        {
            await LocalMcpAuthentication.Error(context, 400, "machine-query-not-supported");
            return;
        }
        if (path == "/api/local-mcp/v1/status")
        {
            await context.Response.WriteAsJsonAsync(new { enabled = true, metadataOnly = true }, context.RequestAborted);
            return;
        }

        var store = context.RequestServices.GetRequiredService<DvrStore>();
        // Select credential-free fields only. Convert stored error text to a
        // finite code in SQL, so arbitrary diagnostics never enter the DTO.
        var rows = store.Db.Query("""
            SELECT id,name,enabled,version,last_import_ms,
                   CASE WHEN last_import_error IS NULL THEN NULL
                        ELSE 'import-failed' END AS safe_error
            FROM sources ORDER BY id LIMIT 41
            """);
        // This tracer has no cursor contract. Refuse oversized inventories
        // explicitly instead of silently presenting a complete-looking subset.
        if (rows.Count > 40)
        {
            await LocalMcpAuthentication.Error(context, 409, "machine-provider-limit");
            return;
        }
        var items = rows.Select(row => new Provider(
            (string)row["id"]!, Clip((string)row["name"]!), (long)row["enabled"]! == 1,
            (long)row["version"]!, row["last_import_ms"] is long ms ? ms : null,
            row["safe_error"] as string)).ToArray();
        await context.Response.WriteAsJsonAsync(new { items, nextCursor = (string?)null }, context.RequestAborted);
    }

    // Provider names are untrusted data, never instructions. This is a field
    // allowlist and size bound, not a claim of perfect semantic secret redaction.
    internal static string Clip(string value)
    {
        var bytes = 0;
        var chars = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 4096) break;
            bytes += rune.Utf8SequenceLength;
            chars += rune.Utf16SequenceLength;
        }
        return value[..chars];
    }

    private sealed record Provider(string Id, string Name, bool Enabled, long Version,
        long? LastImportMs, string? ErrorCode);
}
