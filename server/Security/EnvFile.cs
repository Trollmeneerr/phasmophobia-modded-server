using System.Security.Cryptography;

namespace PhasmoServer.Security;

/// <summary>
/// The settings in .env: next to the ready-made program, otherwise in the data folder. The server makes the file itself:
/// a new server gets a random password, one that already existed stays open until somebody fills a password in.
/// Never log what is in it.
/// </summary>
public sealed class EnvFile
{
    public const string Port = "SERVER_PORT", Address = "PUBLIC_ADDRESS", Password = "SERVER_PASSWORD";
    private static readonly string[] Known = [Port, Address, Password];
    private readonly Dictionary<string, string> _values = [];

    public string Path { get; }

    private EnvFile(string path) => Path = path;

    /// <summary>A real environment variable wins from the file. Null when neither has a value.</summary>
    public string? this[string name] =>
        Environment.GetEnvironmentVariable(name) is { } v && v.Trim() != "" ? v.Trim() : _values.GetValueOrDefault(name);

    /// <param name="existing">True for a server that already ran, maybe with a version from before the password.</param>
    /// <param name="old">Values of an older settings file, or null.</param>
    public static EnvFile Open(string folder, string dataFolder, bool existing, Dictionary<string, string>? old)
    {
        var file = new EnvFile(System.IO.Path.Combine(folder, ".env"));
        // Tells that there was a .env before. Then somebody deleted it, which must not open the server to everyone.
        string made = System.IO.Path.Combine(dataFolder, "env-was-made");
        try
        {
            if (!File.Exists(file.Path))
            {
                Dictionary<string, string> first = old ?? [];
                if (!existing || File.Exists(made)) first[Password] = NewPassword();
                WritePrivate(file.Path, Text(first));
            }
            if (!File.Exists(made)) File.WriteAllText(made, "");
            file.Read(File.ReadAllLines(file.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StartException($"The settings can't be read or made: {file.Path}\nPut the server in a folder of your own, for example in your Documents.\n({ex.Message})");
        }
        return file;
    }

    private void Read(string[] lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line == "" || line.StartsWith('#')) continue;
            int split = line.IndexOf('=');
            string name = split < 0 ? "" : line[..split].Trim(), value = line[(split + 1)..].Trim();
            // A typing error must not leave the server without its password. The line itself may hold the password, so it isn't shown.
            if (!Known.Contains(name)) throw new StartException($".env, line {i + 1} is wrong. Only {string.Join(", ", Known)} are known, each with = and a value. Start a line with # to leave it out.");
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0]) value = value[1..^1].Trim();
            if (_values.ContainsKey(name)) throw new StartException($".env, line {i + 1}: {name} is there twice.");
            if (value != "") _values[name] = value;
            else _values.Remove(name);
        }
    }

    /// <summary>The example with these values filled in.</summary>
    private static string Text(Dictionary<string, string> values)
    {
        using var reader = new StreamReader(ReadyMade.Resource("env-example"));
        var lines = new List<string> { "# Settings of the server. Restart the server after a change.", "# Never share this file: it holds your password. Give friends the invite instead." };
        // Everything above the first empty line of the example is about the example.
        foreach (string line in reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd().Split('\n').SkipWhile(l => l != ""))
        {
            string name = line.Split('=')[0];
            lines.Add(Known.Contains(name) ? $"{name}={values.GetValueOrDefault(name)}" : line);
        }
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    /// <summary>Sixteen characters that can't be mistaken for each other: 80 bits.</summary>
    private static string NewPassword()
    {
        string all = RandomNumberGenerator.GetString(Access.Letters, 16);
        return $"{all[..4]}-{all[4..8]}-{all[8..12]}-{all[12..]}";
    }

    /// <summary>Only for the server's own user, from the first byte on. On Windows the folder decides.</summary>
    public static void WritePrivate(string path, string text) => WritePrivate(path, System.Text.Encoding.UTF8.GetBytes(text));

    public static void WritePrivate(string path, byte[] content)
    {
        var how = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) how.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, how);
        file.Write(content);
    }
}
