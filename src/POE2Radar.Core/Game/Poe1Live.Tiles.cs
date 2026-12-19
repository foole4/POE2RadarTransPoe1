namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    int dimensionsOffset;
    long tileRetry;
    IReadOnlyList<Dot> tiles = [];
    string?[] rawTiles = [];
    byte[] packedTerrain = [];
    string tileStatus = "";

    // A tile table describes the entire generated zone, including distant, unloaded objects.
    // Derive the stride from the vector size instead of assuming the PoE2 client build.
    IReadOnlyList<Dot> ReadTiles(nint area, int width, int height)
    {
        int count = width * height;
        rawTiles = new string?[count];
        var vector = area + dimensionsOffset + 16;
        var first = Ptr(vector);
        long bytes = Ptr(vector + 8) - first;
        tileStatus = "no-table";
        if (first == 0 || count == 0 || bytes <= 0 || bytes % count != 0 || bytes / count is < 16 or > 128)
            return [];
        int stride = (int)(bytes / count);
        var data = new byte[bytes];
        tileStatus = $"stride={stride},unreadable";
        if (read(first, data) != bytes) return [];

        var cache = new Dictionary<nint, (string Raw, string Path)>();
        var groups = new Dictionary<string, List<(int tx, int ty)>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            var file = (nint)BitConverter.ToInt64(data, i * stride + 8);
            if (file < 0x10000 || file >= 0x7FFFFFFFFFFF) continue;
            if (!cache.TryGetValue(file, out var entry))
            {
                var name = file + 8;
                var normalized = Text(Ptr(name), Value<int>(name + 16)).Replace('\\', '/');
                if (!normalized.StartsWith("Metadata/", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Any(char.IsControl) || normalized.Contains('�')) normalized = "";
                // A multi-cell feature may have a distinct .tdtx:N-y:N suffix per cell.
                int suffix = normalized.IndexOf(".tdtx:", StringComparison.OrdinalIgnoreCase);
                cache[file] = entry = (normalized, suffix >= 0 ? normalized[..(suffix + 4)] : normalized);
            }
            var path = entry.Path;
            if (path.Length == 0) continue;
            rawTiles[i] = entry.Raw;
            if (!groups.TryGetValue(path, out var cells)) groups[path] = cells = [];
            cells.Add((i % width, i / width));
        }
        var result = new List<Dot>();
        foreach (var (path, cells) in groups)
        foreach (var cluster in Poe2Live.ClusterTiles(cells, 1))
        {
            float x = (float)cluster.Average(t => t.tx), y = (float)cluster.Average(t => t.ty);
            var tile = cluster.MinBy(t => (t.tx-x)*(t.tx-x) + (t.ty-y)*(t.ty-y));
            result.Add(new(path, new System.Numerics.Vector2((tile.tx + .5f)*23, (tile.ty + .5f)*23))
            {
                Parts = cluster.Select(t => new System.Numerics.Vector2((t.tx + .5f)*23, (t.ty + .5f)*23)).ToArray()
            });
        }
        tileStatus = $"stride={stride},read={groups.Values.Sum(g => g.Count)}/{count},paths={groups.Count},clusters={result.Count}";
        return result;
    }
}
