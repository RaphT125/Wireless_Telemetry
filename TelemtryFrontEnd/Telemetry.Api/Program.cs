using Telemetry.Contracts;
using Telemetry.Analysis;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Telemetry")!));
builder.Services.AddSingleton<ITelemetryService, TelemetryService>();
builder.Services.AddOpenApi();
builder.Services.AddResponseCompression();
builder.Services.AddSignalR();
builder.Services.AddHostedService<LiveService>();
builder.Services.AddHostedService<SessionDetectionService>();

var app = builder.Build();

app.UseResponseCompression();
app.MapOpenApi();

app.MapGet("/sessions/{id:guid}", async (Guid id, ITelemetryService svc) =>
    await svc.GetSession(id) is { } s ? Results.Ok(s) : Results.NotFound());

app.MapGet("/sessions", async (DateTime? from, DateTime? to, string? device, ITelemetryService svc) =>
    Results.Ok(await svc.ListSessions(from, to, device)));

app.MapPut("/sessions/{id:guid}", async (Guid id, UpdateSessionRequest req, ITelemetryService svc) =>
    await svc.UpdateSession(id, req) ? Results.NoContent() : Results.NotFound());

app.MapDelete("/sessions/{id:guid}", async (Guid id, ITelemetryService svc) =>
    await svc.DeleteSession(id) ? Results.NoContent() : Results.NotFound());

app.MapGet("/sessions/{id:guid}/data", async (Guid id, DateTime? from, DateTime? to, string? channels, ITelemetryService svc) =>
    await svc.GetData(id, channels?.Split(','), from, to) is { } d ? Results.Ok(d) : Results.NotFound());

app.MapPost("/tracks", async (CreateTrackRequest req, ITelemetryService svc) =>
    Results.Ok(await svc.CreateTrack(req)));

app.MapGet("/tracks/{id:guid}", async (Guid id, ITelemetryService svc) =>
    await svc.GetTrack(id) is { } t ? Results.Ok(t) : Results.NotFound());

app.MapGet("/tracks/{id:guid}/corners", async (Guid id, ITelemetryService svc) =>
    await svc.DetectCorners(id) is { } corners ? Results.Ok(corners) : Results.NotFound());

app.MapDelete("/tracks/{id:guid}", async (Guid id, ITelemetryService svc) =>
    await svc.DeleteTrack(id) ? Results.NoContent() : Results.NotFound());

app.MapGet("/venues", async (ITelemetryService svc) =>
    Results.Ok(await svc.ListVenues()));

app.MapGet("/venues/{venue}/tracks", async (string venue, ITelemetryService svc) =>
    Results.Ok(await svc.ListTracks(venue)));

app.MapDelete("/sessions/{id:guid}/data", async (Guid id, DateTime from, DateTime to, ITelemetryService svc) =>
    await svc.DeleteData(id, from, to) ? Results.NoContent() : Results.NotFound());

app.MapGet("/signals", async (ITelemetryService svc) =>
    Results.Ok(await svc.ListSignals()));

app.MapGet("/health", () => Results.Ok());

app.MapPost("/compare", async (CompareRequest req, ITelemetryService svc) =>
    await svc.Compare(req) is { } result
        ? Results.Ok(result)
        : Results.BadRequest("Pick at least 2 laps that exist, from sessions on the same track."));

app.MapGet("/data/unassigned", async (ITelemetryService svc) =>
    Results.Ok(await svc.ListUnassigned()));

app.MapDelete("/data", async (string device, DateTime from, DateTime to, ITelemetryService svc) =>
    await svc.DeleteDataRange(device, from, to) is var deleted && deleted >= 0
        ? Results.Ok(deleted)
        : Results.Conflict("That range overlaps a session. Delete or edit the session instead."));

app.MapPost("/sessions/detect", async (ITelemetryService svc) =>
    Results.Ok(await svc.DetectSessions()));

app.MapGet("/live/recent", async (string device, int? seconds, ITelemetryService svc) =>
    Results.Ok(await svc.LiveRecent(device, Math.Clamp(seconds ?? 60, 1, 600))));

app.MapGet("/live/status", async (ITelemetryService svc) =>
    Results.Ok(await svc.LiveStatus()));

app.MapGet("/sessions/{id:guid}/generate-track", async (Guid id, double? width, double? carWidth, string? laps, ITelemetryService svc) =>
{
    int[]? lapNumbers = null;
    if (!string.IsNullOrWhiteSpace(laps))
    {
        try
        {
            lapNumbers = laps.Split(',').Select(int.Parse).ToArray();
        }
        catch (FormatException)
        {
            return Results.BadRequest("laps must be lap numbers like 1,2,4");
        }
    }

    var trackWidth = width ?? 4;
    var car = carWidth ?? 1.4;
    if (trackWidth <= 0 || car <= 0 || car >= trackWidth)
    {
        return Results.BadRequest("width and carWidth must be positive, and carWidth must be smaller than width");
    }

    var track = await svc.GenerateTrack(id, trackWidth, car, lapNumbers);
    return track is null
        ? Results.BadRequest("Couldn't build a track. The session needs at least 2 laps with GPS.")
        : Results.Ok(track);
});

app.MapPost("/sessions", async (CreateSessionRequest req, ITelemetryService svc) =>
    Results.Ok(await svc.CreateSession(req)));

app.MapGet("/sessions/{id:guid}/export", async (Guid id, string? channels, DateTime? from, DateTime? to, ITelemetryService svc) =>
    await svc.ExportCsv(id, channels?.Split(','), from, to) is { } csv ? Results.File(csv, "text/csv", $"session_{id}.csv") : Results.NotFound());

app.MapGet("/sessions/{id:guid}/laps", async (Guid id, ITelemetryService svc) =>
    await svc.ListLaps(id) is { } laps ? Results.Ok(laps) : Results.NotFound());

app.MapPut("/tracks/{id:guid}", async (Guid id, CreateTrackRequest req, ITelemetryService svc) =>
    await svc.UpdateTrack(id, req) ? Results.NoContent() : Results.NotFound());

app.MapGet("/sessions/{id:guid}/track-offsets", async (Guid id, ITelemetryService svc) =>
    await svc.TrackOffsets(id) is { } offsets ? Results.Ok(offsets) : Results.NotFound());

app.MapHub<LiveHub>("/live");

app.Run();
