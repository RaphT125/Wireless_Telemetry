using Telemetry.Contracts;

namespace Telemetry.Analysis;

public interface ITelemetryService
{
    Task<IEnumerable<SessionDto>> ListSessions(DateTime? from, DateTime? to, string? device);
    Task<SessionDto?> GetSession(Guid id);
    Task<bool> UpdateSession(Guid id, UpdateSessionRequest req);
    Task<bool> DeleteSession(Guid id);
    Task<SessionData?> GetData(Guid id, string[]? channels, DateTime? from, DateTime? to);
    Task<IEnumerable<SignalInfo>> ListSignals();
    Task<Guid> CreateTrack(CreateTrackRequest req);
    Task<TrackDto?> GetTrack(Guid id);
    Task<bool> DeleteTrack(Guid id);
    Task<IEnumerable<VenueDto>> ListVenues();
    Task<IEnumerable<TrackSummary>> ListTracks(string venue);
    Task<bool> DeleteData(Guid sessionId, DateTime from, DateTime to);
    Task<Guid> CreateSession(CreateSessionRequest req);
    Task<byte[]?> ExportCsv(Guid id, string[]? channels, DateTime? from, DateTime? to);
    Task<IEnumerable<LapDto>?> ListLaps(Guid id);
    Task<bool> UpdateTrack(Guid id, CreateTrackRequest req);
    Task<CreateTrackRequest?> GenerateTrack(Guid sessionId, double widthM, double carWidthM, int[]? laps);
    Task<List<LapOffsetDto>> TrackOffsets(Guid sessionID);
    Task<TrackCornersDto?> DetectCorners(Guid trackId);
    Task<LiveStatusDto> LiveStatus();
    Task<SignalSeries[]> LiveRecent(string device, int seconds);
    Task<int> DetectSessions();
    Task<List<UnassignedRun>> ListUnassigned();
    Task<int> DeleteDataRange(string device, DateTime from, DateTime to);
    Task<CompareResult?> Compare(CompareRequest req);
}
