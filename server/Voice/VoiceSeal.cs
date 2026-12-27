using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PhasmoServer.Voice;

/// <summary>
/// Encrypts one player's voice packets with AES-256-GCM. A packet is: head, counter (8, little endian), secret part, tag
/// (16). The nonce is the side (0 mod, 1 server), three zeros and the counter; the head and counter can be read but not changed.
/// The mod has the same in PrivateServer/mod/Voice/VoiceSeal.cs.
/// </summary>
public sealed class VoiceSeal(byte[] key)
{
    public const byte Hello = 5, HelloReply = 6, Voice = 7, Relayed = 8;
    public const int KeySize = 32, CounterSize = 8, TagSize = 16, Extra = CounterSize + TagSize;
    private const byte FromMod = 0, FromServer = 1;

    private readonly AesGcm _aes = new(key, TagSize);
    private readonly object _using = new();
    private ulong _sent, _highest, _seen; // _seen: bit n is set when the packet n before the highest has been here

    /// <summary>Fills a packet of head + secret + Extra bytes. The head must already be in it.</summary>
    public void Close(Span<byte> packet, int head, ReadOnlySpan<byte> secret)
    {
        lock (_using)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(packet[head..], ++_sent);
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, FromServer, _sent);
            int at = head + CounterSize;
            _aes.Encrypt(nonce, secret, packet.Slice(at, secret.Length), packet.Slice(at + secret.Length, TagSize), packet[..at]);
        }
    }

    /// <summary>False for a packet that was changed, isn't from this player or was here before.</summary>
    public bool Open(ReadOnlySpan<byte> packet, int head, Span<byte> secret)
    {
        int at = head + CounterSize;
        if (packet.Length != at + secret.Length + TagSize) return false;
        ulong counter = BinaryPrimitives.ReadUInt64LittleEndian(packet[head..]);
        lock (_using)
        {
            if (Old(counter)) return false;
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, FromMod, counter);
            try
            {
                _aes.Decrypt(nonce, packet.Slice(at, secret.Length), packet[^TagSize..], secret, packet[..at]);
            }
            catch (CryptographicException)
            {
                return false;
            }
            Remember(counter);
            return true;
        }
    }

    private bool Old(ulong counter) =>
        counter == 0 || counter <= _highest && (_highest - counter >= 64 || (_seen >> (int)(_highest - counter) & 1) != 0);

    private void Remember(ulong counter)
    {
        if (counter > _highest)
        {
            ulong step = counter - _highest;
            _seen = step >= 64 ? 1 : _seen << (int)step | 1;
            _highest = counter;
        }
        else _seen |= 1UL << (int)(_highest - counter);
    }

    private static void Nonce(Span<byte> nonce, byte side, ulong counter)
    {
        nonce.Clear();
        nonce[0] = side;
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], counter);
    }
}
