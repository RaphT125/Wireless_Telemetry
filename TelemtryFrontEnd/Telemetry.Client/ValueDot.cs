using ScottPlot;
using ScottPlot.Plottables;

namespace Telemetry.Client;

public sealed class ValueDot
{
    private readonly Marker dot;
    private readonly Text label;
    private readonly double[] xs;
    private readonly double[] ys;
    private readonly string format;

    public ValueDot(Plot plot, double[] xs, double[] ys, Color color, string format = "0.##")
    {
        this.xs = xs;
        this.ys = ys;
        this.format = format;

        dot = plot.Add.Marker(0, 0);
        dot.Color = color;
        dot.MarkerSize = 8;
        dot.IsVisible = false;

        label = plot.Add.Text("", 0, 0);
        label.LabelFontSize = 11;
        label.LabelBold = true;
        label.LabelFontColor = color;
        label.LabelBackgroundColor = (Theme.Dark ? Color.FromHex("#1E1E1E") : Colors.White).WithAlpha(0.8);
        label.LabelAlignment = Alignment.LowerLeft;
        label.IsVisible = false;
    }

    public void ShowAt(double x)
    {
        var n = Math.Min(xs.Length, ys.Length);
        if (n == 0)
        {
            Hide();
            return;
        }

        var i = Array.BinarySearch(xs, 0, n, x);
        if (i < 0)
        {
            i = ~i;
            if (i >= n)
                i = n - 1;
            else if (i > 0 && x - xs[i - 1] < xs[i] - x)
                i--;
        }

        if (!double.IsFinite(ys[i]))
        {
            Hide();
            return;
        }

        var at = new Coordinates(xs[i], ys[i]);
        dot.Location = at;
        dot.IsVisible = true;
        label.Location = at;
        label.LabelText = ys[i].ToString(format);
        label.IsVisible = true;
    }

    public void Hide()
    {
        dot.IsVisible = false;
        label.IsVisible = false;
    }
}
