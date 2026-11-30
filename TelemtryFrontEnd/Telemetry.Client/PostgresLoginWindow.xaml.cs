using System.Windows;
using Npgsql;

namespace Telemetry.Client;

public partial class PostgresLoginWindow : Window
{
    public string Password { get; private set; } = "";
    public string ConnectionString { get; private set; } = "";

    public PostgresLoginWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PasswordInput.Focus();
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = "localhost",
            Port = 5432,
            Database = "telemetry",
            Username = "postgres",
            Password = PasswordInput.Password,
            Timeout = 5
        };

        LoginButton.IsEnabled = false;
        StatusText.Text = "";
        try
        {
            await using var conn = new NpgsqlConnection(builder.ConnectionString);
            await conn.OpenAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex is PostgresException { SqlState: "28P01" }
                ? "Wrong password."
                : $"Couldn't log in: {ex.Message}";
            LoginButton.IsEnabled = true;
            return;
        }

        Password = PasswordInput.Password;
        ConnectionString = builder.ConnectionString;
        DialogResult = true;
    }
}
