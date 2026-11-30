using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Telemetry.Contracts;

namespace Telemetry.Client;

public class ExportRow
{
    public required string Signal { get; init; }
    public required string Label { get; init; }
    public bool Selected { get; set; }
}

public partial class ExportWindow : Window
{
    private static string lastFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    private readonly ClientApi api;
    private readonly SessionDto session;
    private readonly List<ExportRow> rows;
    private bool updating;

    internal ExportWindow(ClientApi api, SessionDto session, List<SignalInfo> signals, List<string> chosen, double from, double to)
    {
        InitializeComponent();
        this.api = api;
        this.session = session;

        updating = true;
        SessionText.Text = session.SName;
        FromBox.Text = Format(from);
        ToBox.Text = Format(to);
        DurationBox.Text = Format(to - from);
        NameBox.Text = Clean($"{session.SName}_{from:0}-{to:0}s");
        FolderBox.Text = lastFolder;
        updating = false;

        rows = signals
            .Select(s => new ExportRow { Signal = s.Signal, Label = $"{s.Signal} ({s.Unit})", Selected = chosen.Contains(s.Signal) })
            .OrderBy(r => r.Selected ? 0 : 1)
            .ToList();
        ChannelList.ItemsSource = rows;
    }

    private static string Format(double seconds) => seconds.ToString("0.000", CultureInfo.InvariantCulture);

    private static bool TryRead(TextBox box, out double value) =>
        double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string Clean(string name) => string.Join("_", name.Split(Path.GetInvalidFileNameChars()));

    private void SetText(TextBox box, double value)
    {
        updating = true;
        box.Text = Format(value);
        updating = false;
    }

    private void FromBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!updating && TryRead(FromBox, out var from) && TryRead(DurationBox, out var duration))
            SetText(ToBox, from + duration);
    }

    private void DurationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!updating && TryRead(FromBox, out var from) && TryRead(DurationBox, out var duration))
            SetText(ToBox, from + duration);
    }

    private void ToBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!updating && TryRead(FromBox, out var from) && TryRead(ToBox, out var to))
            SetText(DurationBox, to - from);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = FolderBox.Text };
        if (dialog.ShowDialog(this) == true)
            FolderBox.Text = dialog.FolderName;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!TryRead(FromBox, out var from) || !TryRead(ToBox, out var to))
        {
            StatusText.Text = "Start and End must be numbers in seconds.";
            return;
        }

        var channels = rows.Where(r => r.Selected).Select(r => r.Signal).Distinct().ToArray();
        if (channels.Length == 0)
        {
            StatusText.Text = "Pick at least one channel.";
            return;
        }

        if (from > to)
            (from, to) = (to, from);

        await Save(channels, session.TimeStart.AddSeconds(from), session.TimeStart.AddSeconds(to));
    }

    private async void ExportFull_Click(object sender, RoutedEventArgs e) =>
        await Save(null, null, null);

    private async Task Save(string[]? channels, DateTime? from, DateTime? to)
    {
        var name = Clean(NameBox.Text.Trim());
        if (name.Length == 0)
        {
            StatusText.Text = "Enter a file name.";
            return;
        }
        if (!name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            name += ".csv";

        if (!Directory.Exists(FolderBox.Text))
        {
            StatusText.Text = "That location doesn't exist.";
            return;
        }

        var path = Path.Combine(FolderBox.Text, name);
        if (File.Exists(path) && MessageBox.Show(this, $"{name} already exists. Replace it?", "Export CSV",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        StatusText.Text = "Exporting...";
        var bytes = await api.ExportCsv(session.SessionID, channels, from, to);
        if (bytes is null)
        {
            StatusText.Text = "Couldn't get the data. Is the server connected?";
            return;
        }

        await File.WriteAllBytesAsync(path, bytes);
        lastFolder = FolderBox.Text;
        StatusText.Text = $"Saved {bytes.Length / 1024} KB to {path}";
    }
}
