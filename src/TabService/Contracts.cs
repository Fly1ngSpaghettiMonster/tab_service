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

public static class CloseReasons
{
    public const string Ended = "ended";
    public const string Revoked = "revoked";
    public const string Expired = "expired";

    /// <summary>Stored after the trip, never shared live.</summary>
    public const string Uploaded = "uploaded";

    public static bool IsClientReason(string? reason) => reason is Ended or Revoked;
}
