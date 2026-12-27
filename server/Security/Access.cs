using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PhasmoServer.Security;

public enum Entry : byte { Fine = 1, WrongPassword = 2, TooManyTries = 3 }

/// <summary>
/// Who may come in. The mod sends a hash of the password, and only through TLS. The invite also has a code made from the
/// server's certificate, so the mod knows that it talks to this server before it sends anything.
/// </summary>
public sealed class Access
{
    /// <summary>32 characters without l, o, 0 and 1.</summary>
    public const string Letters = "abcdefghijkmnpqrstuvwxyz23456789";
    public const string Header = "X-Server-Key";
    public const int KeySize = 32;
    private const int CodeLength = 20, MostAddresses = 10_000;
    // At home or behind a proxy many players can share one address, so a guesser there must not lock them out quickly.
    private const int WrongPerMinute = 20, WrongPerMinuteNear = 200;

    private readonly byte[]? _key;
    private readonly string? _password;
    private readonly ILogger<Access> _log;
    private readonly object _counting = new();
    private readonly Dictionary<IPAddress, int> _wrong = [];
    private long _minute = Environment.TickCount64;

    public Access(ServerConfig config, ILogger<Access> log)
    {
        _log = log;
        _password = config.Password;
        if (_password != null) _key = SHA256.HashData(Encoding.UTF8.GetBytes("phasmo-server-password:" + _password));
        Code = CodeOf(config.Certificate);
    }

    /// <summary>Without a password anyone may come in, also with a mod from before 0.9.2.</summary>
    public bool Open => _key == null;

    /// <summary>What players can check this server by.</summary>
    public string Code { get; }

    /// <summary>What players paste as the server address. It has the password in it: never log it.</summary>
    public string Invite(string address) => $"{address}#{_password}.{Code}";

    public static string? Problem(string password) =>
        password.Length is < 8 or > 64 || !password.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? "SERVER_PASSWORD must have 8 to 64 letters, digits, - or _" : null;

    public Entry Check(ReadOnlySpan<byte> key, IPAddress? from)
    {
        if (_key == null) return Entry.Fine;
        IPAddress who = Group(from);
        lock (_counting)
        {
            long now = Environment.TickCount64;
            if (now - _minute >= 60_000)
            {
                _wrong.Clear();
                _minute = now;
            }
            int wrong = _wrong.GetValueOrDefault(who), most = Near(who) ? WrongPerMinuteNear : WrongPerMinute;
            // Not looked at any more, so an answer says nothing about a guess.
            if (wrong >= most || wrong == 0 && _wrong.Count >= MostAddresses) return Entry.TooManyTries;
            if (CryptographicOperations.FixedTimeEquals(key, _key)) return Entry.Fine;
            _wrong[who] = wrong + 1;
            if (wrong == 0) _log.LogWarning("Wrong or no password from {Address}", who);
            else if (wrong + 1 == most) _log.LogWarning("Too many wrong passwords from {Address}, refusing it for a minute", who);
            return Entry.WrongPassword;
        }
    }

    public Entry Check(string? hex, IPAddress? from)
    {
        if (_key == null) return Entry.Fine;
        byte[] key = hex is { Length: 2 * KeySize } && hex.All(char.IsAsciiHexDigit) ? Convert.FromHexString(hex) : [];
        return Check(key, from);
    }

    /// <summary>One home has many IPv6 addresses, which all start with the same 8 bytes.</summary>
    private static IPAddress Group(IPAddress? from)
    {
        if (from == null) return IPAddress.None;
        if (from.IsIPv4MappedToIPv6) return from.MapToIPv4();
        if (from.AddressFamily != AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(from)) return from;
        byte[] bytes = from.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }

    private static bool Near(IPAddress a) => IPAddress.IsLoopback(a)
        || a.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _] or [100, >= 64 and <= 127, _, _];

    /// <summary>The first 100 bits of the certificate's SHA-256. PrivateServer/mod/Secure/Invite.cs does the same.</summary>
    private static string CodeOf(X509Certificate2 certificate)
    {
        byte[] hash = SHA256.HashData(certificate.RawData);
        var code = new char[CodeLength];
        for (int i = 0; i < CodeLength; i++)
        {
            int value = 0;
            for (int bit = i * 5; bit < i * 5 + 5; bit++) value = value << 1 | hash[bit / 8] >> 7 - bit % 8 & 1;
            code[i] = Letters[value];
        }
        return new string(code);
    }
}
