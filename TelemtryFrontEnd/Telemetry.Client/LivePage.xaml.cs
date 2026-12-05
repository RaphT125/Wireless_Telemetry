using System.Windows;
using System.Windows.Controls;
using System.Diagnostics;
using Microsoft.AspNetCore.SignalR.Client;
using ScottPlot;
using ScottPlot.WPF;
using Telemetry.Contracts;

namespace Telemetry.Client;

public partial class LivePage : UserControl
{
    private const double WindowSeconds = 60;
    private const double LagMs = 200;
    private const double FrameMs = 33;
    private static readonly string[] TileSignals = ["GPS_SPEED", "RPM", "GEAR", "THROTTLE", "COOLANT", "OIL_P", "ECU_BATT"];

    private readonly Dictionary<string, (string Unit, List<double> Times, List<double> Values)> buffers = [];
    private readonly Dictionary<string, TextBlock> tileValues = [];
    private readonly Dictionary<string, TextBlock> tileNames = [];
    private readonly List<(string Signal, WpfPlot Plot)> plots = [];
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private HubConnection? connection;
    private DateTime lastReceived = DateTime.MinValue;
    private bool running;
    private double lastFrameMs;
    private double displayMs;
    private bool mapStarted;
    private double originLat = double.NaN;
    private double originLon;
    private bool worldStarted;
    private int frame;

    public LivePage()
    {
        InitializeComponent();
        Theme.Apply(MapPlot.Plot);
        MapPlot.Plot.Axes.SquareUnits();
        Theme.Changed += ApplyTheme;
        BuildTiles();
    }

    internal async Task Start(ClientApi api, string device, List<string> channels)
    {
        await Stop();
        buffers.Clear();
        lastReceived = DateTime.MinValue;
        mapStarted = false;
        originLat = double.NaN;
        worldStarted = false;
        BuildPlots(channels);
        StatusText.Text = "Connecting...";

        foreach (var s in await api.LiveRecent(device, (int)WindowSeconds) ?? [])
            Append(s);

        var hubConnection = new HubConnectionBuilder()
            .WithUrl(new Uri(new Uri(api.BaseUrl), "live"))
            .WithAutomaticReconnect()
            .Build();

        hubConnection.On<LiveBatch>("samples", batch => Dispatcher.InvokeAsync(() =>
        {
            foreach (var s in batch.Signals)
                Append(s);
        }));
        hubConnection.Reconnecting += _ =>
        {
            Dispatcher.Invoke(() => StatusText.Text = "Reconnecting...");
            return Task.CompletedTask;
        };
        hubConnection.Reconnected += async _ =>
        {
            await hubConnection.InvokeAsync("Subscribe", device);
            Dispatcher.Invoke(() => StatusText.Text = "");
        };

        connection = hubConnection;
        try
        {
            await hubConnection.StartAsync();
            await hubConnection.InvokeAsync("Subscribe", device);
            StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Couldn't connect to live data: {ex.Message}";
        }

        displayMs = 0;
        lastFrameMs = clock.Elapsed.TotalMilliseconds;
        if (!running)
        {
            System.Windows.Media.CompositionTarget.Rendering += OnRendering;
            running = true;
        }
    }

    internal async Task Stop()
    {
        if (running)
        {
            System.Windows.Media.CompositionTarget.Rendering -= OnRendering;
            running = false;
        }
        if (connection is null)
            return;

        var old = connection;
        connection = null;
        try
        {
            await old.DisposeAsync();
        }
        catch (Exception)
        {
        }
    }

    private void Append(SignalSeries s)
    {
        if (!buffers.TryGetValue(s.Signal, out var b))
        {
            b = (s.Unit, new List<double>(), new List<double>());
            buffers[s.Signal] = b;
        }
        b.Times.AddRange(s.TimesMs);
        b.Values.AddRange(s.Values);
        lastReceived = DateTime.Now;
    }

    private void BuildTiles()
    {
        foreach (var signal in TileSignals)
        {
            var name = new TextBlock { Text = signal, Foreground = System.Windows.Media.Brushes.Gray, FontSize = 11 };
            var value = new TextBlock { Text = "-", FontSize = 26, FontWeight = FontWeights.SemiBold };
            var stack = new StackPanel();
            stack.Children.Add(name);
            stack.Children.Add(value);
            Tiles.Children.Add(new Border
            {
                Child = stack,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0x80, 0x80, 0x80)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 6, 6),
                MinWidth = 110
            });
            tileNames[signal] = name;
            tileValues[signal] = value;
        }
    }

    private void BuildPlots(List<string> channels)
    {
        PlotPanel.Children.Clear();
        plots.Clear();
        foreach (var signal in channels.Where(c => c != "GPS_LAT" && c != "GPS_LONG").Distinct())
        {
            var wp = new WpfPlot { Height = 160, Margin = new Thickness(0, 0, 0, 4) };
            Theme.Apply(wp.Plot);
            wp.Plot.YLabel(signal);
            wp.Plot.XLabel("Seconds ago");
            PlotPanel.Children.Add(wp);
            plots.Add((signal, wp));
        }
    }

    private void ApplyTheme()
    {
        Theme.Apply(MapPlot.Plot);
        MapPlot.Refresh();
        foreach (var (_, wp) in plots)
        {
            Theme.Apply(wp.Plot);
            wp.Refresh();
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = clock.Elapsed.TotalMilliseconds;
        var dt = now - lastFrameMs;
        if (dt < FrameMs)
            return;
        lastFrameMs = now;
        Render(dt);
    }

    private static int IndexAtOrBefore(List<double> times, double t)
    {
        var i = times.BinarySearch(t);
        if (i < 0)
            i = ~i - 1;
        return i;
    }

    private void Render(double dt)
    {
        if (lastReceived != DateTime.MinValue)
        {
            var age = (DateTime.Now - lastReceived).TotalSeconds;
            StatusText.Text = age > 2 ? $"No data for {age:0} s" : "";
        }

        var latest = buffers.Values.Where(b => b.Times.Count > 0).Select(b => b.Times[^1]).DefaultIfEmpty(0).Max();
        if (latest == 0)
            return;

        var target = latest - LagMs;
        if (displayMs == 0 || Math.Abs(target - displayMs) > 2000)
            displayMs = target;
        else
            displayMs = Math.Min(Math.Max(displayMs, displayMs + dt + (target - displayMs) * 0.05), latest);

        var cutoff = displayMs - WindowSeconds * 1000 - 1000;
        foreach (var b in buffers.Values)
        {
            var keepFrom = b.Times.FindIndex(t => t >= cutoff);
            if (keepFrom < 0)
                keepFrom = b.Times.Count;
            if (keepFrom > 0)
            {
                b.Times.RemoveRange(0, keepFrom);
                b.Values.RemoveRange(0, keepFrom);
            }
        }

        foreach (var (signal, wp) in plots)
        {
            wp.Plot.Clear();
            if (buffers.TryGetValue(signal, out var b) && b.Times.Count > 1)
            {
                var xs = b.Times.Select(t => (t - displayMs) / 1000).ToArray();
                var ys = b.Values.ToArray();
                var line = wp.Plot.Add.SignalXY(xs, ys);
                line.LineWidth = 1.5f;
                new ValueDot(wp.Plot, xs, ys, line.Color).ShowAt(0);
                wp.Plot.YLabel($"{signal} ({b.Unit})");
                wp.Plot.Axes.AutoScale();
            }
            wp.Plot.Axes.SetLimitsX(-WindowSeconds, 0);
            wp.Refresh();
        }

        foreach (var (signal, text) in tileValues)
        {
            if (buffers.TryGetValue(signal, out var b) && IndexAtOrBefore(b.Times, displayMs) is var i && i >= 0)
            {
                text.Text = signal == "GEAR" ? $"{b.Values[i]:0}" : $"{b.Values[i]:0.#}";
                tileNames[signal].Text = string.IsNullOrEmpty(b.Unit) ? signal : $"{signal} ({b.Unit})";
            }
            else
            {
                text.Text = "-";
            }
        }

        DrawMap();
        DrawGForce();
    }

    private static List<(double A, double B)> Pair(Dictionary<string, (string Unit, List<double> Times, List<double> Values)> buffers, string first, string second, double upTo)
    {
        var pairs = new List<(double A, double B)>();
        if (!buffers.TryGetValue(first, out var a) || !buffers.TryGetValue(second, out var b))
            return pairs;

        var lookup = new Dictionary<double, double>();
        for (var i = 0; i < b.Times.Count; i++)
            lookup[b.Times[i]] = b.Values[i];

        for (var i = 0; i < a.Times.Count && a.Times[i] <= upTo; i++)
        {
            if (lookup.TryGetValue(a.Times[i], out var other))
                pairs.Add((a.Values[i], other));
        }
        return pairs;
    }

    private void DrawMap()
    {
        var plot = MapPlot.Plot;
        plot.Clear();
        Theme.Apply(plot);

        var fixes = Pair(buffers, "GPS_LAT", "GPS_LONG", displayMs).Where(p => p.A != 0 && p.B != 0).ToList();
        if (fixes.Count == 0)
        {
            MapPlot.Refresh();
            return;
        }

        frame++;
        if (MapTabs.SelectedIndex == 1 && frame % 6 == 0)
        {
            WorldView.Show(fixes.Select(f => f.A).ToArray(), fixes.Select(f => f.B).ToArray(), !worldStarted);
            WorldView.ShowPosition(fixes[^1].A, fixes[^1].B, true);
            worldStarted = true;
        }

        if (double.IsNaN(originLat))
        {
            originLat = fixes[^1].A;
            originLon = fixes[^1].B;
        }

        var east = 111320.0 * Math.Cos(originLat * Math.PI / 180);
        var xs = fixes.Select(f => (f.B - originLon) * east).ToArray();
        var ys = fixes.Select(f => (f.A - originLat) * 111320.0).ToArray();

        var trail = plot.Add.ScatterLine(xs, ys);
        trail.LineWidth = 2;
        trail.MarkerSize = 0;
        var car = plot.Add.Marker(xs[^1], ys[^1]);
        car.Color = Colors.Red;
        car.MarkerSize = 12;

        var carX = xs[^1];
        var carY = ys[^1];
        if (!mapStarted)
        {
            plot.Axes.SetLimits(carX - 100, carX + 100, carY - 100, carY + 100);
            mapStarted = true;
        }
        else
        {
            var view = plot.Axes.GetLimits();
            var width = view.Right - view.Left;
            var height = view.Top - view.Bottom;
            plot.Axes.SetLimits(carX - width / 2, carX + width / 2, carY - height / 2, carY + height / 2);
        }

        MapPlot.Refresh();
    }

    private void DrawGForce()
    {
        var g = Pair(buffers, "LATERAL_ACC", "INLINE_ACC", displayMs);
        if (g.Count == 0)
            return;

        GCircle.Show(g.Select(p => p.A).ToArray(), g.Select(p => p.B).ToArray());
        GCircle.ShowAt(g.Count - 1);
    }
}
