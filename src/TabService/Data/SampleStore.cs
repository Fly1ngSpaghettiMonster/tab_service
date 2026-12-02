using Npgsql;
using NpgsqlTypes;

namespace TabService.Data;

public sealed class SampleStore(NpgsqlDataSource db)
{
    /// <summary>
    /// Inserts a batch in one statement. Samples already stored (same session + sequence) are skipped,
    /// so re-sending after a reconnect is harmless. Returns the sequences that were actually new.
    /// </summary>
    public async Task<HashSet<int>> InsertAsync(Guid sessionId, IReadOnlyList<SampleDto> samples, CancellationToken ct)
    {
        if (samples.Count == 0) return [];

        await using var cmd = db.CreateCommand(
            """
            INSERT INTO gps_samples (session_id, sequence, time, latitude, longitude, speed_mps, accuracy_m, altitude_m,
                                     heading, provider, satellites_used, satellites_in_view, speed_accuracy_mps, bearing_accuracy_deg, segment)
            SELECT @sid, u.* FROM unnest(@seq, @time, @lat, @lon, @speed, @acc, @alt, @heading, @provider,
                                         @satUsed, @satView, @speedAcc, @bearingAcc, @segment)
                AS u(sequence, time, latitude, longitude, speed_mps, accuracy_m, altitude_m, heading, provider,
                     satellites_used, satellites_in_view, speed_accuracy_mps, bearing_accuracy_deg, segment)
            -- A sequence is stored once per session, even if re-sent with a different timestamp.
            WHERE NOT EXISTS (SELECT 1 FROM gps_samples g WHERE g.session_id = @sid AND g.sequence = u.sequence)
            ON CONFLICT DO NOTHING
            RETURNING sequence
            """);
        var p = cmd.Parameters;
        p.AddWithValue("sid", sessionId);
        p.Add(Array("seq", NpgsqlDbType.Integer, samples.Select(s => (object?)s.Sequence)));
        p.Add(Array("time", NpgsqlDbType.TimestampTz, samples.Select(s => (object?)s.TimestampUtc.UtcDateTime)));
        p.Add(Array("lat", NpgsqlDbType.Double, samples.Select(s => (object?)s.Latitude)));
        p.Add(Array("lon", NpgsqlDbType.Double, samples.Select(s => (object?)s.Longitude)));
        p.Add(Array("speed", NpgsqlDbType.Double, samples.Select(s => (object?)s.SpeedMps)));
        p.Add(Array("acc", NpgsqlDbType.Double, samples.Select(s => (object?)s.AccuracyMeters)));
        p.Add(Array("alt", NpgsqlDbType.Double, samples.Select(s => (object?)s.AltitudeMeters)));
        p.Add(Array("heading", NpgsqlDbType.Double, samples.Select(s => (object?)s.Heading)));
        p.Add(Array("provider", NpgsqlDbType.Text, samples.Select(s => (object?)s.Provider)));
        p.Add(Array("satUsed", NpgsqlDbType.Integer, samples.Select(s => (object?)s.SatellitesUsed)));
        p.Add(Array("satView", NpgsqlDbType.Integer, samples.Select(s => (object?)s.SatellitesInView)));
        p.Add(Array("speedAcc", NpgsqlDbType.Double, samples.Select(s => (object?)s.SpeedAccuracyMps)));
        p.Add(Array("bearingAcc", NpgsqlDbType.Double, samples.Select(s => (object?)s.BearingAccuracyDeg)));
        p.Add(Array("segment", NpgsqlDbType.Integer, samples.Select(s => (object?)s.Segment)));

        var inserted = new HashSet<int>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) inserted.Add(reader.GetInt32(0));
        return inserted;
    }

    public async Task<List<SampleDto>> GetAllAsync(Guid sessionId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT sequence, time, latitude, longitude, speed_mps, accuracy_m, altitude_m, heading, provider,
                   satellites_used, satellites_in_view, speed_accuracy_mps, bearing_accuracy_deg, segment
            FROM gps_samples WHERE session_id = @sid ORDER BY sequence
            """);
        cmd.Parameters.AddWithValue("sid", sessionId);
        var list = new List<SampleDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new SampleDto(
                r.GetInt32(0),
                r.GetFieldValue<DateTimeOffset>(1),
                r.GetDouble(2),
                r.GetDouble(3),
                NullableDouble(r, 4),
                NullableDouble(r, 5),
                NullableDouble(r, 6),
                NullableDouble(r, 7),
                r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? null : r.GetInt32(9),
                r.IsDBNull(10) ? null : r.GetInt32(10),
                NullableDouble(r, 11),
                NullableDouble(r, 12),
                r.GetInt32(13)));
        }
        return list;
    }

    /// <summary>
    /// Every sample with time in [from, to) (null = unbounded), as columns per session, ordered by sequence.
    /// One query for all sessions.
    /// </summary>
    public async Task<Dictionary<Guid, SampleColumns>> GetRangeAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            $"""
            SELECT session_id, sequence, segment, time, received_at, latitude, longitude, speed_mps, speed_accuracy_mps,
                   accuracy_m, altitude_m, heading, bearing_accuracy_deg, satellites_used, satellites_in_view, provider
            FROM gps_samples WHERE true {RangeCondition("time", from, to)}
            ORDER BY session_id, sequence
            """);
        AddRangeParameters(cmd, from, to);
        var result = new Dictionary<Guid, SampleColumns>();
        SampleColumns? c = null;
        var current = Guid.Empty;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.GetGuid(0);
            if (c is null || id != current)
            {
                current = id;
                c = new SampleColumns();
                result[id] = c;
            }
            c.Seq.Add(r.GetInt32(1));
            c.Seg.Add(r.GetInt32(2));
            c.T.Add(r.GetFieldValue<DateTimeOffset>(3).ToUnixTimeMilliseconds());
            c.Rx.Add(r.GetFieldValue<DateTimeOffset>(4).ToUnixTimeMilliseconds());
            c.Lat.Add(r.GetDouble(5));
            c.Lon.Add(r.GetDouble(6));
            c.Spd.Add(NullableDouble(r, 7));
            c.SpdAcc.Add(NullableDouble(r, 8));
            c.Acc.Add(NullableDouble(r, 9));
            c.Alt.Add(NullableDouble(r, 10));
            c.Head.Add(NullableDouble(r, 11));
            c.BrgAcc.Add(NullableDouble(r, 12));
            c.SatU.Add(r.IsDBNull(13) ? null : r.GetInt32(13));
            c.SatV.Add(r.IsDBNull(14) ? null : r.GetInt32(14));
            c.Prov.Add(r.IsDBNull(15) ? null : r.GetString(15));
        }
        return result;
    }

    /// <summary>Samples and distinct sessions per time bucket of received_at in [from, to), oldest first.</summary>
    public async Task<List<IngestBucket>> GetIngestAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan bucket, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            $"""
            SELECT time_bucket(@bucket, received_at) AS b, count(*), count(DISTINCT session_id)
            FROM gps_samples WHERE true {RangeCondition("received_at", from, to)}
            GROUP BY b ORDER BY b
            """);
        cmd.Parameters.AddWithValue("bucket", bucket);
        AddRangeParameters(cmd, from, to);
        var list = new List<IngestBucket>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new IngestBucket(r.GetFieldValue<DateTimeOffset>(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>
    /// Latency (received_at - time, ms) of samples received in [from, to): overall, for live sessions
    /// (close reason not "uploaded", including open ones) and for sessions uploaded after the trip.
    /// </summary>
    public async Task<PipelineLatency> GetLatencyAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        const string stats =
            """
            count(*) FILTER (WHERE {0}),
            percentile_cont(0.5) WITHIN GROUP (ORDER BY ms) FILTER (WHERE {0}),
            percentile_cont(0.95) WITHIN GROUP (ORDER BY ms) FILTER (WHERE {0}),
            max(ms) FILTER (WHERE {0})
            """;
        await using var cmd = db.CreateCommand(
            $"""
            SELECT {string.Format(stats, "true")},
                   {string.Format(stats, "NOT uploaded")},
                   {string.Format(stats, "uploaded")}
            FROM (
                SELECT (extract(epoch FROM g.received_at - g.time) * 1000)::double precision AS ms,
                       coalesce(s.close_reason = '{CloseReasons.Uploaded}', false) AS uploaded
                FROM gps_samples g LEFT JOIN share_sessions s ON s.id = g.session_id
                WHERE true {RangeCondition("g.received_at", from, to)}
            ) x
            """);
        AddRangeParameters(cmd, from, to);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return new PipelineLatency(Latency(r, 0), Latency(r, 4), Latency(r, 8));

        static LatencyStats Latency(NpgsqlDataReader r, int i) =>
            new(r.GetInt64(i), NullableDouble(r, i + 1), NullableDouble(r, i + 2), NullableDouble(r, i + 3));
    }

    /// <summary>SQL for an optional [from, to) filter on a column, starting with AND. Pair with <see cref="AddRangeParameters"/>.</summary>
    internal static string RangeCondition(string column, DateTimeOffset? from, DateTimeOffset? to) =>
        (from is null ? "" : $" AND {column} >= @from") + (to is null ? "" : $" AND {column} < @to");

    internal static void AddRangeParameters(NpgsqlCommand cmd, DateTimeOffset? from, DateTimeOffset? to)
    {
        // Npgsql only writes UTC values to timestamptz.
        if (from is { } f) cmd.Parameters.AddWithValue("from", f.ToUniversalTime());
        if (to is { } t) cmd.Parameters.AddWithValue("to", t.ToUniversalTime());
    }

    private static double? NullableDouble(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    // object?[] with DBNull for missing values: the simplest array shape Npgsql accepts for nullable columns.
    private static NpgsqlParameter Array(string name, NpgsqlDbType elementType, IEnumerable<object?> values) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values.Select(v => v ?? DBNull.Value).ToArray() };
}
