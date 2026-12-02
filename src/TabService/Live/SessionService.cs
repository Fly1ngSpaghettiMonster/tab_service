using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using TabService.Data;
using TabService.Hubs;
using TabService.Security;

namespace TabService.Live;

public sealed class SessionService(
    SessionStore sessions,
    ConnectionTracker tracker,
    IHubContext<TripHub> hub,
    IOptions<TabOptions> options,
    ILogger<SessionService> log)
{
    public async Task<CreateSessionResponse> CreateAsync(CreateSessionRequest req, CancellationToken ct)
    {
        var ownerToken = Tokens.New();
        var viewerToken = Tokens.New();
        var id = await sessions.CreateAsync(
            Trim(req.ClientTripId, 64), req.StartedAtUtc ?? DateTimeOffset.UtcNow, Trim(req.LocationSource, 128),
            Tokens.Hash(ownerToken), Tokens.Hash(viewerToken), ct);
        log.LogInformation("Session {Session} created", id);

        return new CreateSessionResponse(id, ownerToken, ViewerUrl(viewerToken));
    }

    /// <summary>
    /// Creates the session if it is unknown (never seen, or deleted after retention); with Open, opens
    /// it again if it was closed or paused. Null if the id or the link belongs to someone else.
    /// </summary>
    public async Task<PutSessionResponse?> PutAsync(Guid id, PutSessionRequest req, CancellationToken ct)
    {
        var viewerHash = Tokens.Hash(req.ViewerToken!);
        var created = await sessions.TryCreateAsync(
            id, Trim(req.ClientTripId, 64), req.StartedAtUtc ?? DateTimeOffset.UtcNow, Trim(req.LocationSource, 128),
            Tokens.Hash(req.OwnerToken!), viewerHash, req.Open ? null : CloseReasons.Uploaded, ct);
        var session = await sessions.GetAsync(id, ct);
        if (session is null || !Tokens.Matches(req.OwnerToken, session.OwnerTokenHash)) return null;
        // The link must be the one this session was created with.
        if ((await sessions.GetByViewerTokenHashAsync(viewerHash, ct))?.Id != id) return null;

        if (created)
        {
            log.LogInformation("Session {Session} created by the phone ({State})", id, req.Open ? "open" : "upload only");
        }
        else if (req.Open && (!session.IsOpen || session.PausedAt is not null))
        {
            await sessions.ReopenAsync(id, ct);
            log.LogInformation("Session {Session} opened again", id);
            await hub.Clients.Group(TripHub.Group(id)).SendAsync(HubEvents.SessionResumed, ct);
        }
        return new PutSessionResponse(id, ViewerUrl(req.ViewerToken!), session.LastSequence);
    }

    /// <summary>Marks an open session as paused (or no longer paused) and tells its viewers.</summary>
    public async Task SetPausedAsync(Guid id, bool paused, CancellationToken ct)
    {
        if (!await sessions.SetPausedAsync(id, paused, ct)) return;
        log.LogInformation("Session {Session} {State}", id, paused ? "paused" : "resumed");
        await hub.Clients.Group(TripHub.Group(id)).SendAsync(paused ? HubEvents.SessionPaused : HubEvents.SessionResumed, ct);
    }

    /// <summary>Closes a session, tells its viewers, and disconnects them.</summary>
    public async Task<bool> CloseAsync(Guid id, string reason, CancellationToken ct)
    {
        var closed = await sessions.CloseAsync(id, reason, ct);
        if (closed) log.LogInformation("Session {Session} closed ({Reason})", id, reason);
        await DisconnectViewersAsync(id, reason);
        return closed;
    }

    /// <summary>
    /// Admin: permanently deletes a session and its samples. An open session is closed first
    /// ("revoked"), so its viewers get SessionClosed and are disconnected. False if it does not exist.
    /// </summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        var session = await sessions.GetAsync(id, ct);
        if (session is null) return false;
        if (session.IsOpen) await CloseAsync(id, CloseReasons.Revoked, ct);

        var samples = await sessions.DeleteAsync(id, ct);
        if (samples is null) return false;
        log.LogInformation("Session {Session} deleted by admin ({Samples} samples)", id, samples);
        return true;
    }

    public async Task DisconnectViewersAsync(Guid id, string reason)
    {
        try
        {
            await hub.Clients.Group(TripHub.Group(id)).SendAsync(HubEvents.SessionClosed, reason);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Failed to notify viewers of {Session}", id);
        }
        foreach (var viewer in tracker.TakeViewers(id)) viewer.Abort();
    }

    // The viewer token goes in the fragment: browsers never send it to any server, so it stays out of logs.
    private string ViewerUrl(string viewerToken) => $"{options.Value.PublicViewerUrl.TrimEnd('/')}#{viewerToken}";

    private static string? Trim(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
