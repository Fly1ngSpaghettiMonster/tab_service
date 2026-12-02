using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Npgsql;
using TabService;
using TabService.Data;
using TabService.Hubs;
using TabService.Live;
using TabService.Security;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<TabOptions>(builder.Configuration.GetSection(TabOptions.Section));
var tab = builder.Configuration.GetSection(TabOptions.Section).Get<TabOptions>() ?? new TabOptions();
if (tab.ApiKey.Length < 16)
    throw new InvalidOperationException("Tab:ApiKey (env Tab__ApiKey) must be set to a random string of at least 16 characters.");
if (tab.AdminKey.Length is > 0 and < 32)
    throw new InvalidOperationException("Tab:AdminKey (env Tab__AdminKey) must be at least 32 characters, or empty to disable the admin dashboard.");

var connectionString = builder.Configuration.GetConnectionString("Db")
    ?? throw new InvalidOperationException("ConnectionStrings:Db (env ConnectionStrings__Db) is not set.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<SampleStore>();
builder.Services.AddSingleton<ConnectionTracker>();
builder.Services.AddSingleton<SessionService>();
builder.Services.AddSingleton<SampleIngest>();
builder.Services.AddHostedService<RetentionService>();

builder.Services.AddSignalR(o =>
{
    o.KeepAliveInterval = TimeSpan.FromSeconds(15);
    o.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
    o.MaximumReceiveMessageSize = 512 * 1024; // room for a full sample batch
});

// The container sits behind Nginx Proxy Manager, which terminates TLS. Trust its X-Forwarded-* headers
// (the API port must only be reachable from the proxy, not from the internet).
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("create", ctx => PerIp(ctx, 10));
    o.AddPolicy("owner", ctx => PerIp(ctx, 30));
    o.AddPolicy("upload", ctx => PerIp(ctx, 240)); // a whole trip in batches of MaxBatchSize
    o.AddPolicy("view", ctx => PerIp(ctx, 60));
    o.AddPolicy("hub", ctx => PerIp(ctx, 120));
    o.AddPolicy("admin", ctx => PerIp(ctx, 120)); // the key itself (>= 32 random chars) is what stops guessing
});

// Only used for the admin analytics responses (large, no secrets); see UseWhen below.
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);

var origins = tab.AllowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (origins.Length > 0)
        p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
}));

var app = builder.Build();

app.UseForwardedHeaders();
if (!string.IsNullOrWhiteSpace(tab.PathBase)) app.UsePathBase(tab.PathBase);
app.UseCors();
app.UseRateLimiter();
app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/api/admin/analytics"), a => a.UseResponseCompression());

app.MapGet("/health", async (NpgsqlDataSource db, CancellationToken ct) =>
{
    await using var cmd = db.CreateCommand("SELECT 1");
    await cmd.ExecuteScalarAsync(ct);
    return Results.Ok(new { status = "ok", version = AppVersion.Display });
});

var api = app.MapGroup("/api");

// Phone: start sharing. Requires the server-wide API key; returns the per-session owner token and share link.
api.MapPost("/sessions", async (HttpRequest http, CreateSessionRequest? body, SessionService service, IOptions<TabOptions> options, CancellationToken ct) =>
{
    if (!Tokens.EqualsConstantTime(http.Headers["X-Api-Key"].ToString(), options.Value.ApiKey))
        return Results.Unauthorized();
    return Results.Ok(await service.CreateAsync(body ?? new CreateSessionRequest(null, null, null), ct));
}).RequireRateLimiting("create");

// Phone: make sure a session with this id exists, and with "open" that it is open. The phone chooses
// the id and tokens, so calling this again resumes the same journey under the same link.
api.MapPut("/sessions/{id:guid}", async (Guid id, HttpRequest http, PutSessionRequest body, SessionService service, IOptions<TabOptions> options, CancellationToken ct) =>
{
    if (!Tokens.EqualsConstantTime(http.Headers["X-Api-Key"].ToString(), options.Value.ApiKey))
        return Results.Unauthorized();
    if (id == Guid.Empty || !Tokens.IsWellFormed(body.OwnerToken) || !Tokens.IsWellFormed(body.ViewerToken))
        return Results.BadRequest();
    try
    {
        return await service.PutAsync(id, body, ct) is { } session ? Results.Ok(session) : Results.Conflict();
    }
    catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
    {
        return Results.Conflict(); // the viewer token belongs to another session
    }
}).RequireRateLimiting("owner");

// Phone: samples outside the live connection, e.g. a whole trip uploaded later. Unlike the hub, this
// also accepts closed sessions; it never opens one, so a dead link stays dead.
api.MapPost("/sessions/{id:guid}/samples", async (Guid id, HttpRequest http, SampleDto[] batch, SessionStore sessions, SampleIngest ingest, IOptions<TabOptions> options, CancellationToken ct) =>
{
    var session = await sessions.GetAsync(id, ct);
    if (session is null || !Tokens.Matches(BearerToken(http), session.OwnerTokenHash))
        return Results.Unauthorized();
    if (batch.Length == 0 || batch.Length > options.Value.MaxBatchSize) return Results.BadRequest();
    return Results.Ok(await ingest.IngestAsync(id, batch, ct));
}).RequireRateLimiting("upload");

// Phone: the trip is paused. The link keeps working; PUT with "open" ends the pause.
api.MapPost("/sessions/{id:guid}/pause", async (Guid id, HttpRequest http, SessionStore sessions, SessionService service, CancellationToken ct) =>
{
    var session = await sessions.GetAsync(id, ct);
    if (session is null || !Tokens.Matches(BearerToken(http), session.OwnerTokenHash))
        return Results.Unauthorized();
    await service.SetPausedAsync(id, true, ct);
    return Results.NoContent();
}).RequireRateLimiting("owner");

// Phone: stop sharing ("revoked") or trip finished ("ended"). The link stops working immediately.
api.MapPost("/sessions/{id:guid}/close", async (Guid id, HttpRequest http, CloseSessionRequest? body, SessionStore sessions, SessionService service, CancellationToken ct) =>
{
    var session = await sessions.GetAsync(id, ct);
    if (session is null || !Tokens.Matches(BearerToken(http), session.OwnerTokenHash))
        return Results.Unauthorized();
    var reason = CloseReasons.IsClientReason(body?.Reason) ? body!.Reason! : CloseReasons.Revoked;
    await service.CloseAsync(id, reason, ct);
    return Results.NoContent();
}).RequireRateLimiting("owner");

// Viewer without a live connection: the full raw route so far.
api.MapGet("/view", async (HttpRequest http, SessionStore sessions, SampleStore samples, CancellationToken ct) =>
{
    var token = http.Headers["X-Viewer-Token"].ToString();
    if (string.IsNullOrEmpty(token)) return Results.NotFound();
    var session = await sessions.GetByViewerTokenHashAsync(Tokens.Hash(token), ct);
    if (session is null || !session.IsOpen) return Results.NotFound();
    return Results.Ok(new Snapshot(session.ToInfo(), await samples.GetAllAsync(session.Id, ct)));
}).RequireRateLimiting("view");

// Admin dashboard: every stored session, open or closed. Requires the admin key.
api.MapGet("/admin/sessions", async (HttpRequest http, SessionStore sessions, IOptions<TabOptions> options, CancellationToken ct) =>
    TripHub.IsAdmin(http.Headers["X-Admin-Key"].ToString(), options.Value)
        ? Results.Ok(await sessions.ListAllAsync(ct))
        : Results.Unauthorized())
    .RequireRateLimiting("admin");

// Admin dashboard: permanently deletes one session and its samples (e.g. a duplicate). Requires the admin key.
api.MapDelete("/admin/sessions/{id:guid}", async (Guid id, HttpRequest http, SessionService service, IOptions<TabOptions> options, CancellationToken ct) =>
{
    if (!TripHub.IsAdmin(http.Headers["X-Admin-Key"].ToString(), options.Value)) return Results.Unauthorized();
    return await service.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound();
}).RequireRateLimiting("admin");

// Admin analytics: sessions with their samples (as columns) whose time is in [from, to). Both optional.
api.MapGet("/admin/analytics/samples", async (HttpRequest http, DateTimeOffset? from, DateTimeOffset? to,
    SessionStore sessions, SampleStore samples, IOptions<TabOptions> options, CancellationToken ct) =>
{
    if (!TripHub.IsAdmin(http.Headers["X-Admin-Key"].ToString(), options.Value)) return Results.Unauthorized();
    var list = await sessions.ListWithSamplesInRangeAsync(from, to, ct);
    var columns = await samples.GetRangeAsync(from, to, ct);
    // Only sessions found by both queries: one deleted or first filled in between them is left out.
    var result = list.Where(s => columns.ContainsKey(s.SessionId))
        .Select(s => new AnalyticsSession(s, columns[s.SessionId]))
        .ToList();
    return Results.Ok(new AnalyticsSamplesResponse(result));
}).RequireRateLimiting("admin");

// Admin analytics: ingest per time bucket and latency, for samples received in [from, to). Both optional.
api.MapGet("/admin/analytics/pipeline", async (HttpRequest http, DateTimeOffset? from, DateTimeOffset? to, int? bucketMinutes,
    SampleStore samples, IOptions<TabOptions> options, CancellationToken ct) =>
{
    if (!TripHub.IsAdmin(http.Headers["X-Admin-Key"].ToString(), options.Value)) return Results.Unauthorized();
    var bucket = TimeSpan.FromMinutes(Math.Clamp(bucketMinutes ?? 60, 1, 1440));
    var ingest = await samples.GetIngestAsync(from, to, bucket, ct);
    var latency = await samples.GetLatencyAsync(from, to, ct);
    return Results.Ok(new PipelineResponse(ingest, latency));
}).RequireRateLimiting("admin");

// The domain root has no page of its own: send people to the web app.
app.MapGet("/", () => Results.Redirect("/view/"));

app.MapHub<TripHub>("/hubs/trip").RequireRateLimiting("hub");

// Logged before the database is touched, so the running version is known even when the database is down.
app.Logger.LogInformation("TAB service {Version} starting (assembly {AssemblyVersion}, commit {Commit})",
    AppVersion.Display, AppVersion.AssemblyVersion, AppVersion.Commit);

await Database.InitializeAsync(app.Services);
app.Run();

static RateLimitPartition<string> PerIp(HttpContext ctx, int perMinute) =>
    RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) });

static string? BearerToken(HttpRequest http)
{
    var header = http.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
}
