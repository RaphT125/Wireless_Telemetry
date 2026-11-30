using System.ComponentModel;
using System.Windows;

namespace Telemetry.Client;

public partial class ConnectWindow : Window
{
    public ConnectWindow()
    {
        Theme.Set(false);
        InitializeComponent();
    }

    private bool TryReadPort(out int port)
    {
        if (int.TryParse(PortBox.Text.Trim(), out port) && port is > 0 and < 65536)
            return true;

        StatusText.Text = "Port must be a number between 1 and 65535.";
        return false;
    }

    private void SetBusy(bool busy)
    {
        StartButton.IsEnabled = !busy;
        ConnectButton.IsEnabled = !busy;
    }

    private void Open(string url, IReadOnlyList<string>? hosting)
    {
        new MainWindow(url, hosting).Show();
        Close();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0)
        {
            StatusText.Text = "Enter a DNS name or IP.";
            return;
        }
        if (!TryReadPort(out var port))
            return;

        var url = $"http://{host}:{port}/";
        SetBusy(true);
        StatusText.Text = $"Connecting to {host}:{port}...";

        if (await new ClientApi(url).Health())
        {
            Open(url, null);
            return;
        }

        StatusText.Text = $"Can't reach {host}:{port}. Is the server running and WireGuard connected?";
        SetBusy(false);
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadPort(out var port))
            return;

        var url = $"http://localhost:{port}/";
        var apiUp = await new ClientApi(url).Health();
        var receiverUp = ServerHost.ReceiverRunning();

        if (apiUp && receiverUp)
        {
            Open(url, ServerHost.Addresses(port));
            return;
        }

        var login = new PostgresLoginWindow { Owner = this };
        if (login.ShowDialog() != true)
            return;

        SetBusy(true);
        try
        {
            if (!receiverUp)
            {
                StatusText.Text = "Waiting for admin approval to start the receiver...";
                await ServerHost.StartReceiver(login.Password, port);
            }

            if (!apiUp)
            {
                StatusText.Text = "Starting the API (the first start can take a minute)...";
                var api = ServerHost.StartApi(login.ConnectionString, port);
                if (!await ServerHost.WaitForApi(api, url))
                {
                    StatusText.Text = "The API didn't start. Check its console window for the error.";
                    SetBusy(false);
                    return;
                }
            }

            Open(url, ServerHost.Addresses(port));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            StatusText.Text = "Admin was declined, so the receiver wasn't started.";
            SetBusy(false);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            SetBusy(false);
        }
    }
}
