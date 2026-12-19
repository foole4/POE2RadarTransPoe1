using System.Runtime.InteropServices;
using System.Text;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>Experimental Steam layout. Object and terrain containers are discovered per zone.</summary>
public sealed partial class Poe1Live(Poe1Live.ReadMemory read, nint moduleBase)
{
    public delegate int ReadMemory(nint address, Span<byte> buffer);
    public const int Slot = Poe1Offsets.Slot, Current = Poe1Offsets.Current, Area = Poe1Offsets.Area,
        Info = Poe1Offsets.Info, Character = Poe1Offsets.Character;
    public sealed record Dot(string Path, XY? Grid)
    {
        public XY? World { get; init; }
        internal nint Address { get; init; }
        public bool MatchesEntity(long entity) => entity!=0 && Address==(nint)entity;
        public GroundItem? Item { get; init; }
        public string DisplayName => Item?.Display ?? Path.Split('/').Last();
        public string? Rarity { get; init; }
        public int? Hp { get; init; }
        public int? MaxHp { get; init; }
        public XY[]? Parts { get; init; }
    }
    public sealed record Frame(string Code, XY Grid, IReadOnlyList<Dot> Objects,
        Poe2Live.TerrainData? Map, int TreeOffset, int GridOffset, uint Generation, string Name)
    {
        public XY World { get; init; }
        public int? InstanceId { get; init; }
        public uint? AreaHash { get; init; }
        public IReadOnlyList<string?> RawTiles { get; init; } = [];
        public byte[] PackedTerrain { get; init; } = [];
        public IReadOnlyList<RoomHint> Rooms { get; init; } = [];
        public IReadOnlyList<Dot> Tiles { get; init; } = [];
        public IReadOnlyList<Pathfinding.GoalRoute> Routes { get; init; } = [];
        public Dot[] KnownExits { get; init; } = [];
        public string TileStatus { get; init; } = "";
        public Pathfinding.ExplorationState? Exploration { get; init; }
        public Pathfinding.ExitRoute? Route { get; init; }
    }

    readonly Dictionary<uint,nint> entityIds = [];
    readonly Dictionary<nint,string> entityPaths = [];
    (nint Area, nint Player, string Code) zone;
    string areaName = "";
    int treeOffset, gridOffset;
    long nextSearch, nextObjects;
    uint generation;
    (int? Id,uint? Hash) identity;
    Poe2Live.TerrainData? map;
    List<Dot> objects = [];
    public string Diagnostics { get; private set; } = "";
    readonly List<string> hints = [];
    public string Status { get; private set; } = "Waiting for zone";

    T Value<T>(nint address) where T : unmanaged
    {
        Span<T> item = stackalloc T[1];
        var bytes = MemoryMarshal.AsBytes(item);
        return address >= 0x10000 && read(address, bytes) == bytes.Length ? item[0] : default;
    }

    nint Ptr(nint address)
    {
        var p = Value<nint>(address);
        return p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
    }

    string Text(nint p, int chars)
    {
        if (p == 0 || chars is < 1 or > 256) return "";
        Span<byte> bytes = stackalloc byte[2 * chars];
        int n = read(p, bytes);
        if (n < 2) return "";
        var text = Encoding.Unicode.GetString(bytes[..(n & ~1)]);
        int end = text.IndexOf('\0');
        return end < 0 ? text : text[..end];
    }

    string Metadata(nint entity)
    {
        var name = Ptr(entity + 8) + 8;
        return Text(Ptr(name), Value<int>(name + 16));
    }

    nint Component(nint entity, int index)
    {
        var start = Ptr(entity + 0x10);
        var size = Ptr(entity + 0x18) - start;
        return start != 0 && size is > 0 and <= 2048 && size % 8 == 0 && index >= 0 && index < size / 8
            ? Ptr(start + index * 8) : 0;
    }

    static bool Valid(XY v) => v.X is > 0 and < 100000 && v.Y is > 0 and < 100000;

    // Entity component order differs by type. Resolve Render by name when possible.
    int RenderIndex(nint entity)
    {
        var bucket = Ptr(Ptr(entity + 8) + 0x28) + 0x28;
        var first = Ptr(bucket);
        var length = Ptr(bucket + 8) - first;
        if (first == 0 || length <= 0 || length > 4096 || length % 16 != 0) return -1;
        Span<byte> name = stackalloc byte[7];
        for (int i = 0; i < length; i += 16)
        {
            var p = Ptr(first + i);
            if (p != 0 && read(p, name) == 7 && name.SequenceEqual("Render\0"u8))
                return Value<int>(first + i + 8);
        }
        return -1;
    }

    static int[]? LoadIdentity()
    {
        try
        {
            var file=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PoE1Radar","IdentityOffsets.json");
            var v=System.Text.Json.JsonSerializer.Deserialize<int[]>(File.ReadAllText(file));
            return v is { Length:4 } && v.All(x=>x>=0 && x%4==0) && v[0]<=8188 && v[1]<=8184 &&
                v[2]<=4092 && v[3]<=4088 && v[1]%8==0 && v[3]%8==0 ? v : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }
    readonly int[]? identityOffsets=LoadIdentity();
    (int? Id,uint? Hash) Identity(nint area)
    {
        if (identityOffsets is not { } v) return default;
        var server=Ptr(area+v[1]);
        if (server==0 || Ptr(server+v[3])!=area) return default;
        int id=Value<int>(server+v[2]);
        uint hash=Value<uint>(area+v[0]);
        return id!=0 && hash!=0 ? (id,hash) : default;
    }

    XY? ObjectWorld(nint entity, int renderOffset)
    {
        var position = Value<XY>(Component(entity, 0) + 0x2B8);
        if (renderOffset != 0)
        {
            var render = Value<XY>(Component(entity, RenderIndex(entity)) + renderOffset);
            if (Valid(render)) return render;
        }
        if (!Valid(position)) return null;
        var grid = position / Poe2.WorldToGridRatio;
        // Only accept the unnamed fallback for pairs on grid-cell centres.
        return Math.Abs(grid.X % 1 - .5f) < .01f && Math.Abs(grid.Y % 1 - .5f) < .01f ? position : null;
    }

    nint ReadArea() => Ptr(Ptr(Ptr(Ptr(moduleBase + Slot) + Current)) + Area);

    public Frame? Sample(long now)
    {
        var area = ReadArea();
        var player = Ptr(area + Character);
        var code = Text(Ptr(Ptr(area + Info)), 64);
        if (area == 0 || code.Length is < 3 or >= 64 ||
            !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            !Metadata(player).StartsWith("Metadata/Characters/", StringComparison.Ordinal))
        {
            Status = "Waiting for PoE1 area / check client version";
            zone = default;
            return null;
        }
        var sampleIdentity = Identity(area);
        if (zone != (area, player, code) || (sampleIdentity.Id.HasValue && sampleIdentity != identity))
        {
            zone = (area, player, code);
            identity = sampleIdentity;
            generation++;
            entityPaths.Clear();
            entityIds.Clear();
            ResetLabels();
            // The name following the code may be absent or localized on a different build.
            var label = Text(Ptr(Ptr(area + Info) + 8), 96);
            areaName = label.Length is >= 2 and < 96 && label.Any(char.IsLetter) &&
                !label.Any(char.IsControl) && !label.Contains('/') && !label.Contains('_') &&
                !label.Contains('�') && label != code ? label : code switch
                {
                    "1_1_town" => "Lioneye's Watch",
                    "1_2_town" => "The Forest Encampment",
                    "1_2_2" => "The Old Fields",
                    "1_2_2a" => "The Den",
                    "1_3_town" => "The Sarn Encampment",
                    "1_4_town" => "Highgate",
                    _ => code
                };
            tiles = [];
            rawTiles = [];
            packedTerrain = [];
            rooms = [];
            tileStatus = "";
            tileRetry = 0;
            map = null;
            objects = [];
            treeOffset = gridOffset = 0;
            nextObjects = nextSearch = 0;
        }
        var a = Value<XY>(Component(player, 0) + 0x2B8);
        var b = Value<XY>(Component(player, 10) + 0x120);
        if (!Valid(a) || !Valid(b) || XY.Distance(a, b) > 60)
        {
            Status = "Player coordinates unavailable or inconsistent";
            return null;
        }
        var grid = b / Poe2.WorldToGridRatio;
        if (now >= nextSearch && (map == null || treeOffset == 0))
        {
            nextSearch = now + 3000;
            hints.Clear();
            var block = new byte[0x2000];
            int n = read(area, block);
            if (map == null)
            {
                map = FindTerrain(block.AsSpan(0, n), grid);
                if (map != null) rooms = FindRooms(block.AsSpan(0, n), map.Width / 23, map.Height / 23);
            }
            if (treeOffset == 0) treeOffset = FindTree(block.AsSpan(0, n), player);
            Diagnostics = $"areaBytes={n} renderIndex={RenderIndex(player)} " + string.Join(" ", hints);
        }
        if (map != null && tiles.Count == 0 && now >= tileRetry)
        {
            tileRetry = now + 5000;
            tiles = ReadTiles(area, map.Width / 23, map.Height / 23);
        }
        if (treeOffset != 0 && now >= nextObjects)
        {
            nextObjects = now + 250;
            entityPaths.Clear();
            entityIds.Clear();
            var entities = Walk(area + treeOffset, player, entityIds);
            objects = [];
            if (entities == null) treeOffset = 0;
            else
            {
                int renderOffset = RenderIndex(player) switch { 10 => 0x120, 0 => 0x2B8, _ => 0 };
                foreach (var entity in entities)
                {
                    if (entity == player) continue;
                    string path = Metadata(entity);
                    if (path.StartsWith("Metadata/", StringComparison.Ordinal))
                    {
                        entityPaths[entity] = path;
                        var world = ObjectWorld(entity,renderOffset);
                        var dot = new Dot(path, world / Poe2.WorldToGridRatio) { Address = entity, World = world };
                        if (path.Contains("WorldItem", StringComparison.OrdinalIgnoreCase))
                            dot = dot with { Item = ReadGroundItem(entity) };
                        objects.Add(path.StartsWith("Metadata/Monsters/", StringComparison.OrdinalIgnoreCase)
                            ? Monster(entity, dot) : dot);
                    }
                }
            }
        }
        if (ReadArea() != area || Ptr(area + Character) != player)
        {
            Status = "Changing zone";
            zone = default;
            return null;
        }
        Status = "Tracking";
        return new(code, grid, objects, map, treeOffset, gridOffset, generation, areaName)
            { InstanceId=identity.Id, AreaHash=identity.Hash, World=b, RawTiles = rawTiles, PackedTerrain = packedTerrain, Rooms = rooms, Tiles = tiles, TileStatus = tileStatus };
    }

    // A valid MSVC map must include this exact character, even if Entity.Id moved.
    int FindTree(ReadOnlySpan<byte> block, nint player)
    {
        foreach (int i in Candidates(0x100,block.Length-16,Preferred.Tree))
        {
            var count = BitConverter.ToInt64(block[(i + 8)..]);
            if (count is < 1 or > 8192) continue;
            var head = Ptr(zone.Area + i);
            if (head == 0 || Value<byte>(head + 0x19) != 1) continue;
            if (hints.Count < 16) hints.Add($"mapCandidate+0x{i:X}[{count}]");
            if (Walk(zone.Area + i, player) != null) return i;
        }
        return 0;
    }

    HashSet<nint>? Walk(nint address, nint player, Dictionary<uint,nint>? ids = null)
    {
        var head = Ptr(address);
        long size = Value<long>(address + 8);
        if (head == 0 || size is < 1 or > 8192 || Value<byte>(head + 0x19) != 1) return null;
        var seen = new HashSet<nint>();
        var entities = new HashSet<nint>();
        var pending = new Stack<nint>();
        pending.Push(Ptr(head + 8));
        Span<byte> row = stackalloc byte[48];
        while (pending.TryPop(out var node))
        {
            if (node == head) continue;
            if (node < 0x10000 || !seen.Add(node) || seen.Count > size ||
                read(node, row) != row.Length || row[0x19] != 0) return null;
            pending.Push((nint)BitConverter.ToInt64(row));
            pending.Push((nint)BitConverter.ToInt64(row[16..]));
            var entity = (nint)BitConverter.ToInt64(row[40..]);
            entities.Add(entity);
            uint id = BitConverter.ToUInt32(row[32..]);
            if (ids != null && id != 0 && !ids.TryAdd(id,entity)) ids[id] = 0;
        }
        return seen.Count == size && entities.Contains(player) ? entities : null;
    }

    // Search for tile dimensions and a matching packed grid, allowing the vector to move.
    Poe2Live.TerrainData? FindTerrain(ReadOnlySpan<byte> block, XY player)
    {
        foreach (int i in Candidates(0x100,block.Length-16,Preferred.Dimensions))
        {
            long x = BitConverter.ToInt64(block[i..]), y = BitConverter.ToInt64(block[(i + 8)..]);
            if (x is < 1 or > 256 || y is < 1 or > 256) continue;
            int width = (int)x * 23, height = (int)y * 23, stride = (width + 1) / 2;
            if (player.X >= width || player.Y >= height) continue;
            if (hints.Count < 8) hints.Add($"tilesCandidate+0x{i:X}[{x}x{y}]");
            foreach (int j in Candidates(i+16,Math.Min(i+0x180,block.Length-24),Preferred.Grid))
            {
                long start = BitConverter.ToInt64(block[j..]), end = BitConverter.ToInt64(block[(j + 8)..]);
                if (start < 0x10000 || end <= start || end - start != stride * height ||
                    BitConverter.ToInt64(block[(j + 16)..]) < end) continue;
                var raw = new byte[stride * height];
                if (read((nint)start, raw) != raw.Length) continue;
                var cells = new byte[width * height];
                int open = 0;
                for (int r = 0; r < height; r++)
                for (int c = 0; c < width; c++)
                {
                    if (((raw[r * stride + c / 2] >> (4 * (c % 2))) & 15) == 0) continue;
                    cells[r * width + c] = 1;
                    open++;
                }
                if (open == cells.Length || cells[(int)player.Y * width + (int)player.X] == 0) continue;
                packedTerrain = raw;
                dimensionsOffset = i;
                gridOffset = j;
                return new(cells, width, height);
            }
        }
        return null;
    }
}
