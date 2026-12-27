using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PhasmoServer.Security;

namespace PhasmoServer;

/// <summary>
/// Port and HTTPS certificate. The certificate is created on first start and kept in the data folder.
/// Everything runs on one port number: SERVER_PORT (set by Pelican), or 16311. TCP for everything, UDP for voice chat.
/// The settings are in .env (see EnvFile). The ready-made programs keep it and their data next to themselves.
/// </summary>
public sealed class ServerConfig
{
    public int Port { get; }

    public string DataDir { get; }
    public X509Certificate2 Certificate { get; }

    /// <summary>The address friends elsewhere use, without the port. Null when nobody filled it in.</summary>
    public string? PublicAddress { get; }

    /// <summary>What players need to join, or null: then anyone can.</summary>
    public string? Password { get; }

    public string SettingsFile { get; }

    /// <summary>What players type into the mod: address:port.</summary>
    public string Address => $"{PublicAddress ?? "<address>"}:{Port}";

    /// <summary>The settings the game asks for. It is copied from the default when missing.</summary>
    public string RemoteConfigFile { get; }

    public ServerConfig()
    {
        DataDir = Environment.GetEnvironmentVariable("DATA_DIR") ?? (ReadyMade.Active ? Path.Combine(ReadyMade.Folder, "data") : "data");
        if (ReadyMade.Active) CheckWritable(DataDir);
        Directory.CreateDirectory(DataDir);
        RemoteConfigFile = Environment.GetEnvironmentVariable("REMOTE_CONFIG")
            ?? Path.Combine(ReadyMade.Active ? DataDir : AppContext.BaseDirectory, "remote-config.json");

        string certFile = Path.Combine(DataDir, "server.pfx");
        Dictionary<string, string>? old = ReadyMade.Active ? ReadyMade.OldSettings() : null;
        EnvFile env = EnvFile.Open(ReadyMade.Active ? ReadyMade.Folder : DataDir, DataDir, File.Exists(certFile) || old != null, old);
        SettingsFile = Path.GetFullPath(env.Path);

        string port = env[EnvFile.Port] ?? "16311";
        Port = int.TryParse(port, out int number) && number is > 0 and < 65536 ? number : throw new StartException($"SERVER_PORT must be a number from 1 to 65535, not {port}");
        PublicAddress = env[EnvFile.Address] is { } address ? HostOf(address) : null;
        Password = env[EnvFile.Password];
        if (Password != null && Access.Problem(Password) is { } problem) throw new StartException(problem);

        if (!File.Exists(certFile)) EnvFile.WritePrivate(certFile, CreateCertificate());
        Certificate = X509CertificateLoader.LoadPkcs12FromFile(certFile, null);
    }

    /// <summary>Found out at the start, not when the first badge or map has to be saved.</summary>
    private static void CheckWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            using var probe = new FileStream(Path.Combine(folder, $"write-test-{Environment.ProcessId}.tmp"), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StartException($"Can't write in the data folder: {Path.GetFullPath(folder)}\nPut the server in a folder of your own, for example in your Documents.\n({ex.Message})");
        }
    }

    private static string HostOf(string address) => Uri.CheckHostName(address) switch
    {
        UriHostNameType.Dns or UriHostNameType.IPv4 => address,
        UriHostNameType.IPv6 => $"[{address.Trim('[', ']')}]",
        // Only shown to the owner, so a server that already ran with something else goes on.
        _ when !ReadyMade.Active => address,
        _ => throw new StartException("PUBLIC_ADDRESS must be only an IP or domain name, without http:// and without a port, for example play.example.com")
    };

    private static byte[] CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=phasmo-private-server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return cert.Export(X509ContentType.Pfx);
    }
}
