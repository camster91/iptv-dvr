using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Dvr.Host;

internal sealed class LocalMcpMetadataService(CatalogImporter importer) : IDisposable
{
    internal readonly SemaphoreSlim ScheduleSlot = new(1, 1);
    private readonly SemaphoreSlim refreshGate = new(1, 1);

    internal async Task<ImportResult> RefreshLegacyAsync(string id, CancellationToken ct)
    {
        var requested = System.Diagnostics.Stopwatch.GetTimestamp();
        await ScheduleSlot.WaitAsync(ct);
        try
        {
            if (importer.Since(id,requested) is { } completed)
            {
                if (completed.Error is not null) throw new LocalMcpMetadataException(422,completed.Error);
                return importer.LegacyCounts(completed);
            }
            return await importer.ImportAsync(id,ct);
        }
        finally { ScheduleSlot.Release(); }
    }

    internal string? OverlappingFailure(string id, long tick) => importer.Since(id,tick)?.Error;

    internal Task<LocalMcpImportReceipt> RefreshAsync(string sourceId, long expectedVersion, CancellationToken ct) =>
        RefreshCoreAsync(token => importer.ImportForLocalMcpAsync(sourceId, expectedVersion, token), ct);

    internal Task<LocalMcpImportReceipt> RefreshForMachineActorAsync(
        MachineControlActor actor, string sourceId, long expectedVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return RefreshCoreAsync(token => importer.ImportForMachineActorAsync(actor, sourceId, expectedVersion, token), ct);
    }

    internal Task<LocalMcpImportReceipt> RefreshForSessionAsync(MachineControlActor actor, string sessionId,
        string sourceId, long expectedVersion, CancellationToken ct) =>
        RefreshCoreAsync(token => importer.ImportForMachineActorAsync(actor,sourceId,expectedVersion,token,sessionId),ct);

    private async Task<LocalMcpImportReceipt> RefreshCoreAsync(
        Func<CancellationToken, Task<LocalMcpImportReceipt>> import, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The full guide plus rescheduling can exceed 15 minutes while recordings and ad-cutting
        // compete for disk; a deadline hit mid-publication quarantines automatic refresh.
        deadline.CancelAfter(TimeSpan.FromMinutes(90));
        if (!refreshGate.Wait(0))
            throw new LocalMcpMetadataException(409, "metadata-refresh-busy");
        try
        {
            // Return a committed receipt even if cancellation arrives after commit.
            return await import(deadline.Token);
        }
        catch (LibraryCommandRefusal) { throw; }
        catch (LibraryCommandOutcomeUnknown) { throw; }
        catch (LocalMcpMetadataException) { throw; }
        catch (OperationCanceledException)
        {
            throw new LocalMcpMetadataException(ct.IsCancellationRequested ? 408 : 504,
                ct.IsCancellationRequested ? "metadata-refresh-cancelled" : "metadata-refresh-timeout");
        }
        catch (Exception ex)
        {
            // ImportFailure.Code is the existing finite allowlist, never raw diagnostics.
            throw new LocalMcpMetadataException(422, ImportFailure.Code(ex));
        }
        finally { refreshGate.Release(); }
    }

    internal static bool ValidSourceId(string value) => value.Length is >= 1 and <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static async Task<bool> TryHandleAsync(HttpContext context)
    {
        const string prefix = "/api/local-mcp/v1";
        var path = context.Request.Path.Value ?? "";
        var groups = path == prefix + "/find";
        var airings = Segment(path, prefix + "/find/groups/", "/airings");
        var feeds = Segment(path, prefix + "/find/airings/", "/feeds");
        var sourceId = Segment(path, prefix + "/providers/", "/refresh");
        if (!groups && airings is null && feeds is null && sourceId is null) return false;

        var refresh = sourceId is not null;
        if (context.Request.Method != (refresh ? "POST" : "GET"))
        {
            await LocalMcpAuthentication.Error(context, 405, "machine-method-not-allowed");
            return true;
        }
        if (refresh ? context.Request.QueryString.HasValue : context.Request.Query.Keys.Any(
                key => key is not ("search" or "limit" or "fromUtcMs" or "toUtcMs" or "cursor")))
        {
            await LocalMcpAuthentication.Error(context, 400, "machine-query-not-supported");
            return true;
        }

        try
        {
            if (refresh)
            {
                // Require the literal ASCII path: no decoding aliases or normalization.
                var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
                if (!ValidSourceId(sourceId!) || rawTarget != path)
                    throw new LocalMcpMetadataException(422, "provider-id-invalid");
                // Host scope alone fences legacy refresh, independent of actor binding.
                if (context.RequestServices.GetRequiredService<IConfiguration>()["Dvr:LocalMcpScope"] == "full")
                {
                    await LocalMcpAuthentication.Error(context, 403, "machine-actor-bound-refresh-required");
                    return true;
                }
                var version = await ExpectedVersionAsync(context);
                var service = context.RequestServices.GetRequiredService<LocalMcpMetadataService>();
                var receipt = await service.RefreshAsync(sourceId!, version, context.RequestAborted);
                await context.Response.WriteAsJsonAsync(receipt, context.RequestAborted);
            }
            else
            {
                var find = context.RequestServices.GetRequiredService<FindService>();
                var query = context.Request.Query;
                // Preserve typed DTOs, IDs, pagination, windows and every numeric/boolean value.
                if (groups)
                {
                    var page = find.Groups(query);
                    await context.Response.WriteAsJsonAsync(page with
                    {
                        Items = page.Items.Select(item => item with
                        {
                            Title = ClipOptional(item.Title, 200)!,
                            Category = LocalMcpEndpoints.Clip(item.Category)
                        }).ToArray()
                    }, context.RequestAborted);
                }
                else if (airings is not null)
                {
                    var page = find.Airings(airings, query);
                    await context.Response.WriteAsJsonAsync(page with
                    {
                        Items = page.Items.Select(item => item with
                        {
                            Title = ClipOptional(item.Title, 200)!,
                            SourceName = LocalMcpEndpoints.Clip(item.SourceName),
                            Subtitle = ClipOptional(item.Subtitle, 200),
                            Description = ClipOptional(item.Description, 500)
                        }).ToArray()
                    }, context.RequestAborted);
                }
                else
                {
                    var page = find.Feeds(feeds!, query);
                    await context.Response.WriteAsJsonAsync(page with
                    {
                        Items = page.Items.Select(item => item with
                        {
                            Name = LocalMcpEndpoints.Clip(item.Name),
                            SourceName = LocalMcpEndpoints.Clip(item.SourceName),
                            GroupTitle = ClipOptional(item.GroupTitle),
                            Language = ClipOptional(item.Language),
                            AdvertisedQuality = ClipOptional(item.AdvertisedQuality)
                        }).ToArray()
                    }, context.RequestAborted);
                }
            }
        }
        catch (FindException ex)
        {
            await LocalMcpAuthentication.Error(context, ex.Status, ex.Code);
        }
        catch (LocalMcpMetadataException ex)
        {
            await LocalMcpAuthentication.Error(context, ex.Status, ex.Code);
        }
        return true;
    }

    private static string? Segment(string path, string prefix, string suffix)
    {
        if (!path.StartsWith(prefix, StringComparison.Ordinal) ||
            !path.EndsWith(suffix, StringComparison.Ordinal) ||
            path.Length < prefix.Length + suffix.Length) return null;
        var value = path[prefix.Length..^suffix.Length];
        return value.Contains('/') ? null : value;
    }

    private static string? ClipOptional(string? value) =>
        value is null ? null : LocalMcpEndpoints.Clip(value);

    private static string? ClipOptional(string? value, int maximum)
    {
        if (value is null || value.Length <= maximum) return value;
        var length = maximum;
        if (char.IsHighSurrogate(value[length - 1]) && char.IsLowSurrogate(value[length])) length--;
        return value[..length];
    }

    private static async Task<long> ExpectedVersionAsync(HttpContext context)
    {
        // Authentication has already buffered and bounded the exact body to 4096 bytes.
        if (!string.Equals(context.Request.ContentType?.Split(';', 2)[0].Trim(),
                "application/json", StringComparison.OrdinalIgnoreCase))
            throw new LocalMcpMetadataException(400, "metadata-refresh-body-invalid");
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body,
                new JsonDocumentOptions { MaxDepth = 4 }, context.RequestAborted);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new LocalMcpMetadataException(400, "metadata-refresh-body-invalid");
            var count = 0;
            long version = 0;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (++count != 1 || property.Name != "expectedVersion")
                    throw new LocalMcpMetadataException(400, "metadata-refresh-body-invalid");
                if (property.Value.ValueKind != JsonValueKind.Number ||
                    !property.Value.TryGetInt64(out version) || version <= 0)
                    throw new LocalMcpMetadataException(422, "provider-version-invalid");
            }
            if (count != 1)
                throw new LocalMcpMetadataException(400, "metadata-refresh-body-invalid");
            return version;
        }
        catch (JsonException)
        {
            throw new LocalMcpMetadataException(400, "metadata-refresh-body-invalid");
        }
    }

    public void Dispose() { refreshGate.Dispose(); ScheduleSlot.Dispose(); }
}

internal sealed record LocalMcpImportReceipt(string SourceId, long Version, long LastImportMs, bool MetadataOnly);

internal sealed class LocalMcpMetadataException(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
}
