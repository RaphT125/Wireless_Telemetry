using CsvHelper;
using Npgsql;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Transactions;
using Telemetry.Contracts;

namespace Telemetry.Analysis;

public class TelemetryService(NpgsqlDataSource db) : ITelemetryService
{
    private static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(2);
    private const double MinSessionMoveM = 30;
    private const double MovingSpeedMs = 2;

    private readonly SemaphoreSlim detectLock = new(1, 1);
    private readonly Dictionary<string, DateTime> checkedUntil = [];

    public async Task<IEnumerable<SessionDto>> ListSessions(DateTime? from, DateTime? to, string? device){
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand();
        cmd.Connection = conn;

        var where = new List<string>();
        if (from is not null) { where.Add("timeEnd >= @from"); cmd.Parameters.AddWithValue("from", from.Value.ToUniversalTime()); }
        if (to is not null) { where.Add("timeStart <= @to"); cmd.Parameters.AddWithValue("to", to.Value.ToUniversalTime()); }
        if (device is not null) { where.Add("device = @device"); cmd.Parameters.AddWithValue("device", device); }

        cmd.CommandText = "SELECT sessionID, sName, dName, device, timeStart, timeEnd, trackID FROM sessions"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
            + " ORDER BY timeStart";

        await using var reader = await cmd.ExecuteReaderAsync();

        var list = new List<SessionDto>();
        while (await reader.ReadAsync())
        {
            list.Add(new SessionDto(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetDateTime(4),
                reader.GetDateTime(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6)));
        }
        return list;
    }

    public async Task<SessionDto?> GetSession(Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT sessionID, sName, dName, device, timeStart, timeEnd, trackID FROM sessions WHERE sessionID = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
            return null;

        return new SessionDto(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetDateTime(4), reader.GetDateTime(5), reader.IsDBNull(6) ? null : reader.GetGuid(6));
    }

    public async Task<bool> UpdateSession(Guid id, UpdateSessionRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE sessions SET sName = COALESCE(@sName, sName), dName = COALESCE(@dName, dName), trackID = COALESCE(@trackID, trackID) WHERE sessionID = @id", conn);

        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("sName", NpgsqlTypes.NpgsqlDbType.Text, (object?)req.SName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("dName", NpgsqlTypes.NpgsqlDbType.Text, (object?)req.DName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("trackID", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)req.TrackID ?? DBNull.Value);

        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<bool> DeleteSession(Guid id)
    {
        var session = await GetSession(id);
        if (session is null)
            return false;

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var limit = new NpgsqlCommand("SET LOCAL timescaledb.max_tuples_decompressed_per_dml_transaction = 0", conn, tx))
        {
            await limit.ExecuteNonQueryAsync();
        }

        await using (var data = new NpgsqlCommand("DELETE FROM car_data WHERE device = @device AND time >= @from AND time <= @to", conn, tx))
        {
            data.Parameters.AddWithValue("device", session.Device);
            data.Parameters.AddWithValue("from", session.TimeStart.ToUniversalTime());
            data.Parameters.AddWithValue("to", session.TimeEnd.ToUniversalTime());
            await data.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand("DELETE FROM sessions WHERE sessionID = @id", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        var deleted = await cmd.ExecuteNonQueryAsync() > 0;

        await tx.CommitAsync();
        return deleted;
    }

    public async Task<SessionData?> GetData(Guid id, string[]? channels, DateTime? from, DateTime? to)
    {
        var session = await GetSession(id);
        if (session is null)
            return null;

        var start = from?.ToUniversalTime() ?? session.TimeStart;
        var end = to?.ToUniversalTime() ?? session.TimeEnd;

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand();
        cmd.Connection = conn;
        cmd.CommandText = "SELECT signal, unit, time, value FROM car_data WHERE device = @device AND time >= @from AND time <= @to"
            + (channels is { Length: > 0 } ? " AND signal = ANY(@channels)" : "")
            + " ORDER BY signal, time";
        cmd.Parameters.AddWithValue("device", session.Device);
        cmd.Parameters.AddWithValue("from", start);
        cmd.Parameters.AddWithValue("to", end);
        if (channels is { Length: > 0 })
            cmd.Parameters.AddWithValue("channels", channels);

        await using var reader = await cmd.ExecuteReaderAsync();

        var raw = new Dictionary<string, (string Unit, List<double> Times, List<double> Values)>();
        while (await reader.ReadAsync())
        {
            var signal = reader.GetString(0);
            if (!raw.TryGetValue(signal, out var s))
            {
                s = (reader.GetString(1), new List<double>(), new List<double>());
                raw[signal] = s;
            }
            s.Times.Add((reader.GetDateTime(2) - start).TotalMilliseconds);
            s.Values.Add(reader.GetDouble(3));
        }

        var series = raw.Select(kv => new SignalSeries(kv.Key, kv.Value.Unit, kv.Value.Times.ToArray(), kv.Value.Values.ToArray())).ToArray();

        return new SessionData(id, series);
    }

    public async Task<IEnumerable<SignalInfo>> ListSignals()
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT DISTINCT signal, unit FROM car_data ORDER BY signal", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var signal = new List<SignalInfo>();
        while (await reader.ReadAsync())
        {
            signal.Add(new SignalInfo(reader.GetString(0), reader.GetString(1)));
        }

        return signal;
    }

    public async Task<int> DetectSessions()
    {
        await detectLock.WaitAsync();
        try
        {
            var now = DateTime.UtcNow;
            var since = checkedUntil.Count == 0 ? now.AddHours(-24) : now.AddMinutes(-15);
            var devices = new HashSet<string>(await DevicesWithDataSince(since));
            foreach (var (device, until) in checkedUntil)
            {
                if (until < now - SessionGap)
                    devices.Add(device);
            }

            var created = 0;
            foreach (var device in devices)
                created += await DetectSessionsFor(device, now);
            return created;
        }
        finally
        {
            detectLock.Release();
        }
    }

    private async Task<List<string>> DevicesWithDataSince(DateTime since)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT DISTINCT device FROM car_data WHERE time > @since", conn);
        cmd.Parameters.AddWithValue("since", since);
        var devices = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            devices.Add(reader.GetString(0));
        return devices;
    }

    private async Task<int> DetectSessionsFor(string device, DateTime now)
    {
        if (!checkedUntil.TryGetValue(device, out var from))
            from = await DefaultDetectionStart(device, now);

        var runs = await FindRuns(device, from);

        var created = 0;
        foreach (var run in runs)
        {
            if (run.End > now - SessionGap)
                break;

            if (await MovedAtLeast(device, run.Start, run.End, MinSessionMoveM) && !await SessionOverlaps(device, run.Start, run.End))
            {
                var name = $"{run.Start.ToLocalTime():yyyy-MM-dd HH:mm} ({device})";
                await CreateSession(new CreateSessionRequest(name, null, device, run.Start, run.End, null));
                created++;
            }

            checkedUntil[device] = run.End;
        }

        if (!checkedUntil.ContainsKey(device))
            checkedUntil[device] = from;

        return created;
    }

    private async Task<List<(DateTime Start, DateTime End)>> FindRuns(string device, DateTime from)
    {
        var runs = new List<(DateTime Start, DateTime End)>();
        await using (var conn = await db.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(
            "SELECT min(time), max(time), min(boot_id) FROM car_data " +
            "WHERE device = @device AND time > @from " +
            "GROUP BY time_bucket('10 seconds', time) ORDER BY 1", conn))
        {
            cmd.Parameters.AddWithValue("device", device);
            cmd.Parameters.AddWithValue("from", from);
            await using var reader = await cmd.ExecuteReaderAsync();

            DateTime? runStart = null;
            var runEnd = DateTime.MinValue;
            long runBoot = 0;
            while (await reader.ReadAsync())
            {
                var bucketStart = reader.GetDateTime(0);
                var bucketEnd = reader.GetDateTime(1);
                var boot = reader.GetInt64(2);

                if (runStart is null)
                {
                    runStart = bucketStart;
                }
                else if (bucketStart - runEnd > SessionGap || boot != runBoot)
                {
                    runs.Add((runStart.Value, runEnd));
                    runStart = bucketStart;
                }
                runEnd = bucketEnd;
                runBoot = boot;
            }

            if (runStart is not null)
                runs.Add((runStart.Value, runEnd));
        }

        return runs;
    }

    private async Task<DateTime> DefaultDetectionStart(string device, DateTime now)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT max(timeEnd) FROM sessions WHERE device = @device", conn);
        cmd.Parameters.AddWithValue("device", device);
        var lastEnd = await cmd.ExecuteScalarAsync();
        var floor = now.AddHours(-24);
        return lastEnd is DateTime end && end > floor ? end : floor;
    }

    private async Task<bool> MovedAtLeast(string device, DateTime start, DateTime end, double metres) =>
        await MovedDistance(device, start, end, metres) >= metres;

    private async Task<double> MovedDistance(string device, DateTime start, DateTime end, double stopAt = double.MaxValue)
    {
        var window = new SessionDto(Guid.Empty, "", null, device, start, end, null);
        var fixes = await LoadGpsFixes(window);
        double moved = 0;
        for (int i = 1; i < fixes.Count; i++)
        {
            var dt = (fixes[i].Time - fixes[i - 1].Time).TotalSeconds;
            if (dt <= 0 || dt > 5)
                continue;

            var step = DistanceM(fixes[i - 1].Lat, fixes[i - 1].Lon, fixes[i].Lat, fixes[i].Lon);
            if (step / dt < MovingSpeedMs)
                continue;

            moved += step;
            if (moved >= stopAt)
                return moved;
        }
        return moved;
    }

    public async Task<List<UnassignedRun>> ListUnassigned()
    {
        var now = DateTime.UtcNow;
        var since = DateTime.UnixEpoch;
        var result = new List<UnassignedRun>();
        foreach (var device in await DevicesWithDataSince(since))
        {
            foreach (var run in await FindRuns(device, since))
            {
                if (run.End > now - SessionGap || await SessionOverlaps(device, run.Start, run.End))
                    continue;
                result.Add(new UnassignedRun(device, run.Start, run.End, await MovedDistance(device, run.Start, run.End)));
            }
        }
        return result.OrderByDescending(r => r.TimeStart).ToList();
    }

    public async Task<int> DeleteDataRange(string device, DateTime from, DateTime to)
    {
        if (await SessionOverlaps(device, from.ToUniversalTime(), to.ToUniversalTime()))
            return -1;

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var limit = new NpgsqlCommand("SET LOCAL timescaledb.max_tuples_decompressed_per_dml_transaction = 0", conn, tx))
        {
            await limit.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand("DELETE FROM car_data WHERE device = @device AND time >= @from AND time <= @to", conn, tx);
        cmd.Parameters.AddWithValue("device", device);
        cmd.Parameters.AddWithValue("from", from.ToUniversalTime());
        cmd.Parameters.AddWithValue("to", to.ToUniversalTime());
        var deleted = await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return deleted;
    }

    private async Task<bool> SessionOverlaps(string device, DateTime start, DateTime end)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM sessions WHERE device = @device AND timeStart < @end AND timeEnd > @start)", conn);
        cmd.Parameters.AddWithValue("device", device);
        cmd.Parameters.AddWithValue("start", start);
        cmd.Parameters.AddWithValue("end", end);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<SignalSeries[]> LiveRecent(string device, int seconds)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT signal, unit, time, value FROM car_data " +
            "WHERE device = @device AND time > (SELECT max(time) FROM car_data WHERE device = @device AND time > now() - interval '10 minutes') - make_interval(secs => @seconds) " +
            "ORDER BY time", conn);
        cmd.Parameters.AddWithValue("device", device);
        cmd.Parameters.AddWithValue("seconds", (double)seconds);

        var series = new Dictionary<string, (string Unit, List<double> Times, List<double> Values)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var signal = reader.GetString(0);
            if (!series.TryGetValue(signal, out var s))
            {
                s = (reader.IsDBNull(1) ? "" : reader.GetString(1), new List<double>(), new List<double>());
                series[signal] = s;
            }
            s.Times.Add(new DateTimeOffset(reader.GetDateTime(2)).ToUnixTimeMilliseconds());
            s.Values.Add(reader.GetDouble(3));
        }

        return series.Select(kv => new SignalSeries(kv.Key, kv.Value.Unit, kv.Value.Times.ToArray(), kv.Value.Values.ToArray())).ToArray();
    }

    public async Task<LiveStatusDto> LiveStatus()
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT device, time, now() - time <= interval '3 seconds' FROM car_data WHERE time > now() - interval '1 minute' ORDER BY time DESC LIMIT 1", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return new LiveStatusDto(false, null, null);

        return new LiveStatusDto(reader.GetBoolean(2), reader.GetDateTime(1), reader.GetString(0));
    }

    public async Task<Guid> CreateTrack(CreateTrackRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO tracks (venue, name, leftEdge,rightEdge, slalom, centerLine) VALUES (@venue, @name,@left,@right, @slalom, @centerLine) RETURNING trackID", conn);
        cmd.Parameters.AddWithValue("venue", req.Venue);
        cmd.Parameters.AddWithValue("name", req.Name);
        cmd.Parameters.AddWithValue("left", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.Left));
        cmd.Parameters.AddWithValue("right", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.Right));
        cmd.Parameters.AddWithValue("slalom", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.Slalom));
        cmd.Parameters.AddWithValue("centerLine", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.centerLine ?? []));

        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<TrackDto?> GetTrack(Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT trackID,venue,name,leftEdge,rightEdge,slalom,centerline FROM tracks WHERE trackID = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new TrackDto(reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        JsonSerializer.Deserialize<TrackPoint[]>(reader.GetString(3))!,
        JsonSerializer.Deserialize<TrackPoint[]>(reader.GetString(4))!,
        JsonSerializer.Deserialize<TrackPoint[]>(reader.GetString(5))!,
        reader.IsDBNull(6) ? [] : JsonSerializer.Deserialize<TrackPoint[]>(reader.GetString(6))!);
    }

    public async Task<bool> DeleteTrack(Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var unlink = new NpgsqlCommand("UPDATE sessions SET trackID = NULL WHERE trackID = @id", conn, tx))
        {
            unlink.Parameters.AddWithValue("id", id);
            await unlink.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand("DELETE FROM tracks WHERE trackID = @id", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        var deleted = await cmd.ExecuteNonQueryAsync() > 0;

        await tx.CommitAsync();
        return deleted;
    }

    public async Task<IEnumerable<VenueDto>> ListVenues()
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT venue, COUNT(*)::int FROM tracks GROUP BY venue ORDER BY venue", conn);
        await using var reader = await cmd.ExecuteReaderAsync();

        var venues = new List<VenueDto>();
        while (await reader.ReadAsync())
        {
            venues.Add(new VenueDto(reader.GetString(0), reader.GetInt32(1)));
        }
        return venues;
    }

    public async Task<IEnumerable<TrackSummary>> ListTracks(string venue)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT trackID, name, createdAt FROM tracks WHERE venue = @venue ORDER BY createdAt DESC", conn);
        cmd.Parameters.AddWithValue("venue", venue);
        await using var reader = await cmd.ExecuteReaderAsync();
  

        var tracks = new List<TrackSummary>();
        while(await reader.ReadAsync())
        {
            tracks.Add(new TrackSummary(reader.GetGuid(0), reader.GetString(1), reader.GetDateTime(2)));
        }
        return tracks;
    }

    public async Task<bool> DeleteData(Guid sessionId, DateTime from, DateTime to)
    {
        var session = await GetSession(sessionId);
        if (session is null)
            return false;

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM car_data WHERE device = @device AND time >= @from AND time <= @to", conn);
        cmd.Parameters.AddWithValue("device", session.Device);
        cmd.Parameters.AddWithValue("from", from.ToUniversalTime());
        cmd.Parameters.AddWithValue("to", to.ToUniversalTime());

        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<Guid> CreateSession(CreateSessionRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO sessions (sName, dName, device, timeStart, timeEnd, trackID) VALUES (@sName, @dName, @device, @timeStart, @timeEnd, @trackID) RETURNING sessionID", conn);
        cmd.Parameters.AddWithValue("sName", req.SName);
        cmd.Parameters.AddWithValue("dName", NpgsqlTypes.NpgsqlDbType.Text, (object?)req.DName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("device", req.Device);
        cmd.Parameters.AddWithValue("timeStart", req.TimeStart.ToUniversalTime());
        cmd.Parameters.AddWithValue("timeEnd", req.TimeEnd.ToUniversalTime());
        cmd.Parameters.AddWithValue("trackID", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)req.TrackID ?? DBNull.Value);

        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    public async  Task<byte[]?> ExportCsv(Guid id, string[]? channels, DateTime? from, DateTime? to)
    {
        var session = await GetSession(id);
        if (session is null)
        {
            return null;
        }

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand();
        cmd.Connection = conn;
        cmd.CommandText = "SELECT time, signal, value, unit FROM car_data WHERE device = @device AND time >= @from AND time <= @to"
            + (channels is { Length: > 0 } ? " AND signal = ANY(@channels)" : "")
            + " ORDER BY time, signal";
        cmd.Parameters.AddWithValue("device", session.Device);
        cmd.Parameters.AddWithValue("from", from?.ToUniversalTime() ?? session.TimeStart);
        cmd.Parameters.AddWithValue("to", to?.ToUniversalTime() ?? session.TimeEnd);
        if (channels is { Length: > 0 })
        {
            cmd.Parameters.AddWithValue("channels", channels);
        }

        await using var reader = await cmd.ExecuteReaderAsync();

        var csv = new StringBuilder();
        csv.AppendLine("time,signal,value,unit");
        while(await reader.ReadAsync())
        {
            csv.Append(reader.GetDateTime(0).ToString("o",CultureInfo.InvariantCulture)).Append(",") 
            .Append(reader.GetString(1)). Append(",")
            .Append(reader.GetDouble(2).ToString(CultureInfo.InvariantCulture)).Append(",")
            .AppendLine(reader.IsDBNull(3) ? "": reader.GetString(3));
        }

        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    public async Task<IEnumerable<LapDto>?> ListLaps(Guid id)
    {
        var session = await GetSession(id);
        if (session is null)
        {
            return null;
        }

        var car_gps = await LoadGpsFixes(session);
        var track = session.TrackID is null ? null : await GetTrack(session.TrackID.Value);


        if (track != null && track.Left.Length > 0 && track.Right.Length > 0)
        {
           return DetectLapsWithLines(car_gps, (track.Left[0], track.Right[0]), (track.Left[^1], track.Right[^1]));
        }
        else
        {
            return DetectLapsAuto(car_gps);
        }
    }

    public async Task<bool> UpdateTrack(Guid id, CreateTrackRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE tracks SET venue = @venue, name = @name, leftEdge = @left, rightEdge = @right, slalom = @slalom, centerLine = @centerLine WHERE trackID = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("venue", req.Venue);
        cmd.Parameters.AddWithValue("name", req.Name);
        cmd.Parameters.AddWithValue("left", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.Left));
        cmd.Parameters.AddWithValue("right", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.Right));
        cmd.Parameters.AddWithValue("slalom", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.Slalom));
        cmd.Parameters.AddWithValue("centerLine", NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(req.centerLine ?? []));

        return await cmd.ExecuteNonQueryAsync() > 0;
    }


    public async Task<CreateTrackRequest?> GenerateTrack(Guid sessionId, double widthM, double carWidthM, int[]? laps)
    {
        var session = await GetSession(sessionId);
        if (session is null)
        {
            return null;
        }

        var car_gps = await LoadGpsFixes(session);
        if (car_gps.Count == 0)
        {
            return null;
        }

        var detectedLaps = DetectLapsAuto(car_gps);
        var selectedLaps = laps is { Length: > 0 }
            ? detectedLaps.Where(l => laps.Contains(l.Number)).ToList()
            : detectedLaps;

        if (selectedLaps.Count < 2)
        {
            return null;
        }

        var origin = car_gps[0];
        var lapXYs = new List<List<(double x, double y)>>();
        var lapLengths = new List<double>();

        foreach (var lap in selectedLaps)
        {
            var slice = car_gps.Where(f => f.Time >= lap.TimeStart && f.Time <= lap.TimeEnd).ToList();
            if (slice.Count < 2)
            {
                continue;
            }

            var xy = XYconvert(slice, origin);
            lapXYs.Add(xy);
            lapLengths.Add(PathLength(xy));
        }

        if (lapXYs.Count < 2)
        {
            return null;
        }

        var sortedLengths = lapLengths.OrderBy(l => l).ToList();
        int n = (int)Math.Round(sortedLengths[sortedLengths.Count / 2]) + 1;

        var resampledXYList = new List<List<(double x, double y)>>();
        foreach (var xy in lapXYs)
        {
            resampledXYList.Add(resampling(xy, n));
        }

        var center = MedianLine(resampledXYList, n);
        for (int iteration = 0; iteration < 4; iteration++)
        {
            var offsets = resampledXYList.Select(lap => MeanOffset(center, lap)).ToList();
            var meanX = offsets.Average(o => o.x);
            var meanY = offsets.Average(o => o.y);

            for (int i = 0; i < resampledXYList.Count; i++)
            {
                var dx = offsets[i].x - meanX;
                var dy = offsets[i].y - meanY;
                resampledXYList[i] = resampledXYList[i].Select(p => (p.x + dx, p.y + dy)).ToList();
            }

            center = MedianLine(resampledXYList, n);
        }

        var smooth = SmoothClosed(center, 3);
        var cornerOffsetedSmooth = cornerOffset(smooth, widthM, carWidthM);
        var (left, right) = Edges(cornerOffsetedSmooth, widthM / 2);

        return new CreateTrackRequest("", "",
            ToTrackPoints(left, origin, "left"),
            ToTrackPoints(right, origin, "right"),
            [],
            ToTrackPoints(cornerOffsetedSmooth, origin, "center"));
    }
    private List<(double x, double y)>? cornerOffset(List<(double x, double y)> track, double width, double carWidth) {
        if(track == null || track.Count == 0)
        {
            return null;
        }
        var trackd = CenterRunning(track);
        var turn = TurnRate(track, trackd) ?? new double[track.Count];
        var closed = IsClosed(track);
        int Wrap(int i) => WrapIndex(i, track.Count, closed);
        var shiftedTrack = new List<(double x, double y)>();
        double[] shift = new double[track.Count];
        for (int i = 0; i < track.Count; i++)
        {
            shift[i] = -Math.Clamp(turn[i] * 15, -1, 1) * (width / 2 - carWidth / 2);
        }

        for (int pass = 0; pass < 2; pass++)
        {
            var smoothed = new double[track.Count];
            for (int i = 0; i < track.Count; i++)
            {
                double sum = 0;
                int count = 0;
                for (int j = i - 7; j <= i + 7; j++)
                {
                    if (!closed && (j < 0 || j >= track.Count))
                        continue;
                    sum += shift[Wrap(j)];
                    count++;
                }
                smoothed[i] = sum / count;
            }
            shift = smoothed;
        }
        for (int i = 0; i < track.Count; i++)
        {
            var p = track[Wrap(i - 1)];
            var q = track[Wrap(i + 1)];
            var dx = q.x - p.x;
            var dy = q.y - p.y;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len == 0) len = 1;
            var nx = -dy / len;
            var ny = dx / len;
            shiftedTrack.Add((track[i].x + nx * shift[i], track[i].y + ny * shift[i]));
        }
        if (closed)
        {
            shiftedTrack[^1] = shiftedTrack[0];
        }
        return shiftedTrack;
    }

    private static bool IsClosed(List<(double x, double y)> track) =>
        track.Count > 2 && Math.Sqrt(Math.Pow(track[0].x - track[^1].x, 2) + Math.Pow(track[0].y - track[^1].y, 2)) < 0.5;

    private static int WrapIndex(int i, int count, bool closed)
    {
        if (!closed)
            return Math.Clamp(i, 0, count - 1);
        int m = count - 1;
        return ((i % m) + m) % m;
    }

    private double[]? TurnRate(List<(double x, double y)> track, double[]? trackd)
    {
        if (track == null || track.Count == 0)
        {
            return null;
        }
        trackd ??= CenterRunning(track);
        var closed = IsClosed(track);
        int m = track.Count - 1;
        var turn = new double[track.Count];
        for (int k = 0; k < track.Count; k++)
        {
            int a, b, a2, b2;
            double ds;
            if (closed)
            {
                a = WrapIndex(k - 5, track.Count, true);
                b = WrapIndex(k + 5, track.Count, true);
                a2 = WrapIndex(k - 4, track.Count, true);
                b2 = WrapIndex(k + 4, track.Count, true);
                ds = b >= a ? trackd[b] - trackd[a] : trackd[m] - trackd[a] + trackd[b];
            }
            else
            {
                a = Math.Max(0, k - 5);
                b = Math.Min(track.Count - 1, k + 5);
                a2 = Math.Min(a + 1, track.Count - 1);
                b2 = Math.Max(b - 1, 0);
                ds = trackd[b] - trackd[a];
            }
            var h1 = Math.Atan2(track[a2].y - track[a].y, track[a2].x - track[a].x);
            var h2 = Math.Atan2(track[b].y - track[b2].y, track[b].x - track[b2].x);
            var dh = Math.Atan2(Math.Sin(h2 - h1), Math.Cos(h2 - h1));
            turn[k] = ds > 0 ? dh / ds : 0;
        }
        return turn;
    }
    public async Task<TrackCornersDto?> DetectCorners(Guid trackId)
    {
        var track = await GetTrack(trackId);
        if (track is null)
        {
            return null;
        }
        if (track.centerLine.Length < 20)
        {
            return new TrackCornersDto(trackId, 0, []);
        }

        var origin = new GpsFix(default, track.centerLine[0].Lat, track.centerLine[0].Lon);
        var line = XYconvert(track.centerLine.Select(p => new GpsFix(default, p.Lat, p.Lon)).ToList(), origin);
        var running = CenterRunning(line);
        var turn = TurnRate(line, running) ?? [];
        if(turn.Length < 2)
        {
            return null;
        }
        var turns = new List<RawTurn>();

        const double threshold = 1.0 / 40;
        for (int i = 0; i < turn.Length; i++)
        {
            if (Math.Abs(turn[i]) <= threshold)
            {
                continue;
            }

            int direction = Math.Sign(turn[i]);
            int apex = i;
            double angle = 0;
            int k = i;
            while (k < turn.Length && Math.Abs(turn[k]) > threshold && Math.Sign(turn[k]) == direction)
            {
                if (Math.Abs(turn[k]) > Math.Abs(turn[apex]))
                {
                    apex = k;
                }
                if (k > 0)
                {
                    angle += Math.Abs(turn[k]) * (running[k] - running[k - 1]);
                }
                k++;
            }

            turns.Add(new RawTurn(i, k - 1, apex, direction, angle));
            i = k - 1;
        }
        var merged = new List<RawTurn>();
        if (turns.Count > 0)
        {
            merged.Add(turns[0]);
        }
        for (int i = 1; i < turns.Count; i++)
        {
            var prev = merged[^1];
            var t = turns[i];
            if (running[prev.End] > running[t.Start] - 10 && prev.Direction == t.Direction)
            {
                var apex = Math.Abs(turn[prev.Apex]) > Math.Abs(turn[t.Apex]) ? prev.Apex : t.Apex;
                merged[^1] = new RawTurn(prev.Start, t.End, apex, prev.Direction, prev.AngleRad + t.AngleRad);
            }
            else
            {
                merged.Add(t);
            }
        }

        var grouped = SlalomDetection(merged, running);
        var finalCornerList = new List<Section>();
        foreach( var corner in grouped)
        {
            if(corner.AngleRad >= 15 * Math.PI / 180 || corner.Gates > 1)
            {
                finalCornerList.Add(corner);
            }
        }

        const double zoneCap = 40;
        var length = running[^1];
        var entry = new double[finalCornerList.Count];
        var exit = new double[finalCornerList.Count];

        for (int i = 0; i < finalCornerList.Count; i++)
        {
            var start = running[finalCornerList[i].Start];
            var end = running[finalCornerList[i].End];

            var back = zoneCap;
            if (i > 0)
            {
                var prevEnd = running[finalCornerList[i - 1].End];
                back = Math.Min(zoneCap, (start - prevEnd) / 2);
            }
            entry[i] = Math.Max(0, start - back);

            var forward = zoneCap;
            if (i < finalCornerList.Count - 1)
            {
                var nextStart = running[finalCornerList[i + 1].Start];
                forward = Math.Min(zoneCap, (nextStart - end) / 2);
            }
            exit[i] = Math.Min(length, end + forward);
        }
        var corners = new CornerDto[finalCornerList.Count];
        for (int i = 0; i < finalCornerList.Count; i++)
        {
            var s = finalCornerList[i];
            var labelIndex = s.Apex ?? (s.Start + s.End) / 2;
            var label = LatLonConvert([line[labelIndex]], origin)[0];

            corners[i] = new CornerDto(
                i + 1,
                s.Gates,
                s.Direction,
                entry[i],
                running[s.Start],
                s.Apex is int a ? running[a] : null,
                running[s.End],
                exit[i],
                s.AngleRad * 180 / Math.PI,
                s.Apex is int r ? 1 / Math.Abs(turn[r]) : null,
                label.lat,
                label.lon);
        }

        return new TrackCornersDto(trackId, running[^1], corners);
    }

    private const int SlalomMinGates = 3;
    private const double SlalomMinSpacingM = 6;
    private const double SlalomMaxSpacingM = 17;
    private const double SlalomMaxGateAngleRad = 40 * Math.PI / 180;

    private static List<Section> SlalomDetection(List<RawTurn> corners, double[] running)
    {
        var sections = new List<Section>();
        int i = 0;
        while (i < corners.Count)
        {
            int j = i;
            while (j + 1 < corners.Count && IsSlalomPair(corners[j], corners[j + 1], running))
            {
                j++;
            }

            int gates = j - i + 1;
            if (gates >= SlalomMinGates)
            {
                double angle = 0;
                for (int g = i; g <= j; g++)
                {
                    angle += corners[g].AngleRad;
                }
                sections.Add(new Section(corners[i].Start, corners[j].End, null, 0, angle, gates));
                i = j + 1;
            }
            else
            {
                var c = corners[i];
                sections.Add(new Section(c.Start, c.End, c.Apex, c.Direction, c.AngleRad, 1));
                i++;
            }
        }
        return sections;
    }

    private static bool IsSlalomPair(RawTurn a, RawTurn b, double[] running)
    {
        var spacing = running[b.Apex] - running[a.Apex];
        return b.Direction == -a.Direction
            && spacing >= SlalomMinSpacingM
            && spacing <= SlalomMaxSpacingM
            && a.AngleRad < SlalomMaxGateAngleRad
            && b.AngleRad < SlalomMaxGateAngleRad;
    }

    public async Task<List<LapOffsetDto>?> TrackOffsets(Guid sessionID)
    {
        var session = await GetSession(sessionID);
        if (session is null)
        {
            return null;
        }
        if (session.TrackID is null)
        {
            return null;
        }
        var track = await GetTrack(session.TrackID.Value);
        if (track is null || track.centerLine.Length == 0)
        {
            return null;
        }
        var car_gps = await LoadGpsFixes(session);
        if (car_gps.Count == 0 || track == null)
        {
            return null;
        }
        
        var detectedLaps = DetectLapsWithLines(car_gps, (track.Left[0], track.Right[0]), (track.Left[^1], track.Right[^1]));
        var origin = car_gps[0];
        var centerXY = XYconvert(track.centerLine.Select(p => new GpsFix(default, p.Lat, p.Lon)).ToList(), origin);
        var offsets = new List<LapOffsetDto>();
        foreach (var lap in detectedLaps)
        {
            var slice = car_gps.Where(f => f.Time >= lap.TimeStart && f.Time <= lap.TimeEnd).ToList();
            if (slice.Count < 2)
            {
                continue;
            }

            var xy = XYconvert(slice, origin);
            var (dx, dy) = findOffset(xy, centerXY);
            var dLat = dy / 111320.0;
            var dLon = dx / (111320.0 * Math.Cos(origin.Lat * Math.PI / 180.0));
            offsets.Add(new LapOffsetDto(lap.Number, lap.TimeStart, lap.TimeEnd, dLat, dLon));
        }

        return offsets;
    }


    public async Task<CompareResult?> Compare(CompareRequest req)
    {
        if (req.Laps is not { Length: >= 2 } || req.ReferenceIndex < 0 || req.ReferenceIndex >= req.Laps.Length || req.StepM <= 0)
        {
            return null;
        }

        var sessions = new Dictionary<Guid, SessionDto>();
        foreach (var id in req.Laps.Select(l => l.SessionId).Distinct())
        {
            var session = await GetSession(id);
            if (session?.TrackID is null)
            {
                return null;
            }
            sessions[id] = session;
        }

        var trackIds = sessions.Values.Select(s => s.TrackID!.Value).Distinct().ToList();
        if (trackIds.Count != 1)
        {
            return null;
        }

        var track = await GetTrack(trackIds[0]);
        if (track is null || track.centerLine.Length < 2 || track.Left.Length == 0 || track.Right.Length == 0)
        {
            return null;
        }

        var origin = new GpsFix(default, track.centerLine[0].Lat, track.centerLine[0].Lon);
        var centerXY = XYconvert(track.centerLine.Select(p => new GpsFix(default, p.Lat, p.Lon)).ToList(), origin);
        var running = CenterRunning(centerXY);
        var count = (int)Math.Floor(running[^1] / req.StepM) + 1;
        var grid = Enumerable.Range(0, count).Select(i => i * req.StepM).ToArray();

        var fixesBySession = new Dictionary<Guid, List<GpsFix>>();
        var lapsBySession = new Dictionary<Guid, List<LapDto>>();
        foreach (var (id, session) in sessions)
        {
            var fixes = await LoadGpsFixes(session);
            fixesBySession[id] = fixes;
            lapsBySession[id] = DetectLapsWithLines(fixes, (track.Left[0], track.Right[0]), (track.Left[^1], track.Right[^1]));
        }

        var results = new List<CompareLap>();
        foreach (var lapRef in req.Laps)
        {
            var session = sessions[lapRef.SessionId];
            var lap = lapsBySession[lapRef.SessionId].FirstOrDefault(l => l.Number == lapRef.LapNumber);
            if (lap is null)
            {
                return null;
            }

            var slice = fixesBySession[lapRef.SessionId].Where(f => f.Time >= lap.TimeStart && f.Time <= lap.TimeEnd).ToList();
            if (slice.Count < 2)
            {
                return null;
            }

            var xy = XYconvert(slice, origin);
            var shifted = applyOffset(xy, findOffset(xy, centerXY));
            var distances = LapDistance(shifted, centerXY, running);
            var fixTimes = slice.Select(f => (f.Time - lap.TimeStart).TotalSeconds).ToArray();
            var timeS = Interp(distances, fixTimes, grid);

            var channels = new List<CompareChannel>();
            if (req.Channels is { Length: > 0 })
            {
                var data = await GetData(session.SessionID, req.Channels, lap.TimeStart, lap.TimeEnd);
                foreach (var series in data?.Signals ?? [])
                {
                    if (series.Values.Length == 0)
                    {
                        continue;
                    }
                    var sampleTimes = series.TimesMs.Select(ms => ms / 1000).ToArray();
                    var sampleDistances = Interp(fixTimes, distances, sampleTimes);
                    channels.Add(new CompareChannel(series.Signal, series.Unit, Interp(sampleDistances, series.Values, grid)));
                }
            }

            var path = LatLonConvert(shifted, origin).Select(p => new TrackPoint(p.lat, p.lon, "path")).ToArray();
            results.Add(new CompareLap(session.SessionID, lap.Number, $"{session.SName}, Lap {lap.Number}", lap.LapTimeMs, timeS, [], channels.ToArray(), path));
        }

        var reference = results[req.ReferenceIndex].TimeS;
        for (int i = 0; i < results.Count; i++)
        {
            var lapTimes = results[i].TimeS;
            var delta = new double[grid.Length];
            for (int k = 0; k < grid.Length; k++)
            {
                delta[k] = lapTimes[k] - reference[k];
            }
            results[i] = results[i] with { DeltaS = delta };
        }

        return new CompareResult(track.Id, grid, results.ToArray());
    }

    private static (double x, double y) findOffset(List<(double x, double y)> lap, List<(double x, double y)> track)
    {
        (double x, double y) total = (0.0, 0.0);
        var adjustedLap = lap;

        for (int i = 0; i < 4; i++)
        {
            double sumX = 0, sumY = 0;
            foreach (var p in adjustedLap)
            {
                var closestPoint = track[0];
                var closest = double.MaxValue;
                foreach (var t in track)
                {
                    var dx = t.x - p.x;
                    var dy = t.y - p.y;
                    var d = dx * dx + dy * dy;
                    if (d < closest)
                    {
                        closest = d;
                        closestPoint = t;
                    }
                }
                sumX += closestPoint.x - p.x;
                sumY += closestPoint.y - p.y;
            }

            var offset = (x: sumX / adjustedLap.Count, y: sumY / adjustedLap.Count);
            adjustedLap = applyOffset(adjustedLap, offset);
            total = (total.x + offset.x, total.y + offset.y);
        }
        return total;
    }
    private static List<(double x, double y)> applyOffset(List<(double x, double y)> lap, (double x, double y) offset)
    {
        var adjustedLap = new List<(double x, double y)>();
        foreach (var point in lap)
        {
            adjustedLap.Add(((point.x + offset.x), (point.y + offset.y)));
        }
        return adjustedLap;
    }

    private async Task<List<GpsFix>> LoadGpsFixes(SessionDto session)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
    SELECT time,
           max(value) FILTER (WHERE signal = 'GPS_LAT')  AS lat,
           max(value) FILTER (WHERE signal = 'GPS_LONG') AS lon
    FROM car_data
    WHERE device = @device AND time >= @from AND time <= @to
      AND signal IN ('GPS_LAT', 'GPS_LONG')
    GROUP BY time
    HAVING max(value) FILTER (WHERE signal = 'GPS_LAT') <> 0
       AND max(value) FILTER (WHERE signal = 'GPS_LONG') <> 0
    ORDER BY time", conn);
        cmd.Parameters.AddWithValue("device", session.Device);
        cmd.Parameters.AddWithValue("from", session.TimeStart);
        cmd.Parameters.AddWithValue("to", session.TimeEnd);

        await using var reader = await cmd.ExecuteReaderAsync();
        var gps = new List<GpsFix>();

        while (await reader.ReadAsync())
        {
            var fix = new GpsFix(reader.GetDateTime(0), reader.GetDouble(1), reader.GetDouble(2));
            if (gps.Count == 0 || gps[^1].Lat != fix.Lat || gps[^1].Lon != fix.Lon)
                gps.Add(fix);
        }
        return gps;
    }
    private static List<LapDto> DetectLapsWithLines(List<GpsFix> fixes, (TrackPoint P, TrackPoint Q) start, (TrackPoint P, TrackPoint Q) finish)
    {

        var startLine = Extend(start, 6);
        var finishLine = Extend(finish, 6);
        var isCircuit = DistanceM(start.P.Lat, start.P.Lon, finish.P.Lat, finish.P.Lon) < 10;
        const double minLaptimeMs = 5000;

        var laps = new List<LapDto>();
        DateTime? startTime = null;
        int? forward = null;

        for (var i = 1; i < fixes.Count; i++)
        {
            var a = fixes[i - 1];
            var b = fixes[i];
            var speed = DistanceM(a.Lat, a.Lon, b.Lat, b.Lon) / (b.Time - a.Time).TotalSeconds;
            if (speed < 3)
                continue;

            if (startTime is not null && Crosses(a, b, finishLine, out var tE) && Direction(finishLine,a,b) == forward)
            {
                var finishTime = a.Time + (b.Time - a.Time) * tE;
                if ((finishTime - startTime.Value).TotalMilliseconds < minLaptimeMs)
                {
                    continue;
                }
                else
                {
                    laps.Add(new LapDto(laps.Count, startTime.Value, finishTime, (finishTime - startTime.Value).TotalMilliseconds));
                    startTime = isCircuit ? finishTime : null;
                    continue;
                }
            }

            if (startTime is null && Crosses(a, b, startLine, out var tS))
            {
                var dir = Direction(startLine, a, b);
                forward ??= dir;
                if(dir == forward)
                {
                    startTime = a.Time + (b.Time - a.Time) * tS;
                }
            }
               
        }

        return laps;
    }

    private static (TrackPoint P, TrackPoint Q) Extend((TrackPoint P, TrackPoint Q) line, double metres)
    {
        var length = DistanceM(line.P.Lat, line.P.Lon, line.Q.Lat, line.Q.Lon);
        var k = metres / length;
        var dLat = line.Q.Lat - line.P.Lat;
        var dLon = line.Q.Lon - line.P.Lon;
        return (line.P with { Lat = line.P.Lat - dLat * k, Lon = line.P.Lon - dLon * k },
                line.Q with { Lat = line.Q.Lat + dLat * k, Lon = line.Q.Lon + dLon * k });
    }
    private static double DistanceM(double lat1, double lon1, double lat2, double lon2)
    {
        var dLat = (lat2 - lat1) * 111320.0;
        var dLon = (lon2 - lon1) * 111320.0 * Math.Cos(lat1 * Math.PI / 180);
        return Math.Sqrt(dLat * dLat + dLon * dLon);
    }

    private static bool Crosses(GpsFix a, GpsFix b, (TrackPoint P, TrackPoint Q) line, out double t)
    {
        var d = (a.Lon - b.Lon) * (line.P.Lat - line.Q.Lat) - (line.P.Lon - line.Q.Lon) * (a.Lat - b.Lat);
        t = 0;
        if( d == 0)
        {
            return false;
        }
        t = ((a.Lon - line.P.Lon) * (line.P.Lat - line.Q.Lat) - (a.Lat - line.P.Lat) * (line.P.Lon - line.Q.Lon)) / d;
        var u = ((a.Lon - line.P.Lon) * (a.Lat - b.Lat) - (a.Lat - line.P.Lat) * (a.Lon - b.Lon)) / d;
        return t >= 0 && t <= 1 && u >= 0 && u <= 1;
    }
    private static int Direction((TrackPoint P, TrackPoint Q) line, GpsFix a, GpsFix b) =>
        Math.Sign((line.Q.Lon - line.P.Lon) * (b.Lat - a.Lat) - (line.Q.Lat - line.P.Lat) * (b.Lon - a.Lon));


    private static List<LapDto> DetectLapsAuto(List<GpsFix> fixes)
    {
        var moving = new List<GpsFix>();
        for (int k = 1; k < fixes.Count; k++)
        {
            var dt = (fixes[k].Time - fixes[k - 1].Time).TotalSeconds;
            if (dt > 0 && DistanceM(fixes[k - 1].Lat, fixes[k - 1].Lon, fixes[k].Lat, fixes[k].Lon) / dt >= 3)
                moving.Add(fixes[k]);
        }
        fixes = moving;

        var filteredList = new List<(GpsFix Fix, int Hits)>();
        int greatest = 0;
        for ( int i = 0; i < fixes.Count; i = i+10)
        {
            int count = 0;
            GpsFix? lastPoint = null;
            for(int j = i+1; j < fixes.Count; j++)
            {

                if (DistanceM(fixes[j].Lat, fixes[j].Lon, fixes[i].Lat, fixes[i].Lon)< 7){
                    if( lastPoint == null)
                    {
                        count++;
                        lastPoint = fixes[j];
                    }
                    else
                        continue;                  
                }
                else
                {
                    lastPoint = null;
                }
            }
                filteredList.Add((fixes[i], count));
                if(count > greatest)
                {
                    greatest = count;
                }
        }
        if (greatest < 2)
            return new List<LapDto>();

        int start = filteredList.FindIndex(c => c.Hits == greatest);
        var gate = MakeGate(fixes, filteredList[start].Fix, 10);

        var laps = DetectLapsWithLines(fixes, gate, gate);
        for (int k = 0; k < laps.Count; k++)
            laps[k] = laps[k] with { Number = k };

        return laps;
    }

    private static (TrackPoint P, TrackPoint Q) MakeGate(List<GpsFix> fixes, GpsFix point, double widthM)
    {
        var idx = fixes.IndexOf(point);
        var before = fixes[Math.Max(idx - 2, 0)];
        var after = fixes[Math.Min(idx + 2, fixes.Count - 1)];

        var metresPerLon = 111320.0 * Math.Cos(point.Lat * Math.PI / 180);
        var north = (after.Lat - before.Lat) * 111320.0;
        var east = (after.Lon - before.Lon) * metresPerLon;
        var length = Math.Sqrt(north * north + east * east);

        var half = widthM / 2;
        var acrossLat = (-east / length * half) / 111320.0;
        var acrossLon = (north / length * half) / metresPerLon;

        return (new TrackPoint(point.Lat - acrossLat, point.Lon - acrossLon, "gate"),
                new TrackPoint(point.Lat + acrossLat, point.Lon + acrossLon, "gate"));
    }

    private static List<(double x, double y)> XYconvert(List<GpsFix> fixes, GpsFix point)
    {
        double north = 111320.0;
        double east = 111320.0 * Math.Cos(point.Lat * Math.PI / 180.0);

        var xyList = new List<(double x, double y)>();
        foreach (var f in fixes)
        {
            xyList.Add(((f.Lon - point.Lon) * east, (f.Lat - point.Lat) * north));
        }
        return xyList;
    }
    private static List<(double lat, double lon)> LatLonConvert(List<(double x, double y)> points, GpsFix origin)
    {
        double north = 111320.0;
        double east = 111320.0 * Math.Cos(origin.Lat * Math.PI / 180.0);

        var latLonList = new List<(double lat, double lon)>();
        foreach (var p in points)
        {
            latLonList.Add((origin.Lat + p.y / north, origin.Lon + p.x / east));
        }
        return latLonList;
    }

    private static List<(double x, double y)> resampling(List<(double x, double y)>xyList, int n)
    {
        if(xyList.Count < 2 || n<2)
        {
            return xyList;
        }

        var running = new double[xyList.Count];
        for (int i = 1; i < xyList.Count; i++)
        {
            var dx = xyList[i].x - xyList[i - 1].x;
            var dy = xyList[i].y - xyList[i - 1].y;
            running[i] = running[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }

        var totalDis = running[^1];
        if (totalDis <= 0)
            return xyList;

        var step = totalDis / (n - 1);
        var list = new List<(double x, double y)>(n);
        int j = 0;

        for (int i = 0; i < n; i++)
        {
            var target = i * step;

            while (j < xyList.Count - 2 && running[j + 1] < target)
                j++;

            var gap = running[j + 1] - running[j];
            var t = gap > 0 ? (target - running[j]) / gap : 0;
            t = Math.Clamp(t, 0, 1);

            var a = xyList[j];
            var b = xyList[j + 1];
            list.Add((a.x + t * (b.x - a.x), a.y + t * (b.y - a.y)));
        }

        return list;
    }

    private static double[] CenterRunning(List<(double x, double y)> center)
    {
        var TrackLenght = new double[center.Count];
        for (int i = 1; i< center.Count; i++)
        {
            (double x, double y) distantFromHome = ((center[i].x - center[i-1].x), (center[i].y - center[i-1].y));
            TrackLenght[i] = TrackLenght[i -1]+ Math.Sqrt(Math.Pow(distantFromHome.x, 2) + Math.Pow(distantFromHome.y, 2));
        }
        return TrackLenght;
    }

    private static double ProjectToCenter((double x, double y) lapPoint, List<(double x, double y)> center, double[] running)
    {
        int k = 0;
        double best = double.MaxValue;
        for(int i = 0; i < center.Count; i++)
        {
            var dx = lapPoint.x - center[i].x;
            var dy = lapPoint.y - center[i].y;
            var d = dx * dx + dy * dy;
            if (d < best)
            {
                best = d;
                k = i;
            }
        }
        double bestDistace = double.MaxValue;
        double result = running[k];

        foreach (var a in new[] { k - 1, k })
        {
            var b = a + 1;
            if(a < 0 || b >= center.Count)
            {
                continue;
            }

            var x = center[b].x - center[a].x;
            var y = center[b].y - center[a].y;
            var length = x * x + y * y;
            if( length <= 0)
            {
                continue;
            }

            var t = ((lapPoint.x - center[a].x) * x + (lapPoint.y - center[a].y) * y) / length;
            t = Math.Clamp(t, 0, 1);

            var px = center[a].x + t * x - lapPoint.x;
            var py = center[a].y + t * y - lapPoint.y;
            var dist = px * px + py * py;

            if (dist < bestDistace)
            {
                bestDistace = dist;
                result = running[a] + t * (running[b] - running[a]);
            }
        }

        return result;
    }

    private static double[] LapDistance(List<(double x, double y)> lap, List<(double x, double y)> center, double[] running)
    {
        double total = running[^1];
        double[] lapDistants = new double[lap.Count];
        for (int i = 0; i < lap.Count; i++)
        {
            var d = ProjectToCenter(lap[i], center, running);

            if (i == 0)
            {
                if (d > total / 2)
                {
                    d -= total;
                }
                d = Math.Max(d, 0);
            }
            else
            {
                var previous = lapDistants[i - 1];
                if (d < previous - total / 2)
                {
                    d += total;
                }
                else if (d > previous + total / 2)
                {
                    d -= total;
                }
                d = Math.Max(d, previous);
            }

            lapDistants[i] = d;
        }

        return lapDistants;
    }

    private static double[] Interp(double[] xs, double[] ys, double[] grid)
    {
        var result = new double[grid.Length];
        int j = 0;

        for (int i = 0; i < grid.Length; i++)
        {
            var g = grid[i];
            if (g <= xs[0])
            {
                result[i] = ys[0];
                continue;
            }
            if (g >= xs[^1])
            {
                result[i] = ys[^1];
                continue;
            }

            while (xs[j + 1] < g)
                j++;

            var gap = xs[j + 1] - xs[j];
            var t = gap > 0 ? (g - xs[j]) / gap : 1;
            result[i] = ys[j] + t * (ys[j + 1] - ys[j]);
        }

        return result;
    }

    private static double PathLength(List<(double x, double y)> xyList)
    {
        double total = 0;
        for (int i = 1; i < xyList.Count; i++)
        {
            var dx = xyList[i].x - xyList[i - 1].x;
            var dy = xyList[i].y - xyList[i - 1].y;
            total += Math.Sqrt(dx * dx + dy * dy);
        }
        return total;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static List<(double x, double y)> MedianLine(List<List<(double x, double y)>> laps, int n)
    {
        var line = new List<(double x, double y)>(n);
        for (int k = 0; k < n; k++)
        {
            line.Add((Median(laps.Select(l => l[k].x)), Median(laps.Select(l => l[k].y))));
        }
        return line;
    }

    private static (double x, double y) MeanOffset(List<(double x, double y)> reference, List<(double x, double y)> lap)
    {
        double sx = 0, sy = 0;
        for (int k = 0; k < reference.Count; k++)
        {
            sx += reference[k].x - lap[k].x;
            sy += reference[k].y - lap[k].y;
        }
        return (sx / reference.Count, sy / reference.Count);
    }

    private static List<(double x, double y)> SmoothClosed(List<(double x, double y)> line, int window)
    {
        int m = line.Count - 1;
        if (m < 2 * window + 1)
        {
            return line;
        }

        var smooth = new List<(double x, double y)>(line.Count);
        for (int k = 0; k < m; k++)
        {
            double sx = 0, sy = 0;
            for (int d = -window; d <= window; d++)
            {
                var p = line[((k + d) % m + m) % m];
                sx += p.x;
                sy += p.y;
            }
            smooth.Add((sx / (2 * window + 1), sy / (2 * window + 1)));
        }
        smooth.Add(smooth[0]);
        return smooth;
    }

    private static (List<(double x, double y)> left, List<(double x, double y)> right) Edges(List<(double x, double y)> line, double half)
    {
        int m = line.Count - 1;
        var left = new List<(double x, double y)>(line.Count);
        var right = new List<(double x, double y)>(line.Count);

        for (int k = 0; k < line.Count; k++)
        {
            var a = line[((k - 1) % m + m) % m];
            var b = line[(k + 1) % m];
            var dx = b.x - a.x;
            var dy = b.y - a.y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length == 0)
            {
                length = 1;
            }

            var nx = -dy / length * half;
            var ny = dx / length * half;
            left.Add((line[k].x + nx, line[k].y + ny));
            right.Add((line[k].x - nx, line[k].y - ny));
        }
        return (left, right);
    }

    private static TrackPoint[] ToTrackPoints(List<(double x, double y)> points, GpsFix origin, string type) =>
        LatLonConvert(points, origin).Select(p => new TrackPoint(p.lat, p.lon, type)).ToArray();

    private record struct GpsFix(DateTime Time, double Lat, double Lon);

    private record struct RawTurn(int Start, int End, int Apex, int Direction, double AngleRad);

    private record struct Section(int Start, int End, int? Apex, int Direction, double AngleRad, int Gates);

}
