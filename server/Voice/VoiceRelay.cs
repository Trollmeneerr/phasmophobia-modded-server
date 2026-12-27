using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using PhasmoServer.Photon;

namespace PhasmoServer.Voice;

/// <summary>
/// Voice chat. Passes voice packets on to the other players in the same room, and never looks inside the sound.
///
/// A player in a room raises Photon event 152 and gets a random token back. With that token the mod says hello over UDP
/// (same port number as the server), or over TCP on the normal port when UDP doesn't get through. Only then do its
/// packets count, and only for that room. Mods without voice never ask, so nothing changes for them.
///
/// Packets (numbers little endian):
///   hello  mod to server   1, token (16), stamp (4)        every few seconds; also keeps the connection open
///   hello  server to mod   2, stamp (4)
///   voice  mod to server   3, channel (1), sequence (2), sound
///   voice  server to mod   3, channel (1), sequence (2), actor (4), sound
/// Version 2 is for mods that play through TLS. They get a key with their token, and every packet is encrypted with it
/// (see VoiceSeal). The server opens a packet and seals it again for each listener, so it can still hear the sound:
///   hello  mod to server   5, token (16), counter (8), [stamp (4)], tag (16)
///   hello  server to mod   6, counter (8), [stamp (4)], tag (16)
///   voice  mod to server   7, counter (8), [channel (1), sequence (2), sound], tag (16)
///   voice  server to mod   8, counter (8), [channel (1), sequence (2), actor (4), sound], tag (16)
/// Over TCP the connection starts with the byte 0xFC, and every packet has its length (2) in front.
/// </summary>
public sealed class VoiceRelay(ServerConfig config, ILogger<VoiceRelay> log) : BackgroundService
{
    public const byte EventCode = 152, FirstTcpByte = 0xFC;
    public const int MaxSound = 320;

    private const byte Hello = 1, HelloReply = 2, Voice = 3, Version = 1, SealedVersion = 2;
    private const int TokenSize = 16, HelloSize = 1 + TokenSize + 4, VoiceHead = 4, RelayHead = 8;
    private const int SealedHelloSize = 1 + TokenSize + VoiceSeal.Extra + 4;
    private const int MaxPacket = VoiceHead + MaxSound + VoiceSeal.Extra;
    private const double PacketsPerSecond = 75, Burst = 50; // a talking player sends 50 per second
    private const int TcpBacklog = 50, MaxWaitingTcp = 32;
    private static readonly TimeSpan TcpIdle = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, VoiceSession> _tokens = new();
    private readonly ConcurrentDictionary<SocketAddress, VoiceSession> _addresses = new();
    private readonly ConcurrentDictionary<Room, VoiceSession[]> _rooms = new();
    private readonly object _change = new();
    private Socket? _udp;
    private int _waitingTcp;

    // ---- who takes part ----

    /// <summary>A player's mod asks for voice. Asking again gives a new token and ends the old one.</summary>
    /// <param name="version">What the mod asks for. Without TLS a key would be readable, so then there is only version 1.</param>
    public void Open(PhotonPeer peer, int version)
    {
        if (peer.Room is not { } room || peer.Actor is not { } actor) return;
        Close(peer);
        var token = new Guid(RandomNumberGenerator.GetBytes(TokenSize));
        byte[]? key = peer.Secure && version >= SealedVersion ? RandomNumberGenerator.GetBytes(VoiceSeal.KeySize) : null;
        var session = new VoiceSession(token, room, actor.Number, Burst, key == null ? null : new VoiceSeal(key));
        lock (_change) _rooms[room] = [.. _rooms.GetValueOrDefault(room) ?? [], session];
        _tokens[token] = session;
        peer.Voice = session;
        byte[] answer = key == null ? [Version, .. token.ToByteArray()] : [SealedVersion, .. token.ToByteArray(), .. key];
        peer.SendEvent(EventCode, new() { [254] = Gp.Int(actor.Number), [245] = Gp.Bytes(answer) });
    }

    /// <summary>Call when a player leaves the room.</summary>
    public void Close(PhotonPeer peer)
    {
        if (peer.Voice is not { } session) return;
        peer.Voice = null;
        _tokens.TryRemove(session.Token, out _);
        lock (_change)
        {
            session.Closed = true;
            VoiceSession[] left = _rooms.GetValueOrDefault(session.Room)?.Where(s => s != session).ToArray() ?? [];
            if (left.Length == 0) _rooms.TryRemove(session.Room, out _);
            else _rooms[session.Room] = left;
            if (session.Address is { } address) _addresses.TryRemove(new(address, session));
            session.Tcp?.Writer.TryComplete();
        }
    }

    /// <summary>Remembers where a player's packets come from now: the last hello wins.</summary>
    private void Bind(VoiceSession session, SocketAddress? address, Channel<byte[]>? tcp)
    {
        if (tcp != null ? session.Tcp == tcp : session.Tcp == null && address!.Equals(session.Address)) return;
        lock (_change)
        {
            if (session.Closed) return;
            if (session.Address is { } old) _addresses.TryRemove(new(old, session));
            if (session.Tcp != tcp) session.Tcp?.Writer.TryComplete();
            session.Tcp = tcp;
            session.Address = null;
            if (address != null)
            {
                var copy = new SocketAddress(address.Family, address.Size);
                address.Buffer.Span[..address.Size].CopyTo(copy.Buffer.Span);
                session.Address = copy;
                _addresses[copy] = session;
            }
        }
        log.LogInformation("Voice: player {Actor} in room {Room} connected over {Way}", session.Actor, session.Room.Name, tcp != null ? "TCP" : "UDP");
    }

    /// <summary>The player who says hello, with the answer. Null for anything else, and for a sealed hello that was changed or repeated.</summary>
    private VoiceSession? Greet(ReadOnlySpan<byte> packet, out byte[] reply)
    {
        reply = [];
        if (packet.Length is not (HelloSize or SealedHelloSize) || packet[0] is not (Hello or VoiceSeal.Hello)) return null;
        if (_tokens.GetValueOrDefault(new Guid(packet.Slice(1, TokenSize))) is not { } session) return null;
        Span<byte> stamp = stackalloc byte[4];
        if (session.Seal is { } seal)
        {
            if (packet[0] != VoiceSeal.Hello || !seal.Open(packet, 1 + TokenSize, stamp)) return null;
            reply = new byte[1 + VoiceSeal.Extra + 4];
            reply[0] = VoiceSeal.HelloReply;
            seal.Close(reply, 1, stamp);
        }
        else
        {
            if (packet[0] != Hello) return null;
            reply = [HelloReply, .. packet.Slice(1 + TokenSize, 4)];
        }
        return session;
    }

    // ---- sound ----

    /// <summary>Sends one voice packet to everyone else in the room. Packets that are too big or too many are dropped.</summary>
    private void Relay(VoiceSession from, scoped ReadOnlySpan<byte> packet)
    {
        if (!from.Allow(PacketsPerSecond, Burst)) return;
        Span<byte> opened = stackalloc byte[VoiceHead + MaxSound];
        if (from.Seal is { } sealing)
        {
            int size = packet.Length - 1 - VoiceSeal.Extra;
            if (packet[0] != VoiceSeal.Voice || size is < VoiceHead - 1 or > VoiceHead - 1 + MaxSound || !sealing.Open(packet, 1, opened.Slice(1, size))) return;
            opened[0] = Voice;
            packet = opened[..(1 + size)];
        }
        if (packet.Length is < VoiceHead or > VoiceHead + MaxSound || packet[0] != Voice || packet[1] > 1) return;
        if (!_rooms.TryGetValue(from.Room, out VoiceSession[]? room)) return;

        Span<byte> relayed = stackalloc byte[RelayHead + MaxSound];
        packet[..VoiceHead].CopyTo(relayed);
        BinaryPrimitives.WriteInt32LittleEndian(relayed[VoiceHead..], from.Actor);
        packet[VoiceHead..].CopyTo(relayed[RelayHead..]);
        relayed = relayed[..(packet.Length + RelayHead - VoiceHead)];

        byte[]? shared = null; // one copy for all TCP players without a key
        Span<byte> closed = stackalloc byte[relayed.Length + VoiceSeal.Extra];
        foreach (VoiceSession to in room)
        {
            if (to == from) continue;
            if (to.Seal is { } seal)
            {
                if (to.Tcp == null && to.Address == null) continue;
                closed[0] = VoiceSeal.Relayed;
                seal.Close(closed, 1, relayed[1..]);
                if (to.Tcp is { } own) own.Writer.TryWrite(closed.ToArray());
                else if (to.Address is { } place) SendUdp(closed, place);
                continue;
            }
            if (to.Tcp is { } tcp) tcp.Writer.TryWrite(shared ??= relayed.ToArray());
            else if (to.Address is { } address) SendUdp(relayed, address);
        }
    }

    private void SendUdp(ReadOnlySpan<byte> packet, SocketAddress to)
    {
        try
        {
            _udp?.SendTo(packet, SocketFlags.None, to);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Lost packets are normal for UDP.
        }
    }

    // ---- UDP ----

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            _udp = OpenUdp(config.Port);
        }
        catch (SocketException ex)
        {
            log.LogWarning("Voice: UDP port {Port} can't be used ({Error}), so voice goes over TCP", config.Port, ex.Message);
            return;
        }

        using Socket udp = _udp;
        var buffer = new byte[2048];
        var from = new SocketAddress(udp.AddressFamily);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                int size = await udp.ReceiveFromAsync(buffer, SocketFlags.None, from, stop);
                if (_addresses.TryGetValue(from, out VoiceSession? known) && size > 0 && buffer[0] is (Voice or VoiceSeal.Voice))
                {
                    Relay(known, buffer.AsSpan(0, size));
                }
                else if (Greet(buffer.AsSpan(0, size), out byte[] reply) is { } session)
                {
                    Bind(session, from, null);
                    SendUdp(reply, from);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                // For example a packet that was too big, or a player whose port has closed.
            }
        }
    }

    private static Socket OpenUdp(int port)
    {
        bool v6 = Socket.OSSupportsIPv6;
        var udp = new Socket(v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (v6) udp.DualMode = true;
            // Windows otherwise reports a player's closed port as an error on this socket.
            if (OperatingSystem.IsWindows()) udp.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            udp.Bind(new IPEndPoint(v6 ? IPAddress.IPv6Any : IPAddress.Any, port));
            return udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }

    // ---- TCP ----

    /// <summary>A connection that started with 0xFC.</summary>
    public async Task Serve(ConnectionContext connection)
    {
        VoiceSession? session = null;
        var outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(TcpBacklog) { FullMode = BoundedChannelFullMode.DropOldest });
        Task writer = Task.CompletedTask;
        bool waiting = Interlocked.Increment(ref _waitingTcp) <= MaxWaitingTcp;
        try
        {
            if (!waiting) return;
            var stream = connection.Transport.Input.AsStream(leaveOpen: true);
            var buffer = new byte[MaxPacket];
            await stream.ReadExactlyAsync(buffer.AsMemory(0, 1), connection.ConnectionClosed);
            writer = WriteTcp(connection.Transport.Output, outgoing.Reader, connection);
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
                timeout.CancelAfter(TcpIdle);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, 2), timeout.Token);
                int size = BinaryPrimitives.ReadUInt16LittleEndian(buffer);
                if (size is 0 or > MaxPacket) return;
                await stream.ReadExactlyAsync(buffer.AsMemory(0, size), timeout.Token);

                if (buffer[0] is Hello or VoiceSeal.Hello)
                {
                    if (Greet(buffer.AsSpan(0, size), out byte[] reply) is not { } found || session != null && session != found) return;
                    if (session == null) Interlocked.Decrement(ref _waitingTcp);
                    session = found;
                    Bind(session, null, outgoing);
                    outgoing.Writer.TryWrite(reply);
                }
                else if (session?.Tcp == outgoing)
                {
                    Relay(session, buffer.AsSpan(0, size));
                }
                else
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // Normal disconnect.
        }
        finally
        {
            if (session == null) Interlocked.Decrement(ref _waitingTcp);
            else
            {
                lock (_change)
                    if (session.Tcp == outgoing) session.Tcp = null;
            }
            outgoing.Writer.TryComplete();
            await writer;
        }
    }

    private static async Task WriteTcp(PipeWriter output, ChannelReader<byte[]> packets, ConnectionContext connection)
    {
        try
        {
            while (await packets.WaitToReadAsync(connection.ConnectionClosed))
            {
                while (packets.TryRead(out byte[]? packet))
                {
                    Span<byte> space = output.GetSpan(2 + packet.Length);
                    BinaryPrimitives.WriteUInt16LittleEndian(space, (ushort)packet.Length);
                    packet.CopyTo(space[2..]);
                    output.Advance(2 + packet.Length);
                }
                if ((await output.FlushAsync(connection.ConnectionClosed)).IsCompleted) break;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            // Normal disconnect.
        }
        connection.Transport.Input.CancelPendingRead(); // the voice session ended: also stop reading
    }
}

/// <summary>One player's voice in one room.</summary>
public sealed class VoiceSession(Guid token, Room room, int actor, double burst, VoiceSeal? seal)
{
    private double _allowance = burst;
    private long _last = Environment.TickCount64;

    public Guid Token => token;
    public Room Room => room;
    public int Actor => actor;

    /// <summary>Null for a mod from before 0.9.2, whose voice isn't encrypted.</summary>
    public VoiceSeal? Seal => seal;

    // Changed under the relay's lock; read without it.
    public volatile SocketAddress? Address;
    public volatile Channel<byte[]>? Tcp;
    public bool Closed;

    /// <summary>A steady number of packets per second, with room for a short burst after a hiccup.</summary>
    public bool Allow(double perSecond, double burst)
    {
        long now = Environment.TickCount64;
        lock (this)
        {
            _allowance = Math.Min(burst, _allowance + (now - _last) * perSecond / 1000);
            _last = now;
            if (_allowance < 1) return false;
            _allowance--;
            return true;
        }
    }
}
