using System.Windows;
using ScottPlot;

namespace Telemetry.Client;

public static class Theme
{
    public static bool Dark { get; private set; }

    public static event Action? Changed;

    public static Color Fore => Dark ? Color.FromHex("#E0E0E0") : Colors.Black;

    public static void Set(bool dark)
    {
        Dark = dark;
#pragma warning disable WPF0001
        Application.Current.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        Changed?.Invoke();
    }

    public static void Apply(Plot plot)
    {
        var back = Dark ? Color.FromHex("#1E1E1E") : Colors.White;
        plot.FigureBackground.Color = back;
        plot.DataBackground.Color = back;
        plot.Axes.Color(Fore);
        plot.Grid.MajorLineColor = Fore.WithAlpha(0.15);
    }
}
