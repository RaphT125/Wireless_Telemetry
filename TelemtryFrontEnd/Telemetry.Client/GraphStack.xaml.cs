using System.Windows.Controls;
using System.Windows.Input;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using Telemetry.Contracts;

namespace Telemetry.Client;

public partial class GraphStack : UserControl
{
    private readonly List<WpfPlot> plots = [];
    private readonly List<VerticalLine> cursors = [];
    private readonly List<VerticalLine> startLines = [];
    private readonly List<HorizontalSpan> spans = [];
    private readonly List<ValueDot> dots = [];
    private bool syncing;
    private double lastLeft = double.NaN;
    private double lastRight = double.NaN;
    private double? startX;
    private System.Windows.Point downPos;
    private bool selecting;
    private double selectAnchor;
    private double? selectFrom;
    private double? selectTo;

    public bool HoverEnabled { get; set; } = true;

    public event Action<double>? CursorMoved;
    public event Action<double>? StartChosen;
    public event Action<double, double>? ExportRequested;

    public (double From, double To)? VisibleRange
    {
        get
        {
            if (plots.Count == 0)
                return null;
            var limits = plots[0].Plot.Axes.GetLimits();
            return (limits.Left, limits.Right);
        }
    }

    public GraphStack()
    {
        InitializeComponent();
        Theme.Changed += ApplyTheme;
    }

    private void ApplyTheme()
    {
        foreach (var (p, c) in plots.Zip(cursors))
        {
            Theme.Apply(p.Plot);
            c.Color = Theme.Fore;
            p.Refresh();
        }
    }

    public void Show(SessionData data)
    {
        Rows.Children.Clear();
        Rows.RowDefinitions.Clear();
        plots.Clear();
        cursors.Clear();
        startLines.Clear();
        spans.Clear();
        dots.Clear();

        foreach (var s in data.Signals)
        {
            var wp = new WpfPlot();
            var seconds = s.TimesMs.Select(t => t / 1000).ToArray();
            var signal = wp.Plot.Add.SignalXY(seconds, s.Values);
            dots.Add(new ValueDot(wp.Plot, seconds, s.Values, signal.Color));
            wp.Plot.Axes.Left.Label.Text = $"{s.Signal} ({s.Unit})";

            Theme.Apply(wp.Plot);
            var cursor = wp.Plot.Add.VerticalLine(0);
            cursor.Color = Theme.Fore;
            cursor.IsVisible = false;

            var startLine = wp.Plot.Add.VerticalLine(startX ?? 0);
            startLine.Color = Colors.Green;
            startLine.LineWidth = 2;
            startLine.IsVisible = startX is not null;

            var span = wp.Plot.Add.HorizontalSpan(selectFrom ?? 0, selectTo ?? 0);
            span.FillStyle.Color = Colors.Orange.WithAlpha(0.25);
            span.LineStyle.Width = 0;
            span.IsVisible = selectFrom is not null;

            wp.Plot.Axes.AutoScale();
            var min = s.Values.Length > 0 ? s.Values.Min() : 0;
            var max = s.Values.Length > 0 ? s.Values.Max() : 1;
            var pad = max > min ? (max - min) * 0.05 : 1;
            wp.Plot.Axes.Rules.Add(new ScottPlot.AxisRules.LockedVertical(wp.Plot.Axes.Left, min - pad, max + pad));
            wp.Plot.RenderManager.AxisLimitsChanged += (_, _) => SyncX(wp);
            wp.MouseMove += (_, e) => MoveCursor(wp, e);
            wp.PreviewMouseLeftButtonDown += (_, e) => LeftDown(wp, e);
            wp.PreviewMouseMove += (_, e) => DragSelect(wp, e);
            wp.PreviewMouseLeftButtonUp += (_, e) => LeftUp(wp, e);
            wp.PreviewMouseRightButtonDown += (_, e) => e.Handled = InSelection(wp, e);
            wp.PreviewMouseRightButtonUp += (_, e) => RightUp(wp, e);

            Rows.RowDefinitions.Add(new RowDefinition());
            Grid.SetRow(wp, plots.Count);
            Rows.Children.Add(wp);

            plots.Add(wp);
            cursors.Add(cursor);
            startLines.Add(startLine);
            spans.Add(span);
        }

        foreach (var p in plots)
            p.Refresh();
    }

    public void ZoomTo(double fromSeconds, double toSeconds)
    {
        syncing = true;
        foreach (var p in plots)
        {
            p.Plot.Axes.SetLimitsX(fromSeconds, toSeconds);
            p.Refresh();
        }
        syncing = false;
    }

    public void FollowX(double x)
    {
        if (plots.Count == 0)
            return;

        var limits = plots[0].Plot.Axes.GetLimits();
        if (x >= limits.Left && x <= limits.Right)
            return;

        ZoomTo(x, x + (limits.Right - limits.Left));
    }

    public void SetCursor(double x)
    {
        foreach (var d in dots)
            d.ShowAt(x);
        foreach (var (p, c) in plots.Zip(cursors))
        {
            c.X = x;
            c.IsVisible = true;
            p.Refresh();
        }
    }

    public void SetStart(double? x)
    {
        startX = x;
        foreach (var (p, line) in plots.Zip(startLines))
        {
            line.X = x ?? 0;
            line.IsVisible = x is not null;
            p.Refresh();
        }
    }

    public void SetSelection(double? a, double? b)
    {
        selectFrom = a is null || b is null ? null : Math.Min(a.Value, b.Value);
        selectTo = a is null || b is null ? null : Math.Max(a.Value, b.Value);
        foreach (var (p, span) in plots.Zip(spans))
        {
            span.X1 = selectFrom ?? 0;
            span.X2 = selectTo ?? 0;
            span.IsVisible = selectFrom is not null;
            p.Refresh();
        }
    }

    private void LeftDown(WpfPlot source, MouseButtonEventArgs e)
    {
        downPos = e.GetPosition(source);
        if (Keyboard.Modifiers != ModifierKeys.Shift)
            return;

        selecting = true;
        selectAnchor = ToSeconds(source, downPos);
        SetSelection(selectAnchor, selectAnchor);
        source.CaptureMouse();
        e.Handled = true;
    }

    private void DragSelect(WpfPlot source, MouseEventArgs e)
    {
        if (selecting)
            SetSelection(selectAnchor, ToSeconds(source, e.GetPosition(source)));
    }

    private void LeftUp(WpfPlot source, MouseButtonEventArgs e)
    {
        if (!selecting)
        {
            ClickStart(source, e);
            return;
        }

        selecting = false;
        source.ReleaseMouseCapture();
        if (selectFrom == selectTo)
            SetSelection(null, null);
        e.Handled = true;
    }

    private bool InSelection(WpfPlot source, MouseButtonEventArgs e)
    {
        if (selectFrom is null || selectTo is null)
            return false;

        var x = ToSeconds(source, e.GetPosition(source));
        return x >= selectFrom && x <= selectTo;
    }

    private void RightUp(WpfPlot source, MouseButtonEventArgs e)
    {
        if (!InSelection(source, e))
            return;

        e.Handled = true;
        var from = selectFrom!.Value;
        var to = selectTo!.Value;

        var export = new MenuItem { Header = $"Export {to - from:0.00} s to CSV" };
        export.Click += (_, _) => ExportRequested?.Invoke(from, to);
        var clear = new MenuItem { Header = "Clear selection" };
        clear.Click += (_, _) => SetSelection(null, null);

        var menu = new ContextMenu { PlacementTarget = source };
        menu.Items.Add(export);
        menu.Items.Add(clear);
        menu.IsOpen = true;
    }

    private void ClickStart(WpfPlot source, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(source);
        if ((pos - downPos).Length > 4)
            return;

        var x = ToSeconds(source, pos);
        SetSelection(null, null);
        SetStart(x);
        StartChosen?.Invoke(x);
    }

    private static double ToSeconds(WpfPlot source, System.Windows.Point pos)
    {
        var pixel = new Pixel(pos.X * source.DisplayScale, pos.Y * source.DisplayScale);
        return source.Plot.GetCoordinates(pixel).X;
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
        if (!HoverEnabled)
            return;

        var x = ToSeconds(source, e.GetPosition(source));

        foreach (var d in dots)
            d.ShowAt(x);
        foreach (var (p, c) in plots.Zip(cursors))
        {
            c.X = x;
            c.IsVisible = true;
            p.Refresh();
        }

        CursorMoved?.Invoke(x);
    }
}
