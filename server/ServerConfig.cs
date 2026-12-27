using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhasmoServer;

/// <summary>
/// Port and HTTPS certificate. The certificate is created on first start and kept in the data folder. There is no access
/// key: anyone with the mod and the address can play.
/// Everything runs on one port number: SERVER_PORT (set by Pelican), or 16311. TCP for everything, UDP for voice chat.
/// The ready-made programs also read settings.txt (the environment variables win) and keep their data next to themselves.
/// </summary>
public sealed class ServerConfig
{
    public int Port { get; }

    public string DataDir { get; }
    public X509Certificate2 Certificate { get; }

    /// <summary>The address friends elsewhere use, without the port. Null when nobody filled it in.</summary>
    public string? PublicAddress { get; }

    /// <summary>What players type into the mod: address:port.</summary>
    public string Address => $"{PublicAddress ?? "<address>"}:{Port}";

    /// <summary>The settings the game asks for. It is copied from the default when missing.</summary>
    public string RemoteConfigFile { get; }

    public ServerConfig()
    {
        (int? Port, string? Address) settings = ReadyMade.Active ? ReadyMade.Settings() : default;

        string port = Text("SERVER_PORT") ?? settings.Port?.ToString() ?? "16311";
        Port = int.TryParse(port, out int number) && number is > 0 and < 65536 ? number : throw new StartException($"SERVER_PORT is not a port: {port}");
        PublicAddress = Text("PUBLIC_ADDRESS") ?? settings.Address;

        DataDir = Environment.GetEnvironmentVariable("DATA_DIR") ?? (ReadyMade.Active ? Path.Combine(ReadyMade.Folder, "data") : "data");
        if (ReadyMade.Active) CheckWritable(DataDir);
        Directory.CreateDirectory(DataDir);
        RemoteConfigFile = Environment.GetEnvironmentVariable("REMOTE_CONFIG")
            ?? Path.Combine(ReadyMade.Active ? DataDir : AppContext.BaseDirectory, "remote-config.json");

        string certFile = Path.Combine(DataDir, "server.pfx");
        if (!File.Exists(certFile)) WritePrivate(certFile, CreateCertificate());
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

    private static string? Text(string name) => Environment.GetEnvironmentVariable(name) is { } v && v.Trim() != "" ? v.Trim() : null;

    private static void WritePrivate(string path, byte[] content)
    {
        File.WriteAllBytes(path, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static byte[] CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=phasmo-private-server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return cert.Export(X509ContentType.Pfx);
    }
}
