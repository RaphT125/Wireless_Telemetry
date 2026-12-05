using System.Globalization;
using System.Net.Http;
using System.Windows;
using ScottPlot;
using Telemetry.Contracts;

namespace Telemetry.Client;

public class LapChoice
{
    public int Number { get; init; }
    public required string Label { get; init; }
    public bool Selected { get; set; }
}

public partial class GenerateTrackWindow : Window
{
    private readonly ClientApi api;
    private readonly SessionDto session;
    private readonly double[] lat;
    private readonly double[] lon;
    private List<LapChoice> laps = [];
    private CreateTrackRequest? preview;

    public SessionDto? Updated { get; private set; }

    internal GenerateTrackWindow(ClientApi api, SessionDto session, double[] lat, double[] lon)
    {
        InitializeComponent();
        this.api = api;
        this.session = session;
        this.lat = lat;
        this.lon = lon;

        NameBox.Text = session.SName;
        Theme.Apply(Preview.Plot);
        Loaded += async (_, _) =>
        {
            await LoadLaps();
            await Regenerate();
        };
    }

    private async Task LoadLaps()
    {
        var list = await api.ListLaps(session.SessionID) ?? [];
        var median = list.Count > 0 ? list.Select(l => l.LapTimeMs).OrderBy(t => t).ElementAt(list.Count / 2) : 0;

        laps = list.Select(l => new LapChoice
        {
            Number = l.Number,
            Selected = true,
            Label = $"Lap {l.Number}    {l.LapTimeMs / 1000:0.000} s" + (l.LapTimeMs > median * 1.1 ? "    slow" : "")
        }).ToList();
        LapList.ItemsSource = laps;
    }

    private async void Regenerate_Click(object sender, RoutedEventArgs e) => await Regenerate();

    private async Task Regenerate()
    {
        if (!double.TryParse(WidthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var width) || width <= 0)
        {
            StatusText.Text = "Width must be a positive number of metres.";
            return;
        }

        if (!double.TryParse(CarWidthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var carWidth) || carWidth <= 0 || carWidth >= width)
        {
            StatusText.Text = "Car width must be a positive number of metres, smaller than the track width.";
            return;
        }

        var chosen = laps.Where(l => l.Selected).Select(l => l.Number).ToArray();
        if (chosen.Length < 2)
        {
            StatusText.Text = "Tick at least 2 laps.";
            return;
        }

        StatusText.Text = "Generating...";
        RegenerateButton.IsEnabled = false;
        SaveButton.IsEnabled = false;

        preview = await api.GenerateTrack(session.SessionID, width, carWidth, chosen.Length == laps.Count ? null : chosen);

        RegenerateButton.IsEnabled = true;
        if (preview is null)
        {
            StatusText.Text = "Couldn't build a track from those laps.";
            Draw();
            return;
        }

        StatusText.Text = $"Built from {chosen.Length} laps, {preview.centerLine.Length} points.";
        SaveButton.IsEnabled = true;
        Draw();
    }

    private void Draw()
    {
        var plot = Preview.Plot;
        plot.Clear();
        Theme.Apply(plot);

        double originLat, originLon;
        if (preview is { centerLine.Length: > 0 })
        {
            originLat = preview.centerLine[0].Lat;
            originLon = preview.centerLine[0].Lon;
        }
        else if (lat.Length > 0)
        {
            originLat = lat[0];
            originLon = lon[0];
        }
        else
        {
            Preview.Refresh();
            return;
        }

        var east = 111320.0 * Math.Cos(originLat * Math.PI / 180.0);
        double X(double lo) => (lo - originLon) * east;
        double Y(double la) => (la - originLat) * 111320.0;

        if (lat.Length > 1)
        {
            var driven = plot.Add.ScatterLine(lon.Select(X).ToArray(), lat.Select(Y).ToArray());
            driven.Color = Colors.Gray.WithAlpha(0.35);
            driven.LineWidth = 1;
        }

        if (preview is not null)
        {
            void AddEdge(TrackPoint[] points, Color color, float width, LinePattern pattern)
            {
                if (points.Length < 2)
                    return;
                var line = plot.Add.ScatterLine(points.Select(p => X(p.Lon)).ToArray(), points.Select(p => Y(p.Lat)).ToArray());
                line.Color = color;
                line.LineWidth = width;
                line.LinePattern = pattern;
            }

            AddEdge(preview.Left, Colors.SteelBlue, 2, LinePattern.Solid);
            AddEdge(preview.Right, Colors.SteelBlue, 2, LinePattern.Solid);
            AddEdge(preview.centerLine, Colors.Orange, 1, LinePattern.Dashed);

            if (preview.Left.Length > 0 && preview.Right.Length > 0)
            {
                var gate = plot.Add.Line(X(preview.Left[0].Lon), Y(preview.Left[0].Lat), X(preview.Right[0].Lon), Y(preview.Right[0].Lat));
                gate.Color = Colors.Red;
                gate.LineWidth = 3;
            }
        }

        plot.Axes.SquareUnits();
        plot.Axes.AutoScale();
        Preview.Refresh();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (preview is null)
            return;

        var venue = VenueBox.Text.Trim();
        var name = NameBox.Text.Trim();
        if (venue.Length == 0 || name.Length == 0)
        {
            StatusText.Text = "Enter a venue and a track name.";
            return;
        }

        SaveButton.IsEnabled = false;
        try
        {
            var id = await api.CreateTrack(preview with { Venue = venue, Name = name });
            if (UseForSession.IsChecked == true)
            {
                await api.UpdateSession(session.SessionID, new UpdateSessionRequest(null, null, id));
                Updated = session with { TrackID = id };
            }
            DialogResult = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            StatusText.Text = "Couldn't save. Is the server connected?";
            SaveButton.IsEnabled = true;
        }
    }
}
