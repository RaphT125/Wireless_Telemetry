using System.Windows.Controls;
using System.Windows.Input;
using ScottPlot;
using ScottPlot.Plottables;
using Telemetry.Contracts;

namespace Telemetry.Client;

public partial class LineMap : UserControl
{
    private double[] xs = [];
    private double[] ys = [];
    private Marker? marker;
    private TrackDto? track;

    public event Action<int>? Hovered;

    public LineMap()
    {
        InitializeComponent();
        Plot.MouseMove += OnMouseMove;
        Theme.Apply(Plot.Plot);
        Theme.Changed += () =>
        {
            Theme.Apply(Plot.Plot);
            Plot.Refresh();
        };
    }

    public void SetTrack(TrackDto? value) => track = value;

    public void Show(double[] lat, double[] lon)
    {
        Plot.Plot.Clear();
        marker = null;
        xs = [];
        ys = [];

        double lat0, lon0;
        if (lat.Length > 0)
        {
            lat0 = lat[0];
            lon0 = lon[0];
        }
        else if (track is { centerLine.Length: > 0 })
        {
            lat0 = track.centerLine[0].Lat;
            lon0 = track.centerLine[0].Lon;
        }
        else if (track is { Left.Length: > 0 })
        {
            lat0 = track.Left[0].Lat;
            lon0 = track.Left[0].Lon;
        }
        else
        {
            Plot.Refresh();
            return;
        }

        var metresPerLon = 111320.0 * Math.Cos(lat0 * Math.PI / 180);
        double X(double v) => (v - lon0) * metresPerLon;
        double Y(double v) => (v - lat0) * 111320.0;

        if (track is not null)
            DrawTrack(track, X, Y);

        if (lat.Length > 0)
        {
            xs = lon.Select(X).ToArray();
            ys = lat.Select(Y).ToArray();

            var path = Plot.Plot.Add.ScatterLine(xs, ys);
            path.LineWidth = 2;

            marker = Plot.Plot.Add.Marker(xs[0], ys[0]);
            marker.MarkerSize = 12;
            marker.Color = Colors.Red;
            marker.IsVisible = false;
        }

        Plot.Plot.Axes.SquareUnits();
        Plot.Plot.Axes.AutoScale();
        Plot.Refresh();
    }

    private void DrawTrack(TrackDto t, Func<double, double> x, Func<double, double> y)
    {
        void AddLine(TrackPoint[] points, Color color, float width, LinePattern pattern)
        {
            if (points.Length < 2)
                return;
            var line = Plot.Plot.Add.ScatterLine(points.Select(p => x(p.Lon)).ToArray(), points.Select(p => y(p.Lat)).ToArray());
            line.Color = color;
            line.LineWidth = width;
            line.LinePattern = pattern;
            line.MarkerSize = 0;
        }

        AddLine(t.Left, Colors.Gray, 2, LinePattern.Solid);
        AddLine(t.Right, Colors.Gray, 2, LinePattern.Solid);
        AddLine(t.centerLine, Colors.Orange, 1.5f, LinePattern.Dashed);

        if (t.Left.Length > 0 && t.Right.Length > 0)
        {
            var gate = Plot.Plot.Add.Line(x(t.Left[0].Lon), y(t.Left[0].Lat), x(t.Right[0].Lon), y(t.Right[0].Lat));
            gate.Color = Colors.Red;
            gate.LineWidth = 3;
        }
    }

    public void ShowPosition(int i, bool follow = true)
    {
        if (marker is null || i < 0 || i >= xs.Length)
            return;

        marker.Location = new Coordinates(xs[i], ys[i]);
        marker.IsVisible = true;

        if (follow)
        {
            var limits = Plot.Plot.Axes.GetLimits();
            var halfWidth = limits.HorizontalSpan / 2;
            var halfHeight = limits.VerticalSpan / 2;
            Plot.Plot.Axes.SetLimits(xs[i] - halfWidth, xs[i] + halfWidth, ys[i] - halfHeight, ys[i] + halfHeight);
        }

        Plot.Refresh();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (xs.Length == 0)
            return;

        var pos = e.GetPosition(Plot);
        var point = Plot.Plot.GetCoordinates(new Pixel(pos.X * Plot.DisplayScale, pos.Y * Plot.DisplayScale));

        var best = 0;
        var bestDist = double.MaxValue;
        for (var k = 0; k < xs.Length; k++)
        {
            var dx = xs[k] - point.X;
            var dy = ys[k] - point.Y;
            var d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                best = k;
            }
        }

        Hovered?.Invoke(best);
    }
}
