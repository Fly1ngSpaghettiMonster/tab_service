namespace TabService;

/// <summary>
/// One raw GPS fix, exactly as recorded by the phone (mirrors GpsSample in tab_mobile/src/geo/stats.ts).
/// No filtering or smoothing happens on the server, so every client can derive the same results.
/// </summary>
public sealed record SampleDto(
    int Sequence,
    DateTimeOffset TimestampUtc,
    double Latitude,
    double Longitude,
    double? SpeedMps,
    double? AccuracyMeters,
    double? AltitudeMeters,
    double? Heading,
    string? Provider,
    int? SatellitesUsed,
    int? SatellitesInView,
    double? SpeedAccuracyMps,
    double? BearingAccuracyDeg,
    // Part of the trip: 0 for the first, one more after each pause. Older apps do not send it.
    int Segment = 0);

public sealed record CreateSessionRequest(string? ClientTripId, DateTimeOffset? StartedAtUtc, string? LocationSource);

public sealed record CreateSessionResponse(Guid SessionId, string OwnerToken, string ViewerUrl);

/// <summary>
/// Body of PUT /api/sessions/{id}: the phone makes the id and both tokens itself, so a trip keeps
/// its session and link however often sharing is stopped and started again.
/// </summary>
public sealed record PutSessionRequest(
    string? OwnerToken,
    string? ViewerToken,
    string? ClientTripId,
    DateTimeOffset? StartedAtUtc,
    string? LocationSource,
    bool Open);

public sealed record PutSessionResponse(Guid SessionId, string ViewerUrl, int LastSequence);

/// <summary>Result of one batch of samples.</summary>
/// <param name="Inserted">Samples that were new.</param>
/// <param name="Rejected">Samples that cannot be stored: invalid, or older than the retention period.</param>
public sealed record UploadResult(int Received, int Inserted, int Rejected, int LastSequence);

public sealed record CloseSessionRequest(string? Reason);

/// <summary>What a viewer learns about a session.</summary>
public sealed record SessionInfo(
    Guid SessionId,
    DateTimeOffset StartedAtUtc,
    string? LocationSource,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    int LastSequence,
    DateTimeOffset? ClosedAt,
    string? CloseReason,
    DateTimeOffset? PausedAt);

/// <summary>One row of the admin dashboard's session list.</summary>
public sealed record AdminSessionSummary(
    Guid SessionId,
    string? ClientTripId,
    DateTimeOffset StartedAtUtc,
    string? LocationSource,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? ClosedAt,
    string? CloseReason,
    long SampleCount,
    DateTimeOffset? FirstSampleUtc,
    DateTimeOffset? LastSampleUtc,
    DateTimeOffset? PausedAt);

public sealed record Snapshot(SessionInfo Session, IReadOnlyList<SampleDto> Samples);

/// <summary>GET /api/admin/analytics/samples: sessions with their samples in the requested time range.</summary>
public sealed record AnalyticsSamplesResponse(IReadOnlyList<AnalyticsSession> Sessions);

/// <summary>One session (same shape as a row of GET /api/admin/sessions) with its samples in range.</summary>
public sealed record AnalyticsSession(AdminSessionSummary Session, SampleColumns Samples);

/// <summary>
/// Samples as parallel arrays (one entry per sample, all the same length), which keeps large ranges small.
/// Times are Unix milliseconds.
/// </summary>
public sealed class SampleColumns
{
    public List<int> Seq { get; } = [];
    public List<int> Seg { get; } = [];
    public List<long> T { get; } = [];
    public List<long> Rx { get; } = [];
    public List<double> Lat { get; } = [];
    public List<double> Lon { get; } = [];
    public List<double?> Spd { get; } = [];
    public List<double?> SpdAcc { get; } = [];
    public List<double?> Acc { get; } = [];
    public List<double?> Alt { get; } = [];
    public List<double?> Head { get; } = [];
    public List<double?> BrgAcc { get; } = [];
    public List<int?> SatU { get; } = [];
    public List<int?> SatV { get; } = [];
    public List<string?> Prov { get; } = [];
}

/// <summary>GET /api/admin/analytics/pipeline: ingest volume over time and end-to-end latency.</summary>
public sealed record PipelineResponse(IReadOnlyList<IngestBucket> Ingest, PipelineLatency Latency);

public sealed record IngestBucket(DateTimeOffset BucketStart, long Samples, long Sessions);

public sealed record PipelineLatency(LatencyStats Overall, LatencyStats Live, LatencyStats Uploaded);

/// <summary>received_at - time in milliseconds. The ms fields are null when Count is 0.</summary>
public sealed record LatencyStats(long Count, double? P50Ms, double? P95Ms, double? MaxMs);

public static class CloseReasons
{
    public const string Ended = "ended";
    public const string Revoked = "revoked";
    public const string Expired = "expired";

    /// <summary>Stored after the trip, never shared live.</summary>
    public const string Uploaded = "uploaded";

    public static bool IsClientReason(string? reason) => reason is Ended or Revoked;
}
