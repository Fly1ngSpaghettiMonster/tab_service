using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using TabService.Data;
using TabService.Hubs;

namespace TabService.Live;

/// <summary>Validates, stores and forwards samples, whether they arrive over the hub or over HTTP.</summary>
public sealed class SampleIngest(
    SessionStore sessions,
    SampleStore samples,
    IHubContext<TripHub> hub,
    IOptions<TabOptions> options,
    ILogger<SampleIngest> log)
{
    /// <summary>The caller must already have checked the owner token and the batch size (at least one).</summary>
    public async Task<UploadResult> IngestAsync(Guid sessionId, SampleDto[] batch, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var oldest = now.AddDays(-options.Value.RetentionDays);
        var newest = now.AddHours(1);
        var valid = batch
            .Where(s => s.Sequence >= 0 && s.Segment >= 0
                && s.Latitude is >= -90 and <= 90 && s.Longitude is >= -180 and <= 180
                && s.TimestampUtc >= oldest && s.TimestampUtc <= newest)
            .ToList();
        var rejected = batch.Length - valid.Count;
        if (rejected > 0) log.LogWarning("Session {Session}: dropped {Count} invalid samples", sessionId, rejected);
        valid = valid.DistinctBy(s => s.Sequence).OrderBy(s => s.Sequence).ToList();

        var inserted = await samples.InsertAsync(sessionId, valid, ct);
        // Acknowledge the whole batch, invalid samples included, so the phone never retries them forever.
        var last = await sessions.TouchAsync(sessionId, batch.Max(s => s.Sequence), ct);

        if (inserted.Count > 0)
            await hub.Clients.Group(TripHub.Group(sessionId))
                .SendAsync(HubEvents.Samples, valid.Where(s => inserted.Contains(s.Sequence)).ToList(), ct);
        return new UploadResult(batch.Length, inserted.Count, rejected, last);
    }
}
