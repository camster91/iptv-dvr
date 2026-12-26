using System.Text.Json;

namespace Dvr.Host;

internal static class ApiCredentialEndpoints
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/api-credentials", Create);
        api.MapGet("/api-credentials", List);
        api.MapPost("/api-credentials/{id}/revoke", Revoke);
    }

    private static async Task<IResult> Create(HttpContext context, ApiCredentialStore credentials)
    {
        try
        {
            credentials.RequireBrowser(context);
            if (context.Request.QueryString.HasValue
                || !string.Equals(context.Request.ContentType?.Split(';', 2)[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase)
                || context.Request.ContentLength is > 4096)
                return Failure(422, "api-credential-body-invalid");
            var bytes = new byte[4097];
            var used = 0;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (used < bytes.Length)
            {
                var count = await context.Request.Body.ReadAsync(bytes.AsMemory(used), deadline.Token);
                if (count == 0) break;
                used += count;
            }
            if (used is 0 or > 4096) return Failure(422, "api-credential-body-invalid");
            using var document = JsonDocument.Parse(bytes.AsMemory(0, used), new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Failure(422, "api-credential-body-invalid");
            var fields = document.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 1 || fields[0].Name != "name" || fields[0].Value.ValueKind != JsonValueKind.String)
                return Failure(422, "api-credential-body-invalid");
            var name = fields[0].Value.GetString();
            if (name is null || name.Length is < 1 or > 100 || name != name.Trim() || name.Any(char.IsControl))
                return Failure(422, "api-credential-name-invalid");
            var issued = credentials.Create(context, name);
            // No redirect or retrievable token resource; this response is the sole disclosure.
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            return Results.Json(issued, statusCode: 201);
        }
        catch (LibraryCommandRefusal refusal) { return Failure(refusal.Status, refusal.Code); }
        catch (JsonException) { return Failure(422, "api-credential-body-invalid"); }
        catch (OperationCanceledException) { return Failure(408, "api-credential-request-cancelled"); }
        catch { return Failure(503, "api-credential-operation-unavailable"); }
    }

    private static IResult List(HttpContext context, ApiCredentialStore credentials)
    {
        try
        {
            if (context.Request.QueryString.HasValue) return Failure(422, "api-credential-query-invalid");
            return Results.Ok(credentials.List(context));
        }
        catch (LibraryCommandRefusal refusal) { return Failure(refusal.Status, refusal.Code); }
        catch { return Failure(503, "api-credential-operation-unavailable"); }
    }

    private static IResult Revoke(string id, HttpContext context, ApiCredentialStore credentials)
    {
        try
        {
            credentials.RequireBrowser(context);
            if (!CanonicalId(id)) return Failure(404, "api-credential-not-found");
            if (context.Request.QueryString.HasValue) return Failure(422, "api-credential-query-invalid");
            credentials.Revoke(context, id);
            return Results.NoContent();
        }
        catch (LibraryCommandRefusal refusal) { return Failure(refusal.Status, refusal.Code); }
        catch (OperationCanceledException) { return Failure(408, "api-credential-request-cancelled"); }
        catch { return Failure(503, "api-credential-operation-unavailable"); }
    }

    internal static bool CanonicalId(string? id) => id is { Length: 32 }
        && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static IResult Failure(int status, string code) => Results.Json(new { code }, statusCode: status);
}
