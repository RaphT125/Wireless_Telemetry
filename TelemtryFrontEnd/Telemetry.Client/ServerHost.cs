using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Telemetry.Client;

internal static class ServerHost
{
    public const int ReceiverPort = 5005;
    public const int WireGuardPort = 51820;
    public const string TunnelAddress = "10.8.0.1";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CMakeLists.txt")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Couldn't find the Wireless_Telemetry folder above the app.");
    }

    private static string ReceiverExe()
    {
        var root = RepoRoot();
        foreach (var build in new[] { "cmake-build-debug", "cmake-build-release" })
        {
            var exe = Path.Combine(root, build, "telemetry_service.exe");
            if (File.Exists(exe))
                return exe;
        }
        throw new FileNotFoundException("telemetry_service.exe wasn't found in cmake-build-debug. Build it in CLion first.");
    }

    private static string ApiDir()
    {
        var dir = Path.Combine(RepoRoot(), "TelemtryFrontEnd", "Telemetry.Api");
        return Directory.Exists(dir) ? dir : throw new DirectoryNotFoundException($"Couldn't find {dir}.");
    }

    public static bool ReceiverRunning() => Process.GetProcessesByName("telemetry_service").Length > 0;

    public static async Task StartReceiver(string password, int apiPort)
    {
        var exe = ReceiverExe();
        var exeDir = Path.GetDirectoryName(exe)!;
        var pipeName = "telemetry-" + Guid.NewGuid().ToString("N");

        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);

        var script = string.Join(" & ",
            "title Telemetry receiver",
            Rule($"Telemetry API TCP {apiPort}", "TCP", apiPort),
            Rule($"Telemetry receiver UDP {ReceiverPort}", "UDP", ReceiverPort),
            Rule($"Telemetry WireGuard UDP {WireGuardPort}", "UDP", WireGuardPort),
            $"cd /d \"{exeDir}\"",
            $"\"{exe}\" {ReceiverPort} --password-pipe {pipeName}");

        Process.Start(new ProcessStartInfo("cmd.exe", $"/s /k \"{script}\"")
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = exeDir
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(password);
        await pipe.WriteAsync(bytes);
        await pipe.FlushAsync();
        Array.Clear(bytes);
        await Task.Run(pipe.WaitForPipeDrain);
    }

    private static string Rule(string name, string protocol, int port) =>
        $"(netsh advfirewall firewall show rule name=\"{name}\" >nul 2>&1 || netsh advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol={protocol} localport={port} >nul)";

    public static Process StartApi(string connectionString, int port)
    {
        var dir = ApiDir();
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            WorkingDirectory = dir
        };
        foreach (var arg in new[] { "run", "--project", dir, "--no-launch-profile", "--", "--urls", $"http://0.0.0.0:{port}" })
            psi.ArgumentList.Add(arg);
        psi.Environment["ConnectionStrings__Telemetry"] = connectionString;
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";

        return Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start dotnet.");
    }

    public static async Task<bool> WaitForApi(Process api, string url)
    {
        var client = new ClientApi(url);
        for (var i = 0; i < 120; i++)
        {
            if (api.HasExited)
                return false;
            if (await client.Health())
                return true;
            await Task.Delay(1000);
        }
        return false;
    }

    public static List<string> Addresses(int port)
    {
        var list = new List<string> { $"WireGuard  {TunnelAddress}:{port}" };
        list.AddRange(NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.Address.ToString() != TunnelAddress)
                .Select(a => $"{n.Name}  {a.Address}:{port}")));
        return list;
    }
}
