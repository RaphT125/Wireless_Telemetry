using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using Telemetry.Contracts;

namespace Telemetry.Client;

public class CompareLapRow
{
    public Guid SessionId { get; init; }
    public int Number { get; init; }
    public double LapTimeMs { get; init; }
    public required string Label { get; init; }
    public bool Selected { get; set; }
    public System.Windows.Media.Brush? Swatch { get; set; }
}

public class CompareChannelRow
{
    public required string Signal { get; init; }
    public required string Label { get; init; }
    public bool Selected { get; set; }
}

public partial class ComparePage : UserControl
{
    private ClientApi? api;
    private Guid trackId;
    private Guid? preferredSession;
    private List<CompareChannelRow> channelRows = [];
    private List<CompareLapRow> lapRows = [];
    private TrackDto? track;
    private CompareResult? result;

    private readonly List<WpfPlot> plots = [];
    private readonly List<VerticalLine> cursors = [];
    private readonly List<Marker> markers = [];
    private bool syncing;
    private double lastLeft = double.NaN;
    private double lastRight = double.NaN;
    private double originLat;
    private double originLon;
    private double metresPerLon;

    public ComparePage()
    {
        InitializeComponent();
        Theme.Apply(MapPlot.Plot);
        MapPlot.Plot.Axes.SquareUnits();
        Theme.Changed += ApplyTheme;
    }

    private void ApplyTheme()
    {
        Theme.Apply(MapPlot.Plot);
        MapPlot.Refresh();
        foreach (var (p, cursor) in plots.Zip(cursors))
        {
            Theme.Apply(p.Plot);
            cursor.Color = Theme.Fore;
            p.Refresh();
        }
    }

    internal void Init(ClientApi clientApi) => api = clientApi;

    internal async Task Open(Guid track, Guid? sessionId, List<SignalInfo> signals, List<string> chosen)
    {
        trackId = track;
        preferredSession = sessionId;
        result = null;
        PlotPanel.Children.Clear();
        plots.Clear();
        cursors.Clear();
        lastLeft = double.NaN;
        lastRight = double.NaN;

        channelRows = signals
            .Select(s => s.Signal)
            .Where(s => s != "GPS_LAT" && s != "GPS_LONG")
            .Distinct()
            .OrderBy(s => chosen.Contains(s) ? 0 : 1)
            .ThenBy(s => s)
            .Select(s => new CompareChannelRow { Signal = s, Label = s, Selected = chosen.Contains(s) })
            .ToList();
        ChannelList.ItemsSource = channelRows;

        await LoadLaps();
    }

    private async Task LoadLaps()
    {
        if (api is null)
            return;

        StatusText.Text = "Loading laps...";
        CompareButton.IsEnabled = true;
        track = await api.GetTrack(trackId);
        var sessions = (await api.ListSessions()).Where(s => s.TrackID == trackId).ToList();

        var rows = new List<CompareLapRow>();
        foreach (var s in sessions)
        {
            foreach (var lap in await api.ListLaps(s.SessionID) ?? [])
            {
                rows.Add(new CompareLapRow
                {
                    SessionId = s.SessionID,
                    Number = lap.Number,
                    LapTimeMs = lap.LapTimeMs,
                    Label = $"{s.SName}, Lap {lap.Number}    {lap.LapTimeMs / 1000:0.000} s"
                });
            }
        }

        var preferred = rows.Where(r => r.SessionId == preferredSession).ToList();
        foreach (var fastest in (preferred.Count >= 2 ? preferred : rows).OrderBy(r => r.LapTimeMs).Take(2))
            fastest.Selected = true;

        lapRows = rows;
        LapList.ItemsSource = lapRows;
        UpdateReferenceChoices();
        StatusText.Text = rows.Count == 0 ? "No laps found on this track." : "";
        DrawMap();
    }

    private void Lap_Click(object sender, RoutedEventArgs e) => UpdateReferenceChoices();

    private void ColourLapList()
    {
        foreach (var row in lapRows)
            row.Swatch = null;

        if (result is not null)
        {
            for (var i = 0; i < result.Laps.Length; i++)
            {
                var lap = result.Laps[i];
                var row = lapRows.FirstOrDefault(r => r.SessionId == lap.SessionId && r.Number == lap.LapNumber);
                if (row is null)
                    continue;
                var c = LapColor(i);
                row.Swatch = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(c.A, c.R, c.G, c.B));
            }
        }

        LapList.ItemsSource = null;
        LapList.ItemsSource = lapRows;
    }

    private void UpdateReferenceChoices()
    {
        var current = RefBox.SelectedItem as CompareLapRow;
        var chosen = lapRows.Where(r => r.Selected).ToList();
        RefBox.ItemsSource = chosen;
        RefBox.SelectedItem = current is not null && chosen.Contains(current)
            ? current
            : chosen.OrderBy(r => r.LapTimeMs).FirstOrDefault();
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (api is null)
            return;

        var chosen = lapRows.Where(r => r.Selected).ToList();
        if (chosen.Count < 2)
        {
            StatusText.Text = "Tick at least 2 laps.";
            return;
        }

        var reference = RefBox.SelectedItem as CompareLapRow ?? chosen[0];
        var channels = channelRows.Where(c => c.Selected).Select(c => c.Signal).ToArray();
        var request = new CompareRequest(
            chosen.Select(r => new LapRef(r.SessionId, r.Number)).ToArray(),
            channels,
            chosen.IndexOf(reference),
            1);

        CompareButton.IsEnabled = false;
        StatusText.Text = "Comparing...";
        result = await api.Compare(request);
        CompareButton.IsEnabled = true;

        if (result is null)
        {
            StatusText.Text = "Couldn't compare those laps. Is the server connected?";
            return;
        }

        StatusText.Text = $"{result.Laps.Length} laps over {result.DistanceM[^1]:0} m.";
        ColourLapList();
        DrawPlots();
        DrawMap();
    }

    private static Color LapColor(int i) => new ScottPlot.Palettes.Category20().GetColor(i);

    private void DrawPlots()
    {
        PlotPanel.Children.Clear();
        plots.Clear();
        cursors.Clear();
        if (result is null)
            return;

        var deltaPlot = AddPlot("Delta (s)", 220);
        for (var i = 0; i < result.Laps.Length; i++)
        {
            var line = deltaPlot.Plot.Add.SignalXY(result.DistanceM, result.Laps[i].DeltaS);
            line.Color = LapColor(i);
            line.LineWidth = 2;
        }
        deltaPlot.Plot.HideLegend();
        LockY(deltaPlot, result.Laps.Select(l => l.DeltaS));

        var signals = result.Laps.SelectMany(l => l.Channels).Select(c => c.Signal).Distinct().ToList();
        foreach (var signal in signals)
        {
            var unit = result.Laps.SelectMany(l => l.Channels).First(c => c.Signal == signal).Unit;
            var plot = AddPlot($"{signal} ({unit})", 180);
            for (var i = 0; i < result.Laps.Length; i++)
            {
                var channel = result.Laps[i].Channels.FirstOrDefault(c => c.Signal == signal);
                if (channel is null)
                    continue;
                var line = plot.Plot.Add.SignalXY(result.DistanceM, channel.Values);
                line.Color = LapColor(i);
                line.LineWidth = 1.5f;
            }
            LockY(plot, result.Laps.Select(l => l.Channels.FirstOrDefault(c => c.Signal == signal)?.Values ?? []));
        }

        foreach (var (p, c) in plots.Zip(cursors))
        {
            p.Plot.MoveToTop(c);
            p.Plot.Axes.AutoScale();
            p.Refresh();
        }
    }

    private static void LockY(WpfPlot wp, IEnumerable<double[]> series)
    {
        var values = series.SelectMany(v => v).Where(double.IsFinite).ToList();
        var min = values.Count > 0 ? values.Min() : 0;
        var max = values.Count > 0 ? values.Max() : 1;
        var pad = max > min ? (max - min) * 0.05 : 1;
        wp.Plot.Axes.Rules.Add(new ScottPlot.AxisRules.LockedVertical(wp.Plot.Axes.Left, min - pad, max + pad));
    }

    private WpfPlot AddPlot(string title, double height)
    {
        var wp = new WpfPlot { Height = height, Margin = new Thickness(0, 0, 0, 4) };
        Theme.Apply(wp.Plot);
        wp.Plot.YLabel(title);
        wp.Plot.XLabel("Distance (m)");

        var cursor = wp.Plot.Add.VerticalLine(0);
        cursor.Color = Theme.Fore;
        cursor.IsVisible = false;

        wp.Plot.RenderManager.AxisLimitsChanged += (_, _) => SyncX(wp);
        wp.MouseMove += (_, e) => MoveCursor(wp, e);

        PlotPanel.Children.Add(wp);
        plots.Add(wp);
        cursors.Add(cursor);
        return wp;
    }

    private void SyncX(WpfPlot source)
    {
        if (syncing)
            return;

        var limits = source.Plot.Axes.GetLimits();
        if (limits.Left == lastLeft && limits.Right == lastRight)
            return;

        lastLeft = limits.Left;
        lastRight = limits.Right;
        syncing = true;
        foreach (var p in plots.Where(p => p != source))
        {
            var current = p.Plot.Axes.GetLimits();
            if (current.Left == limits.Left && current.Right == limits.Right)
                continue;
            p.Plot.Axes.SetLimitsX(limits.Left, limits.Right);
            p.Refresh();
        }
        syncing = false;
    }

    private void MoveCursor(WpfPlot source, MouseEventArgs e)
    {
        if (result is null)
            return;

        var pos = e.GetPosition(source);
        var x = source.Plot.GetCoordinates(new Pixel(pos.X * source.DisplayScale, pos.Y * source.DisplayScale)).X;

        foreach (var (p, c) in plots.Zip(cursors))
        {
            c.X = x;
            c.IsVisible = true;
            p.Refresh();
        }

        var step = result.DistanceM.Length > 1 ? result.DistanceM[1] : 1;
        var k = Math.Clamp((int)Math.Round(x / step), 0, result.DistanceM.Length - 1);
        var worldMarkers = new List<(double Lat, double Lon, byte R, byte G, byte B)>();
        for (var i = 0; i < result.Laps.Length && i < markers.Count; i++)
        {
            var lap = result.Laps[i];
            if (lap.Path.Length == 0 || lap.LapTimeMs <= 0)
                continue;
            var fraction = Math.Clamp(lap.TimeS[k] / (lap.LapTimeMs / 1000), 0, 1);
            var point = lap.Path[(int)Math.Round(fraction * (lap.Path.Length - 1))];
            markers[i].Location = new Coordinates(X(point.Lon), Y(point.Lat));
            markers[i].IsVisible = true;
            var color = LapColor(i);
            worldMarkers.Add((point.Lat, point.Lon, color.R, color.G, color.B));
        }
        MapPlot.Refresh();
        if (MapTabs.SelectedIndex == 1)
            WorldView.ShowMarkers(worldMarkers);
    }

    private double X(double lon) => (lon - originLon) * metresPerLon;
    private double Y(double lat) => (lat - originLat) * 111320.0;

    private void DrawMap()
    {
        var plot = MapPlot.Plot;
        plot.Clear();
        markers.Clear();
        Theme.Apply(plot);

        var anchor = track?.centerLine.FirstOrDefault() ?? track?.Left.FirstOrDefault();
        if (anchor is null)
        {
            MapPlot.Refresh();
            return;
        }

        originLat = anchor.Lat;
        originLon = anchor.Lon;
        metresPerLon = 111320.0 * Math.Cos(originLat * Math.PI / 180);

        void AddLine(TrackPoint[] points, Color color, float width, LinePattern pattern)
        {
            if (points.Length < 2)
                return;
            var line = plot.Add.ScatterLine(points.Select(p => X(p.Lon)).ToArray(), points.Select(p => Y(p.Lat)).ToArray());
            line.Color = color;
            line.LineWidth = width;
            line.LinePattern = pattern;
            line.MarkerSize = 0;
        }

        AddLine(track!.Left, Colors.Gray, 2, LinePattern.Solid);
        AddLine(track.Right, Colors.Gray, 2, LinePattern.Solid);
        AddLine(track.centerLine, Colors.Orange, 1, LinePattern.Dashed);

        if (result is not null)
        {
            for (var i = 0; i < result.Laps.Length; i++)
            {
                AddLine(result.Laps[i].Path, LapColor(i), 1.5f, LinePattern.Solid);
                var marker = plot.Add.Marker(0, 0);
                marker.Color = LapColor(i);
                marker.MarkerSize = 10;
                marker.IsVisible = false;
                markers.Add(marker);
            }
        }

        plot.Axes.AutoScale();
        MapPlot.Refresh();
        if (MapTabs.SelectedIndex == 1)
            DrawWorld();
    }

    private void DrawWorld()
    {
        if (track is null)
            return;

        static double[] Lats(TrackPoint[] points) => points.Select(p => p.Lat).ToArray();
        static double[] Lons(TrackPoint[] points) => points.Select(p => p.Lon).ToArray();

        var lines = new List<(double[] Lat, double[] Lon, byte R, byte G, byte B, double Width)>
        {
            (Lats(track.Left), Lons(track.Left), 128, 128, 128, 2),
            (Lats(track.Right), Lons(track.Right), 128, 128, 128, 2),
            (Lats(track.centerLine), Lons(track.centerLine), 255, 165, 0, 1)
        };

        if (result is not null)
        {
            for (var i = 0; i < result.Laps.Length; i++)
            {
                var color = LapColor(i);
                lines.Add((Lats(result.Laps[i].Path), Lons(result.Laps[i].Path), color.R, color.G, color.B, 2));
            }
        }

        WorldView.ShowLines(lines);
        WorldView.ShowMarkers([]);
    }

    private void MapTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (e.Source == MapTabs && MapTabs.SelectedIndex == 1)
            DrawWorld();
    }
}
