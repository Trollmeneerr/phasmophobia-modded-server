using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Connections;
using PhasmoServer.Security;
using PhasmoServer.Voice;

namespace PhasmoServer.Photon;

/// <summary>
/// Lets everything share one port: the first byte of a connection tells what it is.
/// Inside TLS a mod first sends 0xFD, the version (1) and the key of the password (32), and gets one byte back (Entry).
/// After that comes Photon or voice, as without TLS. Everything else inside TLS is a web request.
/// Photon and voice without TLS are for mods from before 0.9.2, and only work on a server without a password.
/// </summary>
public static class PortSharing
{
    private const byte SecureStart = 0xFD, Version = 1;
    private const int GreetingSize = 2 + Access.KeySize;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    public static void UsePhoton(this IConnectionBuilder builder, Access access, PhotonServer photon, VoiceRelay voice) => builder.Use(next => async connection =>
    {
        if (await Peek(connection) is not { } first) return;
        if (IsGame(first))
        {
            if (access.Open) await Serve(connection, first, photon, voice, false);
        }
        else await next(connection);
    });

    /// <summary>After UseHttps: what arrives here has already been decrypted.</summary>
    public static void UseSecurePhoton(this IConnectionBuilder builder, Access access, PhotonServer photon, VoiceRelay voice) => builder.Use(next => async connection =>
    {
        if (await Peek(connection) is not { } first) return;
        if (first != SecureStart)
        {
            await next(connection);
            return;
        }
        if (await Greeting(connection) is not { } greeting || greeting[1] != Version) return;
        Entry entry = access.Check(greeting.AsSpan(2), (connection.RemoteEndPoint as IPEndPoint)?.Address);
        try
        {
            await connection.Transport.Output.WriteAsync(new[] { (byte)entry }, connection.ConnectionClosed);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return;
        }
        if (entry == Entry.Fine && await Peek(connection) is { } game && IsGame(game)) await Serve(connection, game, photon, voice, true);
    });

    private static bool IsGame(byte first) => first is 0xFB or 0xF0 or VoiceRelay.FirstTcpByte;

    private static Task Serve(ConnectionContext connection, byte first, PhotonServer photon, VoiceRelay voice, bool secure) =>
        first == VoiceRelay.FirstTcpByte ? voice.Serve(connection) : photon.Serve(connection, secure);

    /// <summary>The first byte, which stays there for whoever handles the connection. Null when nothing comes.</summary>
    private static async Task<byte?> Peek(ConnectionContext connection)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
            timeout.CancelAfter(Patience);
            ReadResult read = await connection.Transport.Input.ReadAsync(timeout.Token);
            if (read.Buffer.IsEmpty) return null;
            byte first = read.Buffer.FirstSpan[0];
            connection.Transport.Input.AdvanceTo(read.Buffer.Start);
            return first;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> Greeting(ConnectionContext connection)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
            timeout.CancelAfter(Patience);
            ReadResult read = await connection.Transport.Input.ReadAtLeastAsync(GreetingSize, timeout.Token);
            if (read.Buffer.Length < GreetingSize) return null;
            ReadOnlySequence<byte> greeting = read.Buffer.Slice(0, GreetingSize);
            byte[] copy = greeting.ToArray();
            connection.Transport.Input.AdvanceTo(greeting.End);
            return copy;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return null;
        }
    }
}
