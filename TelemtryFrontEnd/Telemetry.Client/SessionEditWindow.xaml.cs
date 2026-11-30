using System.Net.Http;
using System.Windows;
using Telemetry.Contracts;

namespace Telemetry.Client;

public partial class SessionEditWindow : Window
{
    private readonly ClientApi api;
    private readonly SessionDto session;

    public SessionDto? Updated { get; private set; }

    internal SessionEditWindow(ClientApi api, SessionDto session)
    {
        InitializeComponent();
        this.api = api;
        this.session = session;

        NameBox.Text = session.SName;
        DriverBox.Text = session.DName ?? "";
        StartText.Text = session.TimeStart.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        DurationText.Text = $"{(session.TimeEnd - session.TimeStart).TotalSeconds:0} s";
        DeviceText.Text = session.Device;
        Loaded += async (_, _) =>
        {
            NameBox.Focus();
            var tracks = await TrackItem.LoadAll(api);
            TrackBox.ItemsSource = tracks;
            TrackBox.SelectedItem = tracks.FirstOrDefault(t => t.Id == session.TrackID);
        };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            StatusText.Text = "The session needs a name.";
            return;
        }
        var driver = DriverBox.Text.Trim();
        var trackId = (TrackBox.SelectedItem as TrackItem)?.Id;

        SaveButton.IsEnabled = false;
        bool ok;
        try
        {
            ok = await api.UpdateSession(session.SessionID, new UpdateSessionRequest(name, driver, trackId));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ok = false;
        }

        if (!ok)
        {
            StatusText.Text = "Couldn't save. Is the server connected?";
            SaveButton.IsEnabled = true;
            return;
        }

        Updated = session with { SName = name, DName = driver.Length == 0 ? null : driver, TrackID = trackId ?? session.TrackID };
        DialogResult = true;
    }
}
