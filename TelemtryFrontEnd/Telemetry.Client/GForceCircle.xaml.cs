using System.Windows.Controls;
using ScottPlot;
using ScottPlot.Plottables;

namespace Telemetry.Client;

public partial class GForceCircle : UserControl
{
    private const double MaxG = 2.0;
    private const double RingStep = 0.25;
    private const int TrailLength = 25;
    private double[] xs = [];
    private double[] ys = [];
    private readonly Marker current;
    private readonly List<IPlottable> trail = [];
    private readonly List<Text> labels = [];
    private readonly HorizontalLine h;
    private readonly VerticalLine v;

    public GForceCircle()
    {
        InitializeComponent();

        Plot.Plot.HideGrid();
        Plot.Plot.Axes.Frameless();

        for (var r = RingStep; r <= MaxG + 0.001; r += RingStep)
        {
            var ring = Plot.Plot.Add.Circle(0, 0, r);
            var whole = Math.Abs(r % 0.5) < 0.001;
            ring.LineColor = whole ? Colors.Red : Colors.Red.WithAlpha(0.35);
            ring.LineWidth = whole ? 2 : 1;

            if (whole)
            {
                var label = Plot.Plot.Add.Text($"{r:0.0} g", r, 0);
                label.LabelFontSize = 11;
                label.LabelAlignment = Alignment.UpperLeft;
                labels.Add(label);
            }
        }

        h = Plot.Plot.Add.HorizontalLine(0);
        v = Plot.Plot.Add.VerticalLine(0);

        AddLabel("acceleration", 0, MaxG * 1.08, Alignment.LowerCenter);
        AddLabel("braking", 0, -MaxG * 1.08, Alignment.UpperCenter);

        current = Plot.Plot.Add.Marker(0, 0);
        current.MarkerSize = 14;
        current.Color = Colors.Red;
        current.IsVisible = false;

        Plot.Plot.Axes.SquareUnits();
        Plot.Plot.Axes.SetLimits(-MaxG * 1.25, MaxG * 1.25, -MaxG * 1.25, MaxG * 1.25);
        ApplyTheme();
        Theme.Changed += ApplyTheme;
    }

    private void ApplyTheme()
    {
        Theme.Apply(Plot.Plot);
        h.Color = Theme.Fore;
        v.Color = Theme.Fore;
        foreach (var label in labels)
            label.LabelFontColor = Theme.Fore;
        Plot.Refresh();
    }

    public void Show(double[] lateral, double[] inline)
    {
        var n = Math.Min(lateral.Length, inline.Length);
        xs = lateral[..n];
        ys = inline[..n];
        ClearTrail();
        current.IsVisible = false;
        Plot.Refresh();
    }

    public void ShowAt(int i)
    {
        if (i < 0 || i >= xs.Length)
            return;

        ClearTrail();
        var from = Math.Max(0, i - TrailLength);
        for (var k = from + 1; k <= i; k++)
        {
            var segment = Plot.Plot.Add.Line(xs[k - 1], ys[k - 1], xs[k], ys[k]);
            segment.LineColor = Colors.Red.WithAlpha((double)(k - from) / (i - from));
            segment.LineWidth = 3;
            trail.Add(segment);
        }

        Plot.Plot.Remove(current);
        Plot.Plot.Add.Plottable(current);
        current.Location = new Coordinates(xs[i], ys[i]);
        current.IsVisible = true;
        Plot.Refresh();
    }

    private void ClearTrail()
    {
        foreach (var segment in trail)
            Plot.Plot.Remove(segment);
        trail.Clear();
    }

    private void AddLabel(string text, double x, double y, Alignment alignment)
    {
        var label = Plot.Plot.Add.Text(text, x, y);
        label.LabelFontSize = 14;
        label.LabelItalic = true;
        label.LabelAlignment = alignment;
        labels.Add(label);
    }
}
