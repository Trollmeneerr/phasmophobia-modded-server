using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using PhasmoServer.Security;

namespace PhasmoServer;

/// <summary>
/// What only the ready-made programs do (see build.cmd): files next to the program, a start screen and
/// readable errors. Docker and Pelican builds don't use any of it.
/// </summary>
public static class ReadyMade
{
#if READY_MADE
    public static readonly bool Active = true;
#else
    public static readonly bool Active = false;
#endif

    public static string Version => typeof(ReadyMade).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    /// <summary>The folder the program is in, whatever the current folder is.</summary>
    public static string Folder => AppContext.BaseDirectory;

    /// <summary>Port and address from settings.txt, which versions before 0.9.2 used, or null. Only read when there is no .env yet.</summary>
    public static Dictionary<string, string>? OldSettings()
    {
        string file = Path.Combine(Folder, "settings.txt");
        if (!File.Exists(file)) return null;
        var old = new Dictionary<string, string>();
        foreach (string line in File.ReadAllLines(file))
        {
            string[] parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || parts[1] == "") continue;
            if (parts[0].Equals("port", StringComparison.OrdinalIgnoreCase)) old[EnvFile.Port] = parts[1];
            else if (parts[0].Equals("address", StringComparison.OrdinalIgnoreCase)) old[EnvFile.Address] = parts[1];
        }
        return old;
    }

    /// <summary>The text of a default file that is built into the program.</summary>
    public static Stream Resource(string name) => typeof(ReadyMade).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidOperationException($"Not built into the program: {name}");

    public static string StartScreen(ServerConfig config, Access access)
    {
        int port = config.Port;
        // The invite has the password in it, so it is only for the window and never for a log file.
        bool window = !Console.IsOutputRedirected;
        string Shown(string address) => window ? access.Invite($"{address}:{port}") : $"{address}:{port}";
        var text = new StringBuilder();
        text.AppendLine().AppendLine($"  Phasmophobia Private Server {Version} is running.").AppendLine();
        text.AppendLine("  Paste the whole line in the launcher as the server address:").AppendLine();
        text.AppendLine($"    Playing on this PC:           {Shown("127.0.0.1")}");
        string[] local = LocalAddresses();
        if (local.Length == 0) text.AppendLine("    Friends in the same house:    no network found on this PC");
        for (int i = 0; i < local.Length; i++)
            text.AppendLine($"    {(i == 0 ? "Friends in the same house:" : "                          ")}    {Shown(local[i])}");
        text.AppendLine($"    Friends somewhere else:       {Shown(config.PublicAddress ?? "YOUR-PUBLIC-ADDRESS")}");
        text.AppendLine().AppendLine(access.Open
            ? "  There is NO PASSWORD: anyone with the address can join. Set SERVER_PASSWORD in the settings."
            : window ? "  The part after # is your password and the server's code. Only give it to people who may join."
            : "  Players also need the password, which is in the settings file.");
        text.AppendLine().AppendLine($"  For friends somewhere else, open TCP and UDP port {port} in your router, to this PC.");
        text.AppendLine("  If your firewall asks, allow this program.").AppendLine();
        text.AppendLine($"  Settings: {config.SettingsFile}");
        text.AppendLine($"  Data:     {Path.GetFullPath(config.DataDir)}");
        text.AppendLine().Append("  Keep this window open while you play. Press Ctrl+C to stop.");
        return text.ToString();
    }

    /// <summary>This PC's own IPv4 addresses. Those of adapters with a router first and alone, so virtual ones stay out.</summary>
    private static string[] LocalAddresses()
    {
        try
        {
            var all = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(n => n.GetIPProperties())
                .SelectMany(p => p.UnicastAddresses.Select(a => (a.Address, Router: p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)))))
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address) && !a.Address.ToString().StartsWith("169.254."))
                .ToArray();
            var routed = all.Where(a => a.Router).ToArray();
            var found = routed.Length > 0 ? routed : all;
            // A home network's own numbers, when there are any: that leaves VPN programs out.
            var home = found.Where(a => IsHome(a.Address)).ToArray();
            return [.. (home.Length > 0 ? home : found).Select(a => a.Address.ToString()).Distinct()];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static bool IsHome(IPAddress address) =>
        address.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..];

    /// <summary>
    /// Windows lets two programs listen on one port when one of them takes only some of its addresses. The server would
    /// seem to run while players reach the other program, so that is looked for first.
    /// </summary>
    public static void CheckPortFree(int port)
    {
        bool taken;
        try
        {
            taken = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == port);
        }
        catch (NetworkInformationException)
        {
            return; // starting the server still finds most cases
        }
        if (taken) throw new StartException(InUse(port));
    }

    private static string InUse(int? port) =>
        $"Port {port} is already in use. Is the server already running?\nClose the other program, or choose another port in .env.";

    /// <summary>Says in plain words why the server didn't start, or stopped.</summary>
    public static void ShowError(Exception error, int? port)
    {
        SocketError? socket = null;
        bool inUse = false;
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            if (e is SocketException s) socket = s.SocketErrorCode;
            inUse |= e.GetType().Name == "AddressInUseException";
        }
        if (inUse) socket = SocketError.AddressAlreadyInUse;

        string message = error switch
        {
            StartException => error.Message,
            _ when socket == SocketError.AddressAlreadyInUse => InUse(port),
            _ when socket == SocketError.AccessDenied =>
                $"This PC doesn't allow port {port}. Choose another port in .env, for example 16311.",
            UnauthorizedAccessException or IOException =>
                $"A file can't be read or written: {error.Message}\nPut the server in a folder of your own, for example in your Documents.",
            System.Security.Cryptography.CryptographicException =>
                $"The certificate (server.pfx in the data folder) can't be used: {error.Message}\nDelete server.pfx to make a new one. Everyone then needs a new invite.",
            _ => error.ToString()
        };
        Console.Error.WriteLine();
        Console.Error.WriteLine("The server could not run.");
        Console.Error.WriteLine(message);
    }

    /// <summary>Keeps the window of a double-clicked program open. Does nothing for services, scripts and pipes.</summary>
    public static void WaitForKey()
    {
        if (Console.IsInputRedirected || !Environment.UserInteractive) return;
        Console.Error.WriteLine();
        Console.Error.WriteLine("Press a key to close.");
        try
        {
            Console.ReadKey(true);
        }
        catch (InvalidOperationException)
        {
            // No console after all.
        }
    }
}

/// <summary>A reason not to start that is already in plain words.</summary>
public sealed class StartException(string message) : Exception(message);

/// <summary>Only the message, without the category lines of the normal console log.</summary>
public sealed class PlainLog() : ConsoleFormatter("plain")
{
    public override void Write<TState>(in LogEntry<TState> entry, IExternalScopeProvider? scopes, TextWriter output)
    {
        if (entry.LogLevel >= LogLevel.Error) output.Write("Error: ");
        else if (entry.LogLevel == LogLevel.Warning) output.Write("Warning: ");
        output.WriteLine(entry.Formatter(entry.State, entry.Exception));
        if (entry.Exception != null) output.WriteLine(entry.Exception);
    }
}
