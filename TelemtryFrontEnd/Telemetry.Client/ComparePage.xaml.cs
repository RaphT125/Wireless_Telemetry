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
    private CornerDto[] corners = [];
    private CompareResult? result;

    private readonly List<WpfPlot> plots = [];
    private readonly List<VerticalLine> cursors = [];
    private readonly List<Marker> markers = [];
    private readonly List<ValueDot> valueDots = [];
    private bool syncing;
    private double lastLeft = double.NaN;
    private double lastRight = double.NaN;
    private double originLat;
    private double originLon;
    private double metresPerLon;
    private double[] centerXs = [];
    private double[] centerYs = [];
    private double[] centerS = [];
    private CornerDto? hoveredCorner;
    private CornerDto? selectedCorner;
    private Scatter? hoverLine;
    private Scatter? selectedLine;
    private System.Windows.Point mapDownAt;
    private int referenceIndex;
    private readonly System.Windows.Threading.DispatcherTimer playTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly System.Diagnostics.Stopwatch playClock = new();
    private double playStartTime;
    private double playFromM;
    private double playToM;

    public event Action<bool>? PlayingChanged;
    public event Action<double>? PlayTimeChanged;

    public bool Playing => playTimer.IsEnabled;
    public bool CanPlay => result is { Laps.Length: > 0 };

    public ComparePage()
    {
        InitializeComponent();
        Theme.Apply(MapPlot.Plot);
        MapPlot.Plot.Axes.SquareUnits();
        Theme.Changed += ApplyTheme;
        MapPlot.MouseMove += Map_MouseMove;
        MapPlot.MouseLeave += (_, _) => SetHovered(null);
        MapPlot.PreviewMouseLeftButtonDown += (_, e) => mapDownAt = e.GetPosition(MapPlot);
        MapPlot.PreviewMouseLeftButtonUp += Map_MouseUp;
        playTimer.Tick += PlayTick;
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
        corners = (await api.Corners(trackId))?.Corners ?? [];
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
        StopPlay();
        referenceIndex = chosen.IndexOf(reference);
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
        valueDots.Clear();
        if (result is null)
            return;

        var deltaPlot = AddPlot("Delta (s)", 220);
        for (var i = 0; i < result.Laps.Length; i++)
        {
            var line = deltaPlot.Plot.Add.SignalXY(result.DistanceM, result.Laps[i].DeltaS);
            line.Color = LapColor(i);
            line.LineWidth = 2;
            AddValueDot(deltaPlot, result.Laps[i].DeltaS, LapColor(i), "0.000");
        }
        deltaPlot.Plot.HideLegend();
        var (_, deltaTop) = LockY(deltaPlot, result.Laps.Select(l => l.DeltaS));
        AddCornerBands(deltaPlot, deltaTop);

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
                AddValueDot(plot, channel.Values, LapColor(i), "0.##");
            }
            LockY(plot, result.Laps.Select(l => l.Channels.FirstOrDefault(c => c.Signal == signal)?.Values ?? []));
            AddCornerBands(plot, null);
        }

        foreach (var (p, c) in plots.Zip(cursors))
        {
            p.Plot.MoveToTop(c);
            p.Plot.Axes.AutoScale();
            p.Refresh();
        }
    }

    private void AddValueDot(WpfPlot wp, double[] values, Color color, string format) =>
        valueDots.Add(new ValueDot(wp.Plot, result!.DistanceM, values, color, format));

    private static (double Bottom, double Top) LockY(WpfPlot wp, IEnumerable<double[]> series)
    {
        var values = series.SelectMany(v => v).Where(double.IsFinite).ToList();
        var min = values.Count > 0 ? values.Min() : 0;
        var max = values.Count > 0 ? values.Max() : 1;
        var pad = max > min ? (max - min) * 0.05 : 1;
        wp.Plot.Axes.Rules.Add(new ScottPlot.AxisRules.LockedVertical(wp.Plot.Axes.Left, min - pad, max + pad));
        return (min - pad, max + pad);
    }

    private void AddCornerBands(WpfPlot wp, double? labelY)
    {
        foreach (var c in corners)
        {
            var band = wp.Plot.Add.HorizontalSpan(c.StartM, c.EndM);
            band.FillStyle.Color = Theme.Fore.WithAlpha(0.08);
            band.LineStyle.Width = 0;
            wp.Plot.MoveToBack(band);

            if (labelY is double top)
            {
                var label = wp.Plot.Add.Text(CornerLabel(c), (c.StartM + c.EndM) / 2, top);
                label.LabelFontSize = 11;
                label.LabelBold = true;
                label.LabelFontColor = Theme.Fore;
                label.LabelAlignment = Alignment.UpperCenter;
            }
        }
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
        if (result is null || Playing)
            return;

        var pos = e.GetPosition(source);
        SetCursorAt(source.Plot.GetCoordinates(new Pixel(pos.X * source.DisplayScale, pos.Y * source.DisplayScale)).X);
    }

    private void SetCursorAt(double x)
    {
        if (result is null)
            return;

        var step = result.DistanceM.Length > 1 ? result.DistanceM[1] : 1;
        var k = Math.Clamp((int)Math.Round(x / step), 0, result.DistanceM.Length - 1);

        foreach (var d in valueDots)
            d.ShowAt(result.DistanceM[k]);

        foreach (var (p, c) in plots.Zip(cursors))
        {
            c.X = x;
            c.IsVisible = true;
            p.Refresh();
        }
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
        if (Playing && selectedCorner is null && referenceIndex < markers.Count && markers[referenceIndex].IsVisible)
        {
            var at = markers[referenceIndex].Location;
            var view = MapPlot.Plot.Axes.GetLimits();
            var half = Math.Min(25, Math.Min(view.HorizontalSpan, view.VerticalSpan) / 2);
            MapPlot.Plot.Axes.SetLimits(at.X - half, at.X + half, at.Y - half, at.Y + half);
        }
        MapPlot.Refresh();
        if (MapTabs.SelectedIndex == 1)
            WorldView.ShowMarkers(worldMarkers);
    }

    private double[] ReferenceTimes() =>
        result is null ? [] : result.Laps[Math.Clamp(referenceIndex, 0, result.Laps.Length - 1)].TimeS;

    private static double Interp(double x, double[] xs, double[] ys)
    {
        if (xs.Length == 0)
            return 0;
        if (x <= xs[0])
            return ys[0];
        if (x >= xs[^1])
            return ys[^1];
        var i = Array.BinarySearch(xs, x);
        if (i >= 0)
            return ys[i];
        i = ~i;
        var f = (x - xs[i - 1]) / (xs[i] - xs[i - 1]);
        return ys[i - 1] + f * (ys[i] - ys[i - 1]);
    }

    public void StartPlay()
    {
        if (result is null || result.DistanceM.Length < 2)
            return;

        playFromM = selectedCorner?.EntryM ?? 0;
        playToM = selectedCorner?.ExitM ?? result.DistanceM[^1];
        playStartTime = Interp(playFromM, result.DistanceM, ReferenceTimes());
        playClock.Restart();
        playTimer.Start();
        PlayingChanged?.Invoke(true);
        PlayTick(null, EventArgs.Empty);
    }

    public void StopPlay()
    {
        if (!playTimer.IsEnabled)
            return;
        playTimer.Stop();
        playClock.Stop();
        PlayingChanged?.Invoke(false);
    }

    private void PlayTick(object? sender, EventArgs e)
    {
        if (result is null)
        {
            StopPlay();
            return;
        }

        var times = ReferenceTimes();
        var t = playStartTime + playClock.Elapsed.TotalSeconds;
        var x = Interp(t, times, result.DistanceM);
        if (x >= playToM)
        {
            x = playToM;
            StopPlay();
        }

        if (selectedCorner is null && plots.Count > 0)
        {
            var limits = plots[0].Plot.Axes.GetLimits();
            if (x < limits.Left || x > limits.Right)
            {
                var span = limits.Right - limits.Left;
                syncing = true;
                foreach (var p in plots)
                    p.Plot.Axes.SetLimitsX(x - span * 0.1, x + span * 0.9);
                syncing = false;
                lastLeft = x - span * 0.1;
                lastRight = x + span * 0.9;
            }
        }

        SetCursorAt(x);
        PlayTimeChanged?.Invoke(t - playStartTime);
    }

    private static string CornerLabel(CornerDto c) => c.Gates > 1 ? $"S{c.Number}" : $"T{c.Number}";

    private CornerDto? CornerAt(System.Windows.Point pos)
    {
        if (centerXs.Length == 0 || corners.Length == 0)
            return null;

        var point = MapPlot.Plot.GetCoordinates(new Pixel(pos.X * MapPlot.DisplayScale, pos.Y * MapPlot.DisplayScale));
        var best = -1;
        var bestDist = double.MaxValue;
        for (var k = 0; k < centerXs.Length; k++)
        {
            var dx = centerXs[k] - point.X;
            var dy = centerYs[k] - point.Y;
            var d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                best = k;
            }
        }

        if (best < 0 || bestDist > 10 * 10)
            return null;

        var s = centerS[best];
        return corners.FirstOrDefault(c => s >= c.EntryM && s <= c.ExitM);
    }

    private Scatter? DrawCornerLine(CornerDto c, Color color, float width)
    {
        var xs = new List<double>();
        var ys = new List<double>();
        for (var k = 0; k < centerS.Length; k++)
        {
            if (centerS[k] >= c.EntryM && centerS[k] <= c.ExitM)
            {
                xs.Add(centerXs[k]);
                ys.Add(centerYs[k]);
            }
        }
        if (xs.Count < 2)
            return null;

        var line = MapPlot.Plot.Add.ScatterLine(xs.ToArray(), ys.ToArray());
        line.Color = color;
        line.LineWidth = width;
        line.MarkerSize = 0;
        return line;
    }

    private void SetHovered(CornerDto? corner)
    {
        if (corner == hoveredCorner)
            return;

        hoveredCorner = corner;
        if (hoverLine is not null)
        {
            MapPlot.Plot.Remove(hoverLine);
            hoverLine = null;
        }
        if (corner is not null && corner != selectedCorner)
            hoverLine = DrawCornerLine(corner, Theme.Fore.WithAlpha(0.3), 12);
        MapPlot.Cursor = corner is null ? null : System.Windows.Input.Cursors.Hand;
        MapPlot.Refresh();
    }

    private void Map_MouseMove(object sender, MouseEventArgs e) => SetHovered(CornerAt(e.GetPosition(MapPlot)));

    private void Map_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(MapPlot);
        if (Math.Abs(pos.X - mapDownAt.X) > 4 || Math.Abs(pos.Y - mapDownAt.Y) > 4)
            return;

        var corner = CornerAt(pos);
        if (corner is null)
            return;

        var next = corner == selectedCorner ? null : corner;
        Dispatcher.BeginInvoke(() => SelectCorner(next), System.Windows.Threading.DispatcherPriority.Background);
    }

    private List<int> CornerCore(CornerDto c)
    {
        var core = Enumerable.Range(0, centerS.Length).Where(k => centerS[k] >= c.StartM && centerS[k] <= c.EndM).ToList();
        return core.Count > 1 ? core : Enumerable.Range(0, centerS.Length).Where(k => centerS[k] >= c.EntryM && centerS[k] <= c.ExitM).ToList();
    }

    private void ZoomMapToCorner(CornerDto c)
    {
        var core = CornerCore(c);
        if (core.Count > 1)
        {
            var minX = core.Min(k => centerXs[k]);
            var maxX = core.Max(k => centerXs[k]);
            var minY = core.Min(k => centerYs[k]);
            var maxY = core.Max(k => centerYs[k]);
            var cx = (minX + maxX) / 2;
            var cy = (minY + maxY) / 2;
            var half = Math.Max(Math.Max(maxX - minX, maxY - minY) / 2 + 8, 20);
            MapPlot.Plot.Axes.SetLimits(cx - half, cx + half, cy - half, cy + half);
        }
        MapPlot.Refresh();

        if (MapTabs.SelectedIndex == 1)
            ZoomWorldToCorner(c);
    }

    private void ZoomWorldToCorner(CornerDto c)
    {
        if (track is null)
            return;
        var core = CornerCore(c).Where(k => k < track.centerLine.Length).ToList();
        if (core.Count < 2)
            return;
        const double pad = 0.00012;
        WorldView.ZoomTo(
            core.Min(k => track.centerLine[k].Lat) - pad, core.Min(k => track.centerLine[k].Lon) - pad,
            core.Max(k => track.centerLine[k].Lat) + pad, core.Max(k => track.centerLine[k].Lon) + pad);
    }

    private void SelectCorner(CornerDto? corner)
    {
        var wasPlaying = Playing;
        StopPlay();
        selectedCorner = corner;
        if (selectedLine is not null)
        {
            MapPlot.Plot.Remove(selectedLine);
            selectedLine = null;
        }
        if (hoverLine is not null)
        {
            MapPlot.Plot.Remove(hoverLine);
            hoverLine = null;
            hoveredCorner = null;
        }

        if (corner is null)
        {
            MapPlot.Plot.Axes.AutoScale();
            MapPlot.Refresh();
            foreach (var p in plots)
            {
                p.Plot.Axes.AutoScale();
                p.Refresh();
            }
            lastLeft = double.NaN;
            lastRight = double.NaN;
            StatusText.Text = result is null ? "" : $"{result.Laps.Length} laps over {result.DistanceM[^1]:0} m.";
            if (wasPlaying)
                StartPlay();
            return;
        }

        selectedLine = DrawCornerLine(corner, Colors.Gold.WithAlpha(0.6), 14);
        ZoomMapToCorner(corner);

        syncing = true;
        foreach (var p in plots)
        {
            p.Plot.Axes.SetLimitsX(corner.EntryM, corner.ExitM);
            p.Refresh();
        }
        syncing = false;
        lastLeft = corner.EntryM;
        lastRight = corner.ExitM;

        StatusText.Text = $"{CornerLabel(corner)}: {corner.EntryM:0} to {corner.ExitM:0} m. Click it again for the whole lap.";
        SetCursorAt(corner.EntryM);
        if (wasPlaying)
            StartPlay();
    }

    private double X(double lon) => (lon - originLon) * metresPerLon;
    private double Y(double lat) => (lat - originLat) * 111320.0;

    private void DrawMap()
    {
        StopPlay();
        var plot = MapPlot.Plot;
        plot.Clear();
        markers.Clear();
        hoverLine = null;
        selectedLine = null;
        hoveredCorner = null;
        selectedCorner = null;
        centerXs = [];
        centerYs = [];
        centerS = [];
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

        centerXs = track.centerLine.Select(p => X(p.Lon)).ToArray();
        centerYs = track.centerLine.Select(p => Y(p.Lat)).ToArray();
        centerS = new double[centerXs.Length];
        for (var k = 1; k < centerXs.Length; k++)
            centerS[k] = centerS[k - 1] + Math.Sqrt(Math.Pow(centerXs[k] - centerXs[k - 1], 2) + Math.Pow(centerYs[k] - centerYs[k - 1], 2));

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
        {
            DrawWorld();
            if (selectedCorner is not null)
                ZoomWorldToCorner(selectedCorner);
        }
    }
}
