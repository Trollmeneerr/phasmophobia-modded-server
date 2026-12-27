using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace PhasmoServer.Services;

/// <summary>What the list tells about a map.</summary>
public sealed record MapFacts(string Hash, string Name, string Maker, int Rooms, int Floors);

/// <summary>The file isn't a map. The message is a fixed sentence that players see, never text from the file.</summary>
public sealed class BadMapException(string message) : Exception(message);

/// <summary>
/// Reads a .phasmap of the Map Maker mod: "PHMP", format, mod version, catalogue, SHA-256 of the text, then the text (JSON)
/// deflated. The file may be made to do harm, so nothing in it is believed before it is checked. The mod checks every
/// room and item again when it opens a map; here it only has to be certain that it is a map, and one of a normal size.
/// </summary>
public static class PhasmapFile
{
    public const int MaxPacked = 256 * 1024;
    private const int MaxText = 1024 * 1024, MaxRooms = 60, MaxWallParts = 300, MaxItems = 600, MaxFloors = 20, MaxName = 40, MaxModBytes = 256;
    private const string Damaged = "The map is damaged";

    // The mod reads with the same depth. A name twice in one object could mean something else here than in the game.
    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = 8, AllowDuplicateProperties = false };

    /// <exception cref="BadMapException">It isn't a map that players can use.</exception>
    public static MapFacts Read(byte[] file)
    {
        if (file.Length > MaxPacked) throw new BadMapException("The map is too big for the server");
        try
        {
            using var from = new MemoryStream(file, false);
            using var r = new BinaryReader(from, Encoding.UTF8, true);
            if (!r.ReadBytes(4).AsSpan().SequenceEqual("PHMP"u8)) throw new BadMapException("This isn't a shared map");
            if (r.ReadByte() != 1) throw new BadMapException("The server doesn't know this kind of map file");
            int modBytes = r.Read7BitEncodedInt();
            if (modBytes is < 0 or > MaxModBytes || r.ReadBytes(modBytes).Length != modBytes) throw new BadMapException(Damaged);
            r.ReadUInt64(); // the catalogue: only the game can say whether it has the same furniture
            byte[] hash = r.ReadBytes(SHA256.HashSizeInBytes), text = Unpack(from);
            if (!SHA256.HashData(text).AsSpan().SequenceEqual(hash) || !Utf8.IsValid(text)) throw new BadMapException(Damaged);
            using JsonDocument map = JsonDocument.Parse(text, Strict);
            return Describe(Convert.ToHexString(hash), map.RootElement);
        }
        // InvalidOperationException: a text with half a character in it, which JsonDocument only notices when it is read.
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or JsonException or InvalidOperationException)
        {
            throw new BadMapException(Damaged);
        }
    }

    /// <summary>Text that is safe to show and to log: the same rule as the mod's own CleanName.</summary>
    public static string CleanName(string? name, string fallback)
    {
        string clean = new string([.. (name ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && c is not ('<' or '>'))]).Trim();
        if (clean.Length > MaxName) clean = clean[..MaxName].Trim();
        return clean == "" ? fallback : clean;
    }

    /// <summary>Stops at the size of the biggest map (a few bytes can unpack to gigabytes), and wants nothing behind the text.</summary>
    private static byte[] Unpack(MemoryStream from)
    {
        using var big = new DeflateStream(new OneByOne(from), CompressionMode.Decompress);
        using var text = new MemoryStream();
        var part = new byte[16 * 1024];
        for (int n; (n = big.Read(part)) > 0;)
        {
            if (text.Length + n > MaxText) throw new BadMapException("The map is too big for the server");
            text.Write(part, 0, n);
        }
        if (from.Position != from.Length) throw new BadMapException(Damaged);
        return text.ToArray();
    }

    private static MapFacts Describe(string hash, JsonElement map)
    {
        if (map.ValueKind != JsonValueKind.Object) throw new BadMapException(Damaged);
        CheckNumbers(map);
        List<JsonElement> rooms = Objects(map, "rooms", MaxRooms, "The map has too many rooms");
        Objects(map, "wallParts", MaxWallParts, "The map has too many doors and other wall parts");
        Objects(map, "items", MaxItems, "The map has too many items");
        int main = rooms.Count(r => Number(r, "partOf") == 0), floors = rooms.Select(r => Number(r, "floor")).Distinct().Count();
        if (main == 0) throw new BadMapException("The map has no rooms");
        if (floors > MaxFloors) throw new BadMapException("The map has too many floors");
        return new MapFacts(hash, CleanName(Text(map, "name"), "Map"), CleanName(Text(map, "maker"), ""), main, floors);
    }

    private static List<JsonElement> Objects(JsonElement map, string name, int most, string tooMany)
    {
        if (!map.TryGetProperty(name, out JsonElement list) || list.ValueKind != JsonValueKind.Array) throw new BadMapException(Damaged);
        if (list.GetArrayLength() > most) throw new BadMapException(tooMany);
        List<JsonElement> all = [.. list.EnumerateArray()];
        return all.TrueForAll(o => o.ValueKind == JsonValueKind.Object) ? all : throw new BadMapException(Damaged);
    }

    /// <summary>The mod leaves out what is 0.</summary>
    private static int Number(JsonElement of, string name) =>
        !of.TryGetProperty(name, out JsonElement value) ? 0
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : throw new BadMapException(Damaged);

    private static string? Text(JsonElement of, string name) =>
        !of.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString() : throw new BadMapException(Damaged);

    /// <summary>JSON has no NaN, but 1e999 is allowed and becomes "infinite" in the game.</summary>
    private static void CheckNumbers(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when !value.TryGetSingle(out float number) || !float.IsFinite(number): throw new BadMapException(Damaged);
            case JsonValueKind.Array: foreach (JsonElement one in value.EnumerateArray()) CheckNumbers(one); break;
            case JsonValueKind.Object: foreach (JsonProperty one in value.EnumerateObject()) CheckNumbers(one.Value); break;
        }
    }

    /// <summary>DeflateStream reads ahead; given one byte at a time it stops exactly at the end of the text, so what is left behind it shows.</summary>
    private sealed class OneByOne(MemoryStream from) : Stream
    {
        public override int Read(Span<byte> buffer) => from.Read(buffer[..Math.Min(1, buffer.Length)]);
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
