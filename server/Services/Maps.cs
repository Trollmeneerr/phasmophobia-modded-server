using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Net.Http.Headers;

namespace PhasmoServer.Services;

/// <summary>
/// Custom maps of the Map Maker mod: players upload what they publish, every game on this server downloads the rest.
/// Whoever uploads a map gives a secret key with it; only the same key can remove or replace it. Every map has a name of its own.
/// </summary>
public sealed class MapsModule(MapStore maps, ILogger<MapsModule> log) : IServiceModule
{
    private const int MostUploads = 60;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly Queue<long> _uploads = [];
    private bool _toldFull;

    public string Host => "maps";

    /// <summary>Every game asks for the list each minute, and paths can hold anything: what matters is logged here and in the store.</summary>
    public bool LogsItself => true;

    public async Task<IResult?> Handle(ServiceCall call)
    {
        const string files = "/v1/files/";
        if (call.Method == "GET" && call.Path == "/v1/list") return List(call.Http);
        if (call.Method == "GET" && call.Path == "/v1/mine") return Mine(call.Http);
        if (!call.Path.StartsWith(files, StringComparison.Ordinal)) return NotFound("Not available on this private server");
        string? hash = Hex(call.Path[files.Length..]);
        return call.Method switch
        {
            "GET" => await Download(hash),
            "PUT" => await Upload(call.Http, hash),
            "DELETE" => await Remove(call.Http, hash),
            _ => NotFound("Not available on this private server")
        };
    }

    private IResult List(HttpContext http)
    {
        MapList list = maps.List();
        http.Response.Headers.ETag = list.ETag;
        http.Response.Headers.CacheControl = "no-cache";
        var tag = new EntityTagHeaderValue(list.ETag);
        // A proxy that compresses the answer makes the tag "weak"; it is still the same list.
        return http.Request.GetTypedHeaders().IfNoneMatch.Any(t => t.Compare(tag, false))
            ? Results.StatusCode(304) : Results.Bytes(list.Json, "application/json");
    }

    /// <summary>Lets players find their own maps again, also after they deleted them from their game.</summary>
    private IResult Mine(HttpContext http)
    {
        if (Owner(http) is not { } owner) return NoKey();
        http.Response.Headers.CacheControl = "no-store";
        return Results.Bytes(maps.ListOf(owner), "application/json");
    }

    private async Task<IResult> Download(string? hash)
    {
        if (hash == null || await maps.Read(hash) is not { } file) return NotFound("This map is not on the server");
        log.LogInformation("Custom map downloaded: {Hash}", hash[..12]);
        return Results.Bytes(file, "application/octet-stream");
    }

    private async Task<IResult> Upload(HttpContext http, string? hash)
    {
        if (Owner(http) is not { } owner) return NoKey();
        if (hash == null) return Error(400, "INVALID_MAP", "This is not the address of a map");
        if (!MayUpload()) return Error(429, "TOO_MANY_UPLOADS", "Too many maps were uploaded just now, try again in a few minutes");
        try
        {
            if (await ReadBody(http) is not { } file) return Refused(413, "MAP_TOO_BIG", "The map is too big for the server");
            MapFacts facts = PhasmapFile.Read(file);
            if (facts.Hash != hash) return Refused(400, "INVALID_MAP", "The map is not the one that was announced");
            string? replaces = Hex(http.Request.Headers["X-Map-Replaces"].ToString());
            bool over = http.Request.Headers["X-Map-Over"] == "1";
            return await maps.Add(facts, file, owner, replaces, over) switch
            {
                AddResult.Added or AddResult.Yours => Results.Json(new { hash, yours = true }),
                AddResult.SomebodyElses => Results.Json(new { hash, yours = false }),
                AddResult.NotYours => Refused(403, "NOT_YOURS", "Only the player who uploaded this map can change it"),
                AddResult.NameTaken => Refused(409, "NAME_TAKEN", $"The name \"{facts.Name}\" is already used by another player's map. Give yours another name. Was it yours before? Then ask the owner of this server to remove it."),
                AddResult.NameYours => Refused(409, "NAME_YOURS", $"You already have another map called \"{facts.Name}\" on this server."),
                AddResult.TooManyOfYou => Refused(409, "TOO_MANY_MAPS", $"You already have {MapStore.MaxPerOwner} maps on this server, remove one first"),
                AddResult.Full => Refused(507, "SERVER_FULL", "The server has no room for more maps"),
                _ => Refused(500, "NOT_SAVED", "The server could not save the map")
            };
        }
        catch (BadMapException ex)
        {
            return Refused(400, "INVALID_MAP", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) // the player's connection ended halfway
        {
            return Error(400, "INVALID_MAP", "The map did not arrive completely");
        }
    }

    private async Task<IResult> Remove(HttpContext http, string? hash)
    {
        if (Owner(http) is not { } owner) return NoKey();
        return hash == null ? NotFound("This map is not on the server") : await maps.Remove(hash, owner) switch
        {
            RemoveResult.Removed => Results.StatusCode(204),
            RemoveResult.NotYours => Error(403, "NOT_YOURS", "Only the player who uploaded this map can remove it"),
            RemoveResult.NotThere => NotFound("This map is not on the server"),
            _ => Error(500, "NOT_REMOVED", "The server could not remove the map")
        };
    }

    /// <summary>One limit for everybody together: behind a proxy all players can seem to come from one address.</summary>
    private bool MayUpload()
    {
        long now = Environment.TickCount64;
        lock (_uploads)
        {
            while (_uploads.TryPeek(out long first) && now - first >= Window.TotalMilliseconds) _uploads.Dequeue();
            bool free = _uploads.Count < MostUploads;
            if (free) _uploads.Enqueue(now);
            else if (!_toldFull) log.LogWarning("Custom maps: more than {Most} uploads in {Minutes} minutes, refusing more for now", MostUploads, Window.TotalMinutes);
            _toldFull = !free;
            return free;
        }
    }

    /// <summary>Null when it is too big. Never keeps more than one byte too many, also when the length isn't announced or is a lie.</summary>
    private static async Task<byte[]?> ReadBody(HttpContext http)
    {
        if (http.Request.ContentLength > PhasmapFile.MaxPacked) return null;
        using var body = new MemoryStream();
        var part = new byte[16 * 1024];
        while (body.Length <= PhasmapFile.MaxPacked)
        {
            int most = (int)Math.Min(part.Length, PhasmapFile.MaxPacked + 1 - body.Length);
            int n = await http.Request.Body.ReadAsync(part.AsMemory(0, most), http.RequestAborted);
            if (n == 0) return body.ToArray();
            body.Write(part, 0, n);
        }
        return null;
    }

    /// <summary>64 hex digits in upper case, or null. Only what passes here gets near a file name.</summary>
    internal static string? Hex(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit) ? text.ToUpperInvariant() : null;

    /// <summary>The SHA-256 of the key: enough to recognise the uploader, and useless to somebody who reads the server's files.</summary>
    private static string? Owner(HttpContext http) =>
        Hex(http.Request.Headers["X-Map-Key"].ToString()) is { } key ? Convert.ToHexString(SHA256.HashData(Convert.FromHexString(key))) : null;

    private IResult Refused(int status, string title, string detail)
    {
        log.LogWarning("Custom map refused: {Reason}", detail);
        return Error(status, title, detail);
    }

    private static IResult NoKey() => Error(401, "NO_KEY", "The key of the uploader is missing or wrong");
    private static IResult NotFound(string detail) => Error(404, "NOT_FOUND", detail, 54);
    private static IResult Error(int status, string title, string detail, int? code = null) =>
        Results.Json(new { title, detail, status, code = code ?? status }, statusCode: status);
}

public enum AddResult { Added, Yours, SomebodyElses, NotYours, NameTaken, NameYours, TooManyOfYou, Full, Failed }
public enum RemoveResult { Removed, NotYours, NotThere, Failed }

/// <summary>The list as it is sent, made once per change.</summary>
public sealed record MapList(byte[] Json, string ETag);

/// <summary>
/// The custom maps in DATA_DIR/maps: one HASH.phasmap per map, and index.json with what the list needs and who owns them.
/// To remove a map as the server's owner: delete its .phasmap. It leaves the list within a few seconds.
/// A map is in the index before its file appears and until its file is gone. So after a crash a line without a file means
/// nothing, and a file without a line is a map whose owner isn't known (a damaged index): it stays, but no player can remove it.
/// </summary>
public sealed class MapStore
{
    public const int MaxPerOwner = 50, MaxMaps = 500;
    private const string Ending = ".phasmap";
    private const int LookEveryMs = 3000;
    private static readonly JsonSerializerOptions Readable = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record Entry(string Hash, string Name, string Maker, int Rooms, int Floors, long Size, long Updated, string Owner);
    private sealed record Index(int Format, List<Entry?>? Maps);

    private readonly string _folder, _index;
    private readonly ILogger<MapStore> _log;
    /// <summary>For changes, and for looking in the folder. Reading the list or a map never waits for it.</summary>
    private readonly SemaphoreSlim _changing = new(1, 1);
    // Both are replaced as a whole, never changed, so they can be read without a lock.
    private volatile Dictionary<string, Entry> _maps = [];
    private volatile MapList _list = Make([]);
    private bool _loaded, _toldError;
    private long _looked;

    public MapStore(ServerConfig config, ILogger<MapStore> log)
    {
        _log = log;
        _folder = Path.Combine(config.DataDir, "maps");
        _index = Path.Combine(_folder, "index.json");
        Look();
    }

    public MapList List()
    {
        LookSometimes();
        return _list;
    }

    /// <summary>The same list with only the maps of this uploader.</summary>
    public byte[] ListOf(string owner)
    {
        LookSometimes();
        return Json(_maps.Values.Where(m => Same(m.Owner, owner)));
    }

    public async Task<byte[]?> Read(string hash)
    {
        if (!_maps.ContainsKey(hash)) return null;
        try
        {
            // Shared, so a download never stops the map from being removed.
            await using var from = new FileStream(FileOf(hash), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, true);
            if (from.Length > PhasmapFile.MaxPacked) return null;
            var file = new byte[from.Length];
            await from.ReadExactlyAsync(file);
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // just removed
        }
    }

    /// <param name="over">The player chose to replace whatever other maps of theirs have this name.</param>
    public async Task<AddResult> Add(MapFacts map, byte[] file, string owner, string? replaces, bool over)
    {
        await _changing.WaitAsync();
        try
        {
            if (!Look()) return AddResult.Failed;
            if (_maps.TryGetValue(map.Hash, out Entry? there)) return Same(there.Owner, owner) ? AddResult.Yours : AddResult.SomebodyElses;
            Entry? old = replaces == null ? null : _maps.GetValueOrDefault(replaces); // not there (any more): then it is a new map
            if (old != null && !Same(old.Owner, owner)) return AddResult.NotYours;
            string name = MapName.Key(map.Name);
            List<Entry> namesakes = [.. _maps.Values.Where(m => m != old && MapName.Key(m.Name) == name)];
            if (!namesakes.TrueForAll(m => Same(m.Owner, owner))) return AddResult.NameTaken;
            if (namesakes.Count > 0 && !over) return AddResult.NameYours;
            if (old != null) namesakes.Add(old);
            int leaves = namesakes.Count;
            if (_maps.Values.Count(m => Same(m.Owner, owner)) - leaves >= MaxPerOwner) return AddResult.TooManyOfYou;
            if (_maps.Count - leaves >= MaxMaps) return AddResult.Full;

            var entry = new Entry(map.Hash, map.Name, map.Maker, map.Rooms, map.Floors, file.Length, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), owner);
            var next = new Dictionary<string, Entry>(_maps) { [map.Hash] = entry };
            string target = FileOf(map.Hash);
            WriteTmp(target, file);
            Save(next);
            File.Move(target + ".tmp", target, true);
            _log.LogInformation("Custom map added: {Name} by {Maker} ({Hash})", entry.Name, Maker(entry), entry.Hash[..12]);
            foreach (Entry gone in namesakes)
            {
                try
                {
                    next = Without(next, gone);
                    _log.LogInformation("Custom map replaced by its new version: {Name} ({Hash})", gone.Name, gone.Hash[..12]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.LogWarning("Could not remove the old version of a custom map: {Error}", ex.Message); // the new one is there, that is what counts
                }
            }
            Show(next);
            return AddResult.Added;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogError("Could not save a custom map: {Error}", ex.Message);
            return AddResult.Failed;
        }
        finally
        {
            _changing.Release();
        }
    }

    public async Task<RemoveResult> Remove(string hash, string owner)
    {
        await _changing.WaitAsync();
        try
        {
            if (!Look()) return RemoveResult.Failed;
            if (!_maps.TryGetValue(hash, out Entry? map)) return RemoveResult.NotThere;
            if (!Same(map.Owner, owner)) return RemoveResult.NotYours;
            Show(Without(_maps, map));
            _log.LogInformation("Custom map removed by its uploader: {Name} ({Hash})", map.Name, map.Hash[..12]);
            return RemoveResult.Removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogError("Could not remove a custom map: {Error}", ex.Message);
            return RemoveResult.Failed;
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>Notices files that the server's owner deleted. Not at every request, and never while somebody waits for it.</summary>
    private void LookSometimes()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _looked) < LookEveryMs || !_changing.Wait(0)) return;
        try
        {
            Look();
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>Makes the list agree with the files. False when the folder can't be read: then nothing is changed, and the next call tries again.</summary>
    private bool Look()
    {
        Volatile.Write(ref _looked, Environment.TickCount64);
        try
        {
            Directory.CreateDirectory(_folder);
            var files = Directory.EnumerateFiles(_folder, "*" + Ending).Select(f => Path.GetFileName(f)!).ToHashSet(StringComparer.Ordinal);
            if (!_loaded)
            {
                Load(files);
                _loaded = true;
            }
            else if (_maps.Values.Where(m => !files.Contains(m.Hash + Ending)).ToList() is { Count: > 0 } gone)
            {
                var next = new Dictionary<string, Entry>(_maps);
                foreach (Entry map in gone)
                {
                    next.Remove(map.Hash);
                    _log.LogInformation("Custom map removed, its file is gone: {Name} ({Hash})", map.Name, map.Hash[..12]);
                }
                Show(next);
                TrySave(next);
            }
            _toldError = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_toldError) _log.LogError("Could not read the custom maps in {Folder}: {Error}", _folder, ex.Message);
            _toldError = true;
            return false;
        }
    }

    private void Load(HashSet<string> files)
    {
        foreach (string half in Directory.GetFiles(_folder, "*.tmp")) File.Delete(half);
        Dictionary<string, Entry> known = ReadIndex(), all = [];
        foreach (string file in files)
        {
            string path = Path.Combine(_folder, file), hash = file[..^Ending.Length];
            long size = new FileInfo(path).Length;
            if (known.TryGetValue(hash, out Entry? map) && map.Size == size)
            {
                all[hash] = map;
                continue;
            }
            try
            {
                if (size > PhasmapFile.MaxPacked) throw new BadMapException("The map is too big for the server");
                MapFacts facts = PhasmapFile.Read(File.ReadAllBytes(path));
                if (facts.Hash != hash) throw new BadMapException("Its name is not the hash of the map");
                long updated = map?.Updated ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds();
                all[hash] = new Entry(hash, facts.Name, facts.Maker, facts.Rooms, facts.Floors, size, updated, map?.Owner ?? "");
                _log.LogInformation("Custom map added from its file: {Name} by {Maker} ({Hash})", facts.Name, Maker(all[hash]), hash[..12]);
            }
            catch (Exception ex) when (ex is BadMapException or IOException or UnauthorizedAccessException) // one bad file must not hide the others
            {
                _log.LogWarning("Not a custom map, left alone: {File}: {Error}", PhasmapFile.CleanName(file, "?"), ex.Message);
            }
        }
        foreach (Entry map in known.Values.Where(m => !files.Contains(m.Hash + Ending)))
            _log.LogInformation("Custom map removed, its file is gone: {Name} ({Hash})", map.Name, map.Hash[..12]);
        Show(all);
        if (all.Count != known.Count || all.Values.Any(m => !known.TryGetValue(m.Hash, out Entry? was) || was != m)) TrySave(all);
        _log.LogInformation("Custom maps: {Count}", all.Count);
        WarnOfNamesakes(all);
    }

    /// <summary>From before names had to be unique, or put here by hand. Which one should go is for people to decide.</summary>
    private void WarnOfNamesakes(Dictionary<string, Entry> maps)
    {
        foreach (IGrouping<string, Entry> same in NewestFirst(maps.Values).GroupBy(m => MapName.Key(m.Name)).Where(g => g.Count() > 1))
            _log.LogWarning("{Count} custom maps have the name {Name}. They all stay, but can only be updated under another name. To keep one, delete the .phasmap of the others: {Files}",
                same.Count(), same.First().Name, string.Join(", ", same.Select(m => $"{m.Hash[..12]}... by {Maker(m)}")));
    }

    /// <summary>What can't be used is left out: those maps are read from their files again, without an owner.</summary>
    private Dictionary<string, Entry> ReadIndex()
    {
        if (!File.Exists(_index)) return [];
        try
        {
            List<Entry?> lines = JsonSerializer.Deserialize<Index>(File.ReadAllBytes(_index), Readable)?.Maps ?? throw new JsonException("no maps in it");
            var known = new Dictionary<string, Entry>();
            foreach (Entry? line in lines) if (Usable(line)) known.TryAdd(line.Hash, line);
            if (known.Count == lines.Count) return known;
            KeepAside($"{lines.Count - known.Count} lines can't be used");
            return known;
        }
        catch (JsonException ex)
        {
            KeepAside(ex.Message);
            return [];
        }
    }

    /// <summary>The damaged index says who owns the maps, so the server's owner may still want to repair it.</summary>
    private void KeepAside(string why)
    {
        string aside = Path.Combine(_folder, $"index.damaged-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json");
        File.Copy(_index, aside);
        _log.LogError("The list of custom maps is damaged ({Error}). It is kept as {File}; reading the maps themselves", why, Path.GetFileName(aside));
    }

    /// <summary>The file can be edited by hand, so it is checked as well.</summary>
    private static bool Usable([NotNullWhen(true)] Entry? e) =>
        e != null && MapsModule.Hex(e.Hash) == e.Hash && e.Hash != null && (e.Owner == "" || e.Owner != null && MapsModule.Hex(e.Owner) == e.Owner)
        && e.Name != null && PhasmapFile.CleanName(e.Name, "Map") == e.Name && e.Maker != null && PhasmapFile.CleanName(e.Maker, "") == e.Maker
        && e.Rooms > 0 && e.Floors > 0;

    /// <summary>Deletes the file and then its line in the index.</summary>
    private Dictionary<string, Entry> Without(Dictionary<string, Entry> maps, Entry map)
    {
        File.Delete(FileOf(map.Hash));
        var next = new Dictionary<string, Entry>(maps);
        next.Remove(map.Hash);
        TrySave(next);
        return next;
    }

    /// <summary>For maps that left: their file is gone already, and a line too many does no harm.</summary>
    private void TrySave(Dictionary<string, Entry> maps)
    {
        try
        {
            Save(maps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Could not save the list of custom maps: {Error}", ex.Message);
        }
    }

    private void Save(Dictionary<string, Entry> maps)
    {
        WriteTmp(_index, JsonSerializer.SerializeToUtf8Bytes(new Index(1, [.. NewestFirst(maps.Values)]), Readable));
        File.Move(_index + ".tmp", _index, true);
    }

    /// <summary>All the way to the disk, so a power cut can't leave an empty file under the real name.</summary>
    private static void WriteTmp(string path, byte[] content)
    {
        using var to = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write);
        to.Write(content);
        to.Flush(true);
    }

    private void Show(Dictionary<string, Entry> maps)
    {
        _maps = maps;
        _list = Make(maps);
    }

    private static MapList Make(Dictionary<string, Entry> maps)
    {
        byte[] json = Json(maps.Values);
        return new MapList(json, $"\"{Convert.ToHexString(SHA256.HashData(json))[..32]}\""); // of the list itself, so a restart doesn't change it
    }

    /// <summary>What players get to see of maps: never who owns them.</summary>
    private static byte[] Json(IEnumerable<Entry> maps) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        format = 1,
        maps = NewestFirst(maps).Select(m => new { hash = m.Hash, name = m.Name, maker = m.Maker, rooms = m.Rooms, floors = m.Floors, size = m.Size, updated = m.Updated })
    });

    private static IEnumerable<Entry> NewestFirst(IEnumerable<Entry> maps) => maps.OrderByDescending(m => m.Updated).ThenBy(m => m.Hash, StringComparer.Ordinal);
    private static string Maker(Entry map) => map.Maker == "" ? "somebody" : map.Maker;
    private string FileOf(string hash) => Path.Combine(_folder, hash + Ending);

    /// <summary>Takes the same time wherever they differ. A map without an owner is nobody's.</summary>
    private static bool Same(string owner, string caller) =>
        owner != "" && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(owner), System.Text.Encoding.ASCII.GetBytes(caller));
}
