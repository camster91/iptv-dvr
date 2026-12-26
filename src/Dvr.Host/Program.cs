using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dvr.Core;
using Dvr.Host;
using Microsoft.AspNetCore.Identity;
using static Dvr.Host.Replies;

if (UpdateSwap.Finish(args)) return;
if (SelfRepair.Relaunch(args)) return;
var open = args.Contains(StartUp.OpenArgument);
args = args.Where(arg => arg != StartUp.OpenArgument).ToArray();
// An installed app finds its web pages next to itself, wherever it was started from.
var builder = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
    ? WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory }) : WebApplication.CreateBuilder(args);
AppSettings.Apply(builder.Configuration);
StartUp.Watch(builder.Configuration["Dvr:StateRoot"]!, open);
if (OperatingSystem.IsWindows()) builder.Services.AddWindowsService(options => options.ServiceName = "IPTV DVR");
// Keep the actual connection peer intact; ProxyOrigin validates forwarding itself.
builder.WebHost.UseSetting("forwardedHeaders_enabled", "false");
var cloudflareOnly = builder.Configuration.GetValue<bool>("Dvr:CloudflareOnly");
if (cloudflareOnly && (string.IsNullOrWhiteSpace(builder.Configuration["Dvr:PublicOrigin"]) || !AccessConfigured(builder.Configuration)))
    throw new InvalidOperationException("cloudflare-only-configuration-required");
var listenUrl = builder.Configuration["Dvr:ListenUrl"] ?? "http://127.0.0.1:18743";

if (!Uri.TryCreate(listenUrl, UriKind.Absolute, out var listen) || listen.Scheme != "http" || listen.Host is not ("127.0.0.1" or "0.0.0.0")) throw new InvalidOperationException("listen-address-invalid: use http://127.0.0.1:port, or http://0.0.0.0:port for other devices too");
// Other devices only when asked for, and never together with the Cloudflare gate, which has to see every visitor.
var openAtHome = builder.Configuration.GetValue<bool>("Dvr:AllowOtherDevices") || listen.Host == "0.0.0.0";
if (openAtHome && cloudflareOnly) throw new InvalidOperationException("cloudflare-only-excludes-other-devices");
var homeHosts = openAtHome ? HomeNetwork.Listed(builder.Configuration) : null;
var ownUrl = $"http://127.0.0.1:{listen.Port}";
if (open && await StartUp.Running(ownUrl)) { StartUp.Browse(ownUrl); return; }
if (openAtHome) listenUrl = $"http://0.0.0.0:{listen.Port}";
var proxyOrigin = new ProxyOrigin(builder.Configuration["Dvr:PublicOrigin"], openAtHome, homeHosts);
var directPort = builder.Configuration.GetValue<int>("Dvr:DirectLocalPort");
if (directPort != 0 && (!cloudflareOnly || directPort is < 1024 or > 65535 || directPort == listen.Port))
    throw new InvalidOperationException("invalid-direct-local-port");
var tunerPort = builder.Configuration.GetValue<int>("Dvr:PlexTunerPort");
var showPlexLiveLink = builder.Configuration.GetValue<bool?>("Dvr:PlexShowLiveGuideLink")
    ?? !string.IsNullOrWhiteSpace(builder.Configuration["Dvr:PlexGuideProviderIdentifier"]);
if (tunerPort != 0 && (tunerPort is < 1024 or > 65535 || tunerPort == listen.Port || tunerPort == directPort))
    throw new InvalidOperationException("invalid-plex-tuner-port");
if (tunerPort != 0 && !StartUp.PlexPortFree(tunerPort, openAtHome)) tunerPort = 0;
var listenerUrls = new List<string> { listenUrl };
if (directPort != 0) listenerUrls.Add($"http://127.0.0.1:{directPort}");
if (tunerPort != 0) listenerUrls.Add($"http://{(openAtHome ? "0.0.0.0" : "127.0.0.1")}:{tunerPort}");
builder.WebHost.UseUrls(listenerUrls.ToArray());
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 256 * 1024);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => { options.SingleLine = true; options.UseUtcTimestamp = true; options.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ "; });
builder.Logging.AddProvider(new LogFile(Path.Combine(builder.Configuration["Dvr:StateRoot"]!, "logs")));
builder.Logging.AddFilter("Microsoft.AspNetCore.StaticFiles", LogLevel.Warning).AddFilter("Microsoft.AspNetCore.Http", LogLevel.Warning);
foreach (var noisy in new[] { "Microsoft", "System" }) builder.Logging.AddFilter<LogFile>(noisy, LogLevel.Warning);
builder.Services.AddSingleton<DvrStore>();
if (tunerPort != 0) builder.Services.AddSingleton(services => new PlexRecordingTuner(services.GetRequiredService<DvrStore>(),tunerPort,services.GetRequiredService<PlexChannels>(),homeHosts));
builder.Services.AddSingleton<LocalMcpCredential>();
builder.Services.AddSingleton<ApiCredentialStore>();
builder.Services.AddSingleton<LocalMcpAuthentication>(services =>
    // Behind Cloudflare the public tunnel uses listenUrl; local machine control is bound to
    // the loopback-only direct port, which is the one that bypasses the Access gate.
    new LocalMcpAuthentication(services.GetRequiredService<LocalMcpCredential>(),
        directPort != 0 ? $"http://127.0.0.1:{directPort}" : ownUrl));
builder.Services.AddSingleton<PasswordHasher<string>>();
builder.Services.AddSingleton<AuthThrottle>();
builder.Services.AddSingleton<Passwords>();
builder.Services.AddSingleton<AccessSso>();
builder.Services.AddSingleton<SchedulingService>();
builder.Services.AddSingleton<FindService>();
builder.Services.AddHttpClient("sonarr-local", client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
    client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
builder.Services.AddSingleton<RecordingReadinessService>();
builder.Services.AddSingleton<RecordingIntentService>();
builder.Services.AddSingleton<SeriesWatch>();
builder.Services.AddHostedService<SeriesWatchWorker>();
builder.Services.AddSingleton<ReadOnlyStorageObservation>();
builder.Services.AddSingleton<StorageGate>();
builder.Services.AddSingleton<ProcessSupervisor>();
builder.Services.AddSingleton<StreamBoard>();
builder.Services.AddSingleton<PlexChannels>();
builder.Services.AddSingleton<TerminalQuiescence>();
builder.Services.AddSingleton<CatalogImporter>();
builder.Services.AddSingleton<GuideRefresh>();
builder.Services.AddHostedService(services => services.GetRequiredService<GuideRefresh>());
builder.Services.AddSingleton<LocalMcpMetadataService>();
builder.Services.AddSingleton<LocalMcpControlService>();
if (OperatingSystem.IsWindows() && builder.Configuration.GetValue("Dvr:NativeRpcReadEnabled", false))
    builder.Services.AddHostedService<NativeRpcReadHostedService>();
builder.Services.AddSingleton<PlaybackLeaseService>();
builder.Services.AddHostedService<AutomaticGuideRefreshWorker>();
builder.Services.AddSingleton<RecordingLibraryCommands>();
builder.Services.AddSingleton<StoragePolicyCommands>();
builder.Services.AddHostedService<RecorderService>();
builder.Services.AddHostedService<PreRollFeedCheckWorker>();
builder.Services.AddHostedService<CommercialRemovalWorker>();
builder.Services.AddHostedService<PlexExportWorker>();
builder.Services.AddHostedService<LibraryRefresh>();
builder.Services.AddHostedService<PlexEpisodeIndexWorker>();
builder.Services.AddHostedService<SmartPaddingWorker>();
builder.Services.AddHostedService<FeedRetestWorker>();
builder.Services.AddHostedService<PlexViewsWorker>();
builder.Services.AddHostedService<FeedScanWorker>();
builder.Services.AddHostedService<WeeklyHealthNoteWorker>();
builder.Services.AddHostedService<DailyLineWorker>();
builder.Services.AddHostedService<AlertWorker>();
builder.Services.AddHostedService<ProviderWatchWorker>();
builder.Services.AddHostedService<BackupProviderWorker>();
builder.Services.AddHostedService<AfterRecordingWorker>();
builder.Services.AddHostedService<RecordingJoin>();
builder.Services.AddHostedService<ShrinkWorker>();
builder.Services.AddHostedService<SonarrLinkWorker>();
builder.Services.AddHostedService<SelfRepair>();
builder.Services.AddHostedService<NightlyCare>();
builder.Services.AddSingleton<AppUpdate>();
builder.Services.AddHostedService(services => services.GetRequiredService<AppUpdate>());
builder.Services.AddHostedService<SegmentArchive>();
builder.Services.AddSingleton<RetentionService>();
builder.Services.AddHostedService(services => services.GetRequiredService<RetentionService>());
builder.Services.ConfigureHttpJsonOptions(options => { options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase; options.SerializerOptions.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow; });

var app = builder.Build();
AppSettings.Started(app.Configuration["Dvr:StateRoot"]!);
// Resolve once after DvrStore owns the root; credential failures stay integration-local.
var localMcp = app.Services.GetRequiredService<LocalMcpAuthentication>();
if (tunerPort != 0)
{
    var plexTuner = app.Services.GetRequiredService<PlexRecordingTuner>();
    app.Use((HttpContext ctx, RequestDelegate next) => ctx.Connection.LocalPort == tunerPort ? plexTuner.Handle(ctx) : next(ctx));
}
app.Use(async (context, next) =>
{
    if (!proxyOrigin.TryApply(context)) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { code = "invalid-host" }); return; }
    if (directPort != 0 && context.Connection.LocalPort == directPort && !DirectLocal(context, directPort))
    { context.Response.StatusCode = 403; return; }
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src 'self' data:; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers.CacheControl = context.Request.Path.StartsWithSegments("/api") ? "no-store" : "no-cache";
    if (context.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
    {
        var origin = context.Request.Headers.Origin.ToString();
        var expected = $"{context.Request.Scheme}://{context.Request.Host}";
        if (!string.Equals(origin, expected, StringComparison.Ordinal)) { context.Response.StatusCode = 403; await context.Response.WriteAsJsonAsync(new { code = "origin-rejected" }); return; }
        var csrfCookie = context.Request.Cookies["dvr_csrf"];
        var csrfHeader = context.Request.Headers["X-DVR-CSRF"].ToString();
        if (csrfCookie is null || csrfHeader.Length < 32 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(csrfCookie), Encoding.UTF8.GetBytes(csrfHeader)))
        { context.Response.StatusCode = 403; await context.Response.WriteAsJsonAsync(new { code = "csrf-rejected" }); return; }
    }
    await next();
});

if (cloudflareOnly)
{
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/api")) { await next(); return; }
        if (HttpMethods.IsGet(context.Request.Method) && (path == "/api/v1/csrf" || path == "/api/v1/setup"))
        { await next(); return; }
        if (DirectLocal(context, directPort)) { await next(); return; }

        if (!ProxyOrigin.IsTrustedPublicProxy(context))
        { await Problem(403, "cloudflare-public-address-required").ExecuteAsync(context); return; }

        var access = context.RequestServices.GetRequiredService<AccessSso>();
        if (!await ValidAccessAssertion(context, access))
        { await Problem(401, "access-sso-rejected").ExecuteAsync(context); return; }

        context.Items[typeof(AccessSso)] = access;
        await next();
    });
}

// Browser classification precedes body binding; endpoint authentication still
// rechecks revocation. Machine intake and authenticated admission live below.
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api") ||
        context.Request.Path.StartsWithSegments(LocalMcpAuthentication.Prefix, StringComparison.OrdinalIgnoreCase))
    { await next(); return; }
    var store = context.RequestServices.GetRequiredService<DvrStore>();
    var authenticated = Authenticate(context, store, refreshIdle: false) is not null;
    if (authenticated && context.GetEndpoint()?.Metadata.GetMetadata<ActivityControlEndpoint>() is not null)
    { await next(); await context.Response.CompleteAsync(); return; }
    ActivityRefusal? refusal;
    using var admission = authenticated
        ? store.Activity.TryEnter(out refusal)
        : store.Activity.TryEnterIntake(out refusal);
    if (admission is null)
    {
        context.Response.StatusCode = refusal!.Status;
        await context.Response.WriteAsJsonAsync(new { code = refusal.Code });
        await context.Response.CompleteAsync();
        return;
    }
    await next();
    await context.Response.CompleteAsync();
});

// Preserve global proxy/origin/CSRF processing above. This terminal machine
// dispatcher owns only its prefix and never invokes browser session auth.
app.Use((HttpContext context, RequestDelegate next) => localMcp.InvokeAsync(context, next));

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache" });

app.MapGet("/api/v1/csrf", (HttpContext ctx, IConfiguration config, DvrStore store) =>
{
    if (cloudflareOnly) ctx.Response.Headers["DVR-Sign-In-Mode"] = "cloudflare-only";
    if (ProxyOrigin.IsTrustedPublicProxy(ctx) && AccessConfigured(config))
        ctx.Response.Headers["DVR-Cloudflare-Sign-In"] = "available";
    var token = ctx.Request.Cookies["dvr_csrf"];
    if (string.IsNullOrWhiteSpace(token) || token.Length < 32)
    {
        token = SecretHash.NewToken();
        ctx.Response.Cookies.Append("dvr_csrf", token, new CookieOptions { HttpOnly = false, SameSite = SameSiteMode.Strict, Secure = ctx.Request.IsHttps, Path = "/", MaxAge = TimeSpan.FromHours(12), IsEssential = true });
    }
    if (DirectLocal(ctx, directPort) && Authenticate(ctx, store, refreshIdle: false) is null)
    {
        var users = AccessUsers(store, config["Dvr:AccessEmail"] ?? "");
        if (users.Length == 1)
        {
            var session = SecretHash.NewToken();
            var now = DateTimeOffset.UtcNow;
            store.Db.Execute("INSERT INTO sessions(id,token_hash,user_id,csrf_hash,idle_expires_ms,absolute_expires_ms) VALUES(?,?,?,?,?,?)",
                Guid.NewGuid().ToString("N"), SecretHash.Token(session), users[0]["id"], SecretHash.Token(token),
                now.AddHours(1).ToUnixTimeMilliseconds(), now.AddHours(12).ToUnixTimeMilliseconds());
            ctx.Response.Cookies.Append("dvr_session", session, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromHours(12), IsEssential = true
            });
        }
    }
    return Results.Ok(new { csrfToken = token });
});

app.MapGet("/api/v1/setup", (HttpContext ctx, DvrStore store) => Results.Ok(new { setupRequired = !cloudflareOnly && store.SetupRequired, codeRequired = !AtThisComputer(ctx) }));
app.MapPost("/api/v1/setup-capability/renew", (DvrStore store) =>
{
    if (cloudflareOnly) return Problem(403, "local-sign-in-disabled");
    if (!store.SetupRequired) return Problem(409, "setup-complete");
    store.RenewBootstrap();
    ShowSetupCode(store);
    return Results.NoContent();
});
app.MapPost("/api/v1/setup", (SetupRequest request, HttpContext ctx, DvrStore store, PasswordHasher<string> hasher, AuthThrottle throttle) =>
{
    if (cloudflareOnly) return Problem(403, "local-sign-in-disabled");
    if (!store.SetupRequired) return Problem(409, "setup-complete");
    if (request.Username.Length is < 3 or > 64 || request.Password.Length is < 12 or > 256) return Problem(422, "invalid-admin-credentials");
    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var scope = "setup";
    if (!throttle.Try(scope, nowMs)) return Problem(429, "setup-rate-limited");
    var userId = Guid.NewGuid().ToString("N"); var hash = hasher.HashPassword(request.Username, request.Password);
    // The code proves that someone can get at this computer. A browser on it already has.
    var code = request.BootstrapCapability ?? "";
    if (code.Length == 0 && AtThisComputer(ctx) && File.Exists(store.BootstrapFile)) { store.RenewBootstrap(); code = File.ReadAllText(store.BootstrapFile).Trim(); }
    if (!store.CompleteSetup(code, () => store.Db.Execute("INSERT INTO users(id,username,password_hash,created_ms) VALUES(?,?,?,?)", userId, request.Username, hash, nowMs))) return Problem(403, "bootstrap-capability-rejected");
    if (File.Exists(store.BootstrapFile)) File.Delete(store.BootstrapFile);
    throttle.Success(scope);
    return Results.Created("/api/v1/session", new { created = true });
});

app.MapPost("/api/v1/session", (LoginRequest request, HttpContext ctx, DvrStore store, Passwords passwords, AuthThrottle throttle) =>
{
    if (cloudflareOnly) return Problem(403, "local-sign-in-disabled");
    if (request.Username.Length is < 1 or > 64 || request.Password.Length is < 1 or > 256) return Problem(401, "invalid-login");
    var scope = Passwords.LoginScope(request.Username); var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    if (!throttle.Try(scope, nowMs)) return Problem(429, "login-rate-limited");
    var user = store.Db.Query("SELECT id,username,password_hash FROM users WHERE username=?", request.Username).SingleOrDefault();
    if (!passwords.Right(user?["username"] as string, user?["password_hash"] as string, request.Password) || user is null)
        return Problem(401, "invalid-login");
    throttle.Success(scope);
    var token = SecretHash.NewToken(); var sessionId = Guid.NewGuid().ToString("N"); var now = DateTimeOffset.UtcNow; var csrf = ctx.Request.Cookies["dvr_csrf"]!;
    store.Db.Execute("INSERT INTO sessions(id,token_hash,user_id,csrf_hash,idle_expires_ms,absolute_expires_ms) VALUES(?,?,?,?,?,?)", sessionId, SecretHash.Token(token), user["id"], SecretHash.Token(csrf), now.AddHours(1).ToUnixTimeMilliseconds(), now.AddHours(12).ToUnixTimeMilliseconds());
    ctx.Response.Cookies.Append("dvr_session", token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = ctx.Request.IsHttps, Path = "/", MaxAge = TimeSpan.FromHours(12), IsEssential = true });
    return Results.Ok(new { expiresAtUtc = now.AddHours(12), csrfToken = csrf });
});

// Anyone who can open the page may press this. The code only ever goes into a file on this computer.
app.MapPost("/api/v1/password/forgotten", (HttpContext ctx, Passwords passwords) => cloudflareOnly ? Problem(403, "local-sign-in-disabled") : ChannelToolsEndpoints.Reply(() =>
{
    var file = passwords.Forgotten(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    return new { file = AtThisComputer(ctx) ? file : Passwords.FileName };
}));
app.MapPost("/api/v1/password/reset", (PasswordReset request, Passwords passwords) => cloudflareOnly ? Problem(403, "local-sign-in-disabled") :
    ChannelToolsEndpoints.Reply(() => new { username = passwords.Reset(request.Code, request.Password, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }));

app.MapPost("/api/v1/session/access", async (HttpContext ctx, DvrStore store, AccessSso access, IConfiguration config) =>
{
    // Presence is only a disabled-status convenience; ValidateAsync owns configuration validation.
    if (!AccessConfigured(config))
        return Problem(404, "access-sso-disabled");
    if (!ProxyOrigin.IsTrustedPublicProxy(ctx)) return Problem(403, "access-sso-unavailable");

    var candidates = cloudflareOnly ? null : AccessUsers(store, access.Email);
    if (candidates is not null && candidates.Length != 1) return Problem(401, "access-sso-rejected");
    // Never hold a database transaction while retrieving or validating upstream keys.
    if (!cloudflareOnly && !await ValidAccessAssertion(ctx, access))
        return Problem(401, "access-sso-rejected");

    var token = SecretHash.NewToken();
    var sessionId = Guid.NewGuid().ToString("N");
    var csrf = ctx.Request.Cookies["dvr_csrf"]!;
    var now = DateTimeOffset.UtcNow;
    var admitted = store.Db.Transaction(() =>
    {
        if (ctx.RequestAborted.IsCancellationRequested) return false;
        var users = store.Db.Query("SELECT id,username FROM users");
        // Existing ownership stays mapped to the configured email. Only an empty DVR gets a new identity.
        var matches = users.Where(row => string.Equals(row["username"] as string, access.Email, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates is not null && (matches.Length != 1 || !Equals(matches[0]["id"], candidates[0]["id"]) || !Equals(matches[0]["username"], candidates[0]["username"]))) return false;
        string userId;
        if (matches.Length == 1) userId = (string)matches[0]["id"]!;
        else if (cloudflareOnly && users.Count == 0 && store.SetupRequired)
        {
            userId = Guid.NewGuid().ToString("N");
            store.Db.Execute("INSERT INTO users(id,username,password_hash,created_ms) VALUES(?,?,?,?)", userId, access.Email, string.Empty, now.ToUnixTimeMilliseconds());
            store.Db.Execute("INSERT INTO setup_state(id,complete) VALUES(1,1) ON CONFLICT(id) DO UPDATE SET complete=1,capability_hash=NULL,expires_ms=NULL");
        }
        else return false;
        store.Db.Execute("INSERT INTO sessions(id,token_hash,user_id,csrf_hash,idle_expires_ms,absolute_expires_ms) VALUES(?,?,?,?,?,?)",
            sessionId, SecretHash.Token(token), userId, SecretHash.Token(csrf),
            now.AddHours(1).ToUnixTimeMilliseconds(), now.AddHours(12).ToUnixTimeMilliseconds());
        return true;
    });
    if (!admitted) return Problem(401, "access-sso-rejected");

    // The local session is independent after exchange: upstream Access revocation
    // is not immediately enforced against this session. No automatic reauthentication.
    ctx.Response.Cookies.Append("dvr_session", token, new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = true,
        Path = "/", MaxAge = TimeSpan.FromHours(12), IsEssential = true
    });
    return Results.Ok(new { expiresAtUtc = now.AddHours(12), csrfToken = csrf });
});

app.MapDelete("/api/v1/session", (HttpContext ctx, DvrStore store) =>
{
    var auth = Authenticate(ctx, store); if (auth is null) return Problem(401, "authentication-required");
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    store.Db.Transaction(() => { store.Db.Execute("UPDATE sessions SET revoked_ms=? WHERE id=?", now, auth.Id); store.Db.Execute("UPDATE playback_leases SET ended_ms=? WHERE session_id=? AND ended_ms IS NULL", now, auth.Id); });
    // Do not delete the shared cookie: a delayed logout response could erase a newer login's cookie.
    // The revoked session is rejected by Authenticate even while its cookie remains.
    return Results.NoContent();
});

var api = app.MapGroup("/api/v1").AddEndpointFilter(async (invocation, next) =>
{
    var ctx = invocation.HttpContext; var store = ctx.RequestServices.GetRequiredService<DvrStore>();
    var auth = Authenticate(ctx, store);
    if (auth is null) return Problem(401, "authentication-required");
    ctx.Items[typeof(SessionAuth)] = auth;
    return await next(invocation);
});
RecordingContentReview.Map(api);
api.MapGet("/activity", (DvrStore store) => Results.Ok(ControlReadModels.Activity(store)))
    .WithMetadata(new ActivityControlEndpoint());
api.MapPost("/activity/quiescence", async Task<IResult> (ActivityQuiescenceRequest request, DvrStore store, CancellationToken ct) =>
{
    try
    {
        var hold = await store.Activity.BeginAsync(request.DrainTimeoutMs, request.HoldMs, ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return new ActivityBeginResult(store, hold);
        }
        catch { store.Activity.Release(hold.Id); throw; }
    }
    catch (ActivityRefusal refusal) { return Results.Json(new { code = refusal.Code }, statusCode: refusal.Status); }
}).WithMetadata(new ActivityControlEndpoint());
api.MapDelete("/activity/quiescence/{id}", (string id, DvrStore store) =>
    Guid.TryParse(id, out var owner) && store.Activity.Release(owner)
        ? Results.NoContent()
        : Results.Json(new { code = "activity-quiescence-not-found" }, statusCode: 404))
    .WithMetadata(new ActivityControlEndpoint());
CoreFindEndpoints.Map(api);
GuideRefresh.Map(api);
api.MapGet("/integrations/sonarr/airings", SonarrMatches.Read);
CoreRecordingEndpoints.Map(api);
SeriesWatchEndpoints.Map(api);
ApiCredentialEndpoints.Map(api);
api.MapGet("/session", (HttpContext context) =>
    Results.Ok(new { userId = ((SessionAuth)context.Items[typeof(SessionAuth)]!).UserId }));

api.MapPost("/password", (PasswordChange request, HttpContext ctx, Passwords passwords) => cloudflareOnly ? Problem(403, "local-sign-in-disabled") : ChannelToolsEndpoints.Reply(() =>
{
    var session = (SessionAuth)ctx.Items[typeof(SessionAuth)]!;
    passwords.Change(session.UserId, session.Id, request.Current, request.Password, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    return new { changed = true };
}));
api.MapCatalog();
api.MapRecordings(showPlexLiveLink);
api.MapGet("/settings", (DvrStore store, StorageGate storage) => Results.Ok(ControlReadModels.Settings(store, storage)));
api.MapPatch("/settings", (StorageWrite request, StoragePolicyCommands commands, HttpContext context) =>
{
    try
    {
        commands.BrowserUpdate(request, context.RequestAborted);
        return Results.NoContent();
    }
    catch (StoragePolicyRefusal refusal) { return Problem(refusal.Status, refusal.Code); }
    catch (StoragePolicyOutcomeUnknown) { return Problem(503, "storage-command-outcome-unknown"); }
});
api.MapGet("/health", (DvrStore store, StorageGate storage, IConfiguration configuration) => Results.Ok(ControlReadModels.Health(store, storage, configuration)));

api.MapGet("/plex/episodes/status", (DvrStore store) => Results.Ok(PlexEpisodeIndex.Status(store)));
api.MapGet("/padding/suggestion", (string? title, DvrStore store) =>
{
    if (string.IsNullOrWhiteSpace(title) || title.Length > 300) return Problem(422, "padding-title-invalid");
    var (seconds, samples, late) = SmartPadding.Suggest(store, title);
    return Results.Ok(new { postPaddingSeconds = seconds, recordings = samples, ranLate = late });
});
api.MapGet("/health/weekly-note", (DvrStore store, StorageGate storage, IConfiguration configuration, PlexChannels channels) => Results.Ok(new
{
    text = WeeklyHealthNote.Compose(store, storage, DateTimeOffset.UtcNow, channels.List()),
    sent = Alerts.To(store, configuration).Any,
    lastSentMs = store.Db.Scalar<long?>("SELECT last_sent_ms FROM weekly_note_state WHERE id=1")
}));
api.MapGet("/cleanup/candidates", (DvrStore store, IConfiguration configuration) =>
    Results.Ok(CleanupCandidates.List(store, configuration["Dvr:PlexExportRoot"])));
// One approved delete at a time. Re-checks the recording is still a candidate (watched, Plex copy present, not kept).
api.MapPost("/cleanup/candidates/{id}/delete", (string id, DvrStore store, IConfiguration configuration, RetentionService retention) =>
    CleanupCandidates.IsCandidate(store, configuration["Dvr:PlexExportRoot"], id) ? retention.Remove(id, keepWins: true) : Problem(409, "cleanup-not-a-candidate"));
api.MapChannelTools();
api.MapHelpers();
api.MapAppSettings();
api.MapRecordingTimes();
api.MapRecordButton();
api.MapGet("/schedule/outlook", (DvrStore store, StorageGate storage) => Results.Ok(ScheduleOutlook.Read(store, storage)));

app.MapFallbackToFile("index.html");
ShowSetupCode(app.Services.GetRequiredService<DvrStore>());
app.Lifetime.ApplicationStarted.Register(() => UpdateSwap.Started(app.Services.GetRequiredService<DvrStore>().StateRoot));
app.Lifetime.ApplicationStarted.Register(() => { StartUp.Done(); if (open) StartUp.Browse(ownUrl); });
app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation("The DVR is ready at {Address}", ownUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal)));
app.Lifetime.ApplicationStarted.Register(() => SelfRepair.WatchForCrash(app.Services.GetRequiredService<DvrStore>().StateRoot, app.Configuration, app.Logger));
var workers = app.Services.GetServices<IHostedService>().ToArray();
// Windows only starts a service again when it ends without saying goodbye.
app.Lifetime.ApplicationStopping.Register(() => { if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService() && SelfRepair.Broke(workers)) System.Diagnostics.Process.GetCurrentProcess().Kill(); });
app.Run();
if (SelfRepair.Broke(workers)) Environment.Exit(SelfRepair.BrokenWorker);

// Whoever sets the DVR up from another device, or in a container, finds the one-time code in the log.
void ShowSetupCode(DvrStore store)
{
    if (openAtHome && !cloudflareOnly && store.SetupRequired && File.Exists(store.BootstrapFile))
        app.Logger.LogWarning("Setup code, good for 30 minutes: {Code}", File.ReadAllText(store.BootstrapFile).Trim());
}

static bool AtThisComputer(HttpContext context) =>
    context.Connection.RemoteIpAddress is { } peer && System.Net.IPAddress.IsLoopback(peer) && !ProxyOrigin.IsTrustedPublicProxy(context) &&
    context.Request.Host.Host is ("localhost" or "127.0.0.1" or "[::1]");

static bool DirectLocal(HttpContext context, int port) =>
    port != 0 && context.Connection.LocalPort == port &&
    System.Net.IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) &&
    !ProxyOrigin.IsTrustedPublicProxy(context) &&
    context.Request.Host == new HostString("127.0.0.1", port) &&
    context.Request.Headers["Sec-Fetch-Site"].ToString() is "" or "none" or "same-origin";

static bool AccessConfigured(IConfiguration config) =>
    !string.IsNullOrWhiteSpace(config["Dvr:AccessTeamDomain"]) &&
    !string.IsNullOrWhiteSpace(config["Dvr:AccessAudience"]) &&
    !string.IsNullOrWhiteSpace(config["Dvr:AccessEmail"]);

static IReadOnlyDictionary<string, object?>[] AccessUsers(DvrStore store, string email) =>
    store.Db.Query("SELECT id,username FROM users")
        .Where(row => string.Equals(row["username"] as string, email, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();

static Task<bool> ValidAccessAssertion(HttpContext context, AccessSso access)
{
    var assertions = context.Request.Headers["Cf-Access-Jwt-Assertion"];
    return assertions.Count == 1 && !string.IsNullOrWhiteSpace(assertions[0]) && !assertions[0]!.Contains(',')
        ? access.ValidateAsync(assertions[0], context.RequestAborted)
        : Task.FromResult(false);
}

static SessionAuth? Authenticate(HttpContext ctx, DvrStore store, bool refreshIdle = true)
{
    var token = ctx.Request.Cookies["dvr_session"]; if (string.IsNullOrWhiteSpace(token)) return null;
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var row = store.Db.Query("SELECT id,user_id,csrf_hash,idle_expires_ms,absolute_expires_ms FROM sessions WHERE token_hash=? AND revoked_ms IS NULL AND idle_expires_ms>? AND absolute_expires_ms>?", SecretHash.Token(token), now, now).SingleOrDefault();
    if (row is null) return null;
    if (ctx.Items[typeof(AccessSso)] is AccessSso access)
    {
        var matches = AccessUsers(store, access.Email);
        if (matches.Length != 1 || !Equals(matches[0]["id"], row["user_id"])) return null;
    }
    if (ctx.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
    {
        var csrf=ctx.Request.Cookies["dvr_csrf"];if(string.IsNullOrEmpty(csrf)||!FixedHex((string)row["csrf_hash"]!,SecretHash.Token(csrf)))return null;
    }
    // Staying signed in is written down at most once a minute, and not while a guide is being saved unless time is short.
    if (refreshIdle && (long)row["idle_expires_ms"]! is var left && left < Math.Min(now + 59 * 60_000L, (long)row["absolute_expires_ms"]!))
    {
        const string renew = "UPDATE sessions SET idle_expires_ms=MIN(absolute_expires_ms,?) WHERE id=?";
        if (!store.Db.TryExecute(renew, now + 3_600_000L, row["id"]) && left < now + 10 * 60_000L) store.Db.Execute(renew, now + 3_600_000L, row["id"]);
    }
    return new SessionAuth((string)row["id"]!, (string)row["user_id"]!);
}
static bool FixedHex(string left, string right) => left.Length == right.Length && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));
internal sealed record SetupRequest(string Username, string Password, string? BootstrapCapability = null);
internal sealed record LoginRequest(string Username, string Password);
internal sealed record SourceWrite(string? Id, string Name, string? PlaylistUrl, string? EpgUrl, bool Enabled, bool ClearPlaylist = false, bool ClearEpg = false);
internal sealed record ChannelPatch(bool Enabled, string? GuideKey = null, bool ClearGuideKey = false,
    bool RestoreProviderGuide = false, long? ExpectedVersion = null,string? RecordingReviewId = null);
internal sealed record ScheduleRequest(string ProgrammeId, int PrePaddingSeconds = 60, int PostPaddingSeconds = 120);
internal sealed record SeriesRuleRequest(string ProgrammeId, int PrePaddingSeconds = 60, int PostPaddingSeconds = 120);
internal sealed record StorageWrite(long FreeSpaceReserveBytes, long QuotaBytes, bool ApproveStorageRoot, bool ApproveStoragePolicy, string? ExpectedStorageRoot = null, long? ExpectedSettingsVersion = null);
internal sealed record SessionAuth(string Id, string UserId);
internal sealed class ActivityControlEndpoint { }

public partial class Program { }
