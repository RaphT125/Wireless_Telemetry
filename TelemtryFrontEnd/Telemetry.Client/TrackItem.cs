namespace Telemetry.Client;

public record TrackItem(Guid Id, string Venue, string Name)
{
    public string Label => $"{Venue} / {Name}";

    internal static async Task<List<TrackItem>> LoadAll(ClientApi api)
    {
        var items = new List<TrackItem>();
        foreach (var venue in await api.ListVenues())
        {
            foreach (var track in await api.ListTracks(venue.Name))
                items.Add(new TrackItem(track.Id, venue.Name, track.Name));
        }
        return items.OrderBy(t => t.Venue).ThenBy(t => t.Name).ToList();
    }
}
