namespace Telemetry.Contracts;

public record SessionDto(Guid SessionID, string SName, string? DName, string Device, DateTime TimeStart, DateTime TimeEnd, Guid? TrackID);

public record UpdateSessionRequest(string? SName, string? DName, Guid? TrackID);

public record SignalInfo(string Signal, string Unit);

public record SignalSeries(string Signal, string Unit, double[] TimesMs, double[] Values);

public record SessionData(Guid SessionId, SignalSeries[] Signals);

public record TrackPoint(double Lat, double Lon, string Type);

public record CreateTrackRequest(string Venue, string Name, TrackPoint[] Left, TrackPoint[] Right, TrackPoint[] Slalom, TrackPoint[] centerLine);

public record TrackDto(Guid Id, string Venue, string Name, TrackPoint[] Left, TrackPoint[] Right, TrackPoint[] Slalom, TrackPoint[] centerLine);

public record VenueDto(string Name, int TrackCount);

public record TrackSummary(Guid Id, string Name, DateTime CreatedAt);

public record CreateSessionRequest(string SName, string? DName, string Device, DateTime TimeStart, DateTime TimeEnd, Guid? TrackID);

public record LapDto(int Number, DateTime TimeStart, DateTime TimeEnd, double LapTimeMs);

public record LiveStatusDto(bool Connected, DateTime? LastSeen, string? Device);

public record LapOffsetDto(int Number, DateTime TimeStart, DateTime TimeEnd, double DLat, double DLon);

public record LapRef(Guid SessionId, int LapNumber);

public record CompareRequest(LapRef[] Laps, string[] Channels, int ReferenceIndex = 0, double StepM = 1);

public record CompareChannel(string Signal, string Unit, double[] Values);

public record CompareLap(Guid SessionId, int LapNumber, string Label, double LapTimeMs, double[] TimeS, double[] DeltaS, CompareChannel[] Channels, TrackPoint[] Path);

public record CompareResult(Guid TrackId, double[] DistanceM, CompareLap[] Laps);

public record LiveBatch(string Device, SignalSeries[] Signals);

public record UnassignedRun(string Device, DateTime TimeStart, DateTime TimeEnd, double MovedM);

public record CornerDto(int Number, int Gates, int Direction, double EntryM, double StartM, double? ApexM, double EndM, double ExitM, double AngleDeg, double? MinRadiusM, double LabelLat, double LabelLon);

public record TrackCornersDto(Guid TrackId, double LengthM, CornerDto[] Corners);
