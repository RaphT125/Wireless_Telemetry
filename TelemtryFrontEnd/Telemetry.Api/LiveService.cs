using Microsoft.AspNetCore.SignalR;
using Npgsql;
using Telemetry.Contracts;

public class LiveService(NpgsqlDataSource db, IHubContext<LiveHub> hub, ILogger<LiveService> log) : BackgroundService
{
    private readonly Dictionary<string, DateTime> lastSent = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Listen(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Live listener lost its connection, retrying in 2 s");
                await Task.Delay(2000, stoppingToken);
            }
        }
    }

    private async Task Listen(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var pending = new HashSet<string>();
        conn.Notification += (_, e) => pending.Add(e.Payload);

        await using (var cmd = new NpgsqlCommand("LISTEN car_data_new", conn))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }

        while (!ct.IsCancellationRequested)
        {
            await conn.WaitAsync(ct);

            var devices = pending.ToList();
            pending.Clear();
            foreach (var device in devices)
            {
                await SendNew(device, ct);
            }
        }
    }

    private async Task SendNew(string device, CancellationToken ct)
    {
        var since = lastSent.TryGetValue(device, out var last) ? last : DateTime.UtcNow.AddSeconds(-2);

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT signal, unit, time, value FROM car_data WHERE device = @device AND time > @since ORDER BY time", conn);
        cmd.Parameters.AddWithValue("device", device);
        cmd.Parameters.AddWithValue("since", since);

        var series = new Dictionary<string, (string Unit, List<double> Times, List<double> Values)>();
        var latest = since;

        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var signal = reader.GetString(0);
                var time = reader.GetDateTime(2);
                if (!series.TryGetValue(signal, out var s))
                {
                    s = (reader.IsDBNull(1) ? "" : reader.GetString(1), new List<double>(), new List<double>());
                    series[signal] = s;
                }
                s.Times.Add(new DateTimeOffset(time).ToUnixTimeMilliseconds());
                s.Values.Add(reader.GetDouble(3));
                if (time > latest)
                {
                    latest = time;
                }
            }
        }

        if (series.Count == 0)
        {
            return;
        }

        lastSent[device] = latest;
        var batch = new LiveBatch(device, series
            .Select(kv => new SignalSeries(kv.Key, kv.Value.Unit, kv.Value.Times.ToArray(), kv.Value.Values.ToArray()))
            .ToArray());
        await hub.Clients.Group(device).SendAsync("samples", batch, ct);
    }
}