using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Telemetry.Contracts;

namespace Telemetry.Client
{
    internal class ClientApi(string baseUrl)
    {
        private readonly HttpClient http = new() { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };

        public string BaseUrl => baseUrl;

        public Task<List<UnassignedRun>?> ListUnassigned() =>
            GetOrNull<List<UnassignedRun>>("data/unassigned");

        public async Task<bool> DeleteDataRange(string device, DateTime from, DateTime to)
        {
            try
            {
                var response = await http.DeleteAsync($"data?device={Uri.EscapeDataString(device)}&from={Time(from)}&to={Time(to)}");
                return response.IsSuccessStatusCode;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return false;
            }
        }

        public async Task<int?> DetectSessions()
        {
            try
            {
                var response = await http.PostAsync("sessions/detect", null);
                return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<int>() : null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return null;
            }
        }

        public Task<SignalSeries[]?> LiveRecent(string device, int seconds) =>
            GetOrNull<SignalSeries[]>($"live/recent?device={Uri.EscapeDataString(device)}&seconds={seconds}");

        public async Task<bool> Health()
        {
            try
            {
                return (await http.GetAsync("health")).IsSuccessStatusCode;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return false;
            }
        }

        public async Task<List<SessionDto>> ListSessions(DateTime? from = null, DateTime? to = null, string? device = null)
        {
            var query = new List<string>();
            if (from is not null) query.Add($"from={Time(from.Value)}");
            if (to is not null) query.Add($"to={Time(to.Value)}");
            if (device is not null) query.Add($"device={Uri.EscapeDataString(device)}");
            return await GetOrNull<List<SessionDto>>("sessions" + Query(query)) ?? [];
        }

        public Task<SessionDto?> GetSession(Guid id) =>
            GetOrNull<SessionDto>($"sessions/{id}");

        public async Task<Guid> CreateSession(CreateSessionRequest req)
        {
            var response = await http.PostAsJsonAsync("sessions", req);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<Guid>();
        }

        public async Task<bool> UpdateSession(Guid id, UpdateSessionRequest req) =>
            (await http.PutAsJsonAsync($"sessions/{id}", req)).IsSuccessStatusCode;

        public async Task<bool> DeleteSession(Guid id) =>
            (await http.DeleteAsync($"sessions/{id}")).IsSuccessStatusCode;

        public Task<SessionData?> GetData(Guid id, string[]? channels = null, DateTime? from = null, DateTime? to = null)
        {
            var query = new List<string>();
            if (channels is { Length: > 0 }) query.Add($"channels={Uri.EscapeDataString(string.Join(',', channels))}");
            if (from is not null) query.Add($"from={Time(from.Value)}");
            if (to is not null) query.Add($"to={Time(to.Value)}");
            return GetOrNull<SessionData>($"sessions/{id}/data" + Query(query));
        }

        public async Task<bool> DeleteData(Guid id, DateTime from, DateTime to) =>
            (await http.DeleteAsync($"sessions/{id}/data?from={Time(from)}&to={Time(to)}")).IsSuccessStatusCode;

        public async Task<byte[]?> ExportCsv(Guid id, string[]? channels = null, DateTime? from = null, DateTime? to = null)
        {
            var query = new List<string>();
            if (channels is { Length: > 0 }) query.Add($"channels={Uri.EscapeDataString(string.Join(',', channels))}");
            if (from is not null) query.Add($"from={Time(from.Value)}");
            if (to is not null) query.Add($"to={Time(to.Value)}");
            try
            {
                var response = await http.GetAsync($"sessions/{id}/export" + Query(query));
                return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync() : null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return null;
            }
        }

        public Task<CreateTrackRequest?> GenerateTrack(Guid id, double width, double carWidth, int[]? laps = null)
        {
            var query = new List<string>
            {
                $"width={width.ToString(CultureInfo.InvariantCulture)}",
                $"carWidth={carWidth.ToString(CultureInfo.InvariantCulture)}"
            };
            if (laps is { Length: > 0 }) query.Add($"laps={string.Join(',', laps)}");
            return GetOrNull<CreateTrackRequest>($"sessions/{id}/generate-track" + Query(query));
        }

        public async Task<CompareResult?> Compare(CompareRequest req)
        {
            try
            {
                var response = await http.PostAsJsonAsync("compare", req);
                return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<CompareResult>() : null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return null;
            }
        }

        public Task<List<LapOffsetDto>?> TrackOffsets(Guid id) =>
            GetOrNull<List<LapOffsetDto>>($"sessions/{id}/track-offsets");

        public Task<LiveStatusDto?> LiveStatus() =>
            GetOrNull<LiveStatusDto>("live/status");

        public Task<List<LapDto>?> ListLaps(Guid id) =>
            GetOrNull<List<LapDto>>($"sessions/{id}/laps");

        public async Task<List<SignalInfo>> ListSignals() =>
            await GetOrNull<List<SignalInfo>>("signals") ?? [];

        public async Task<Guid> CreateTrack(CreateTrackRequest req)
        {
            var response = await http.PostAsJsonAsync("tracks", req);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<Guid>();
        }

        public Task<TrackDto?> GetTrack(Guid id) =>
            GetOrNull<TrackDto>($"tracks/{id}");

        public Task<TrackCornersDto?> Corners(Guid trackId) =>
            GetOrNull<TrackCornersDto>($"tracks/{trackId}/corners");

        public async Task<bool> UpdateTrack(Guid id, CreateTrackRequest req) =>
            (await http.PutAsJsonAsync($"tracks/{id}", req)).IsSuccessStatusCode;

        public async Task<bool> DeleteTrack(Guid id) =>
            (await http.DeleteAsync($"tracks/{id}")).IsSuccessStatusCode;

        public async Task<List<VenueDto>> ListVenues() =>
            await GetOrNull<List<VenueDto>>("venues") ?? [];

        public async Task<List<TrackSummary>> ListTracks(string venue) =>
            await GetOrNull<List<TrackSummary>>($"venues/{Uri.EscapeDataString(venue)}/tracks") ?? [];

        private async Task<T?> GetOrNull<T>(string url) where T : class
        {
            try
            {
                var response = await http.GetAsync(url);
                return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<T>() : null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return null;
            }
        }

        private static string Query(List<string> parts) =>
            parts.Count > 0 ? "?" + string.Join("&", parts) : "";

        private static string Time(DateTime t) =>
            Uri.EscapeDataString(t.ToUniversalTime().ToString("o"));
    }
}