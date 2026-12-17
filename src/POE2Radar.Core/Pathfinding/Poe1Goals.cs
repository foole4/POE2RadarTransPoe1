using POE2Radar.Core.Game;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Pathfinding;

public sealed record GoalRule(string Zone, bool Tile, string Pattern, string Label, bool Exact = true);
public sealed record GoalRoute(string Label, string Kind, string Source, int X, int Y, string Status,
    float Distance, PathCell[] Points);

/// <summary>Resolve rules against this instance. Persist only paths and area codes, never coordinates.</summary>
public sealed class Poe1Goals
{
    readonly record struct Target(PathCell Cell, string Label, string Kind, string Source);
    readonly List<Target> staticTargets = [];
    (IReadOnlyList<Poe1Live.Dot> Tiles, IReadOnlyList<GoalRule> Rules, bool Exits, bool Bosses, string Zone)? tileKey;
    readonly Dictionary<PathCell, Poe1Live.Dot> knownExits = [];
    readonly Dictionary<PathCell, Field> fields = [];
    uint generation;
    Poe2Live.TerrainData? terrain;
    const int MaxRoutes = 32;

    public static string? Guess(string path, bool tile)
    {
        const StringComparison ic = StringComparison.OrdinalIgnoreCase;
        if (path.Contains("Waypoint", ic) || path.Contains("Portal", ic)) return null;
        if (Poe1ExitRouter.IsExit(path) || tile && (path.Contains("/Exit", ic) ||
            path.Contains("_exit", ic) || path.Contains("/Entrance", ic))) return "exit";
        if ((tile || path.StartsWith("Metadata/Monsters/", ic)) &&
            (path.Contains("Boss", ic) || tile && path.Contains("Arena", ic))) return "boss";
        return null;
    }

    public IReadOnlyList<GoalRoute> Update(Poe1Live.Frame frame, bool allExits, bool bosses,
        IReadOnlyList<GoalRule> rules, int budget = 90000)
    {
        if (generation != frame.Generation || terrain != frame.Map)
        {
            generation = frame.Generation;
            terrain = frame.Map;
            knownExits.Clear();
            fields.Clear();
            tileKey = null;
        }
        if (terrain == null) return [];
        int w = terrain.Width, h = terrain.Height;
        bool Inside(XY p) => p.X >= 0 && p.Y >= 0 && p.X < w && p.Y < h;
        static PathCell Cell(XY p) => new((int)p.X, (int)p.Y);
        foreach (var dot in frame.Objects)
            if (dot.Grid is { } p && Inside(p) && Poe1ExitRouter.IsExit(dot.Path))
                knownExits[Cell(p)] = dot;
        var active = rules.Where(r => r.Zone == frame.Code || r.Zone == "*")
            .OrderBy(r => r.Zone == "*").ThenByDescending(r => r.Exact).ToArray();
        var targets = new List<Target>();
        void Consider(Poe1Live.Dot dot, bool tile)
        {
            if (dot.Grid is not { } p || !Inside(p)) return;
            var rule = active.FirstOrDefault(r => r.Tile == tile && (r.Exact
                ? dot.Path.Equals(r.Pattern, StringComparison.OrdinalIgnoreCase)
                : dot.Path.Contains(r.Pattern, StringComparison.OrdinalIgnoreCase)));
            string? kind = rule != null ? "custom" : Guess(dot.Path, tile);
            if (kind == null || kind == "exit" && !allExits || kind == "boss" && !bosses) return;
            var cell = Cell(p);
            string label = rule?.Label ?? (kind == "exit" ? "Выход" : "Босс") + (tile ? " ?" : "");
            (tile ? staticTargets : targets).Add(new(cell, label, kind, tile ? "tile" : "object"));
        }
        foreach (var dot in knownExits.Values) Consider(dot, false);
        foreach (var dot in frame.Objects)
            if (!Poe1ExitRouter.IsExit(dot.Path)) Consider(dot, false);
        var key = (frame.Tiles, rules, allExits, bosses, frame.Code);
        if (tileKey != key)
        {
            tileKey = key;
            staticTargets.Clear();
            foreach (var tile in frame.Tiles) Consider(tile, true);
        }

        var chosen = targets.Concat(staticTargets).OrderBy(t => t.Kind != "custom").ThenBy(t => t.Source == "tile")
            .ThenBy(t => t.Kind != "exit")
            .Where(t => t.Source != "tile" || t.Kind == "custom" || !targets.Any(o =>
                o.Source == "object" && o.Kind == t.Kind && Math.Abs(o.Cell.X-t.Cell.X) <= 16 &&
                Math.Abs(o.Cell.Y-t.Cell.Y) <= 16))
            .DistinctBy(t => t.Cell).Take(MaxRoutes).ToArray();
        var keys = chosen.Select(t => t.Cell).ToHashSet();
        foreach (var old in fields.Keys.Where(k => !keys.Contains(k)).ToArray()) fields.Remove(old);
        var result = new List<GoalRoute>();
        if (!Inside(frame.Grid)) return result;
        int remaining = chosen.Length;
        foreach (var t in chosen)
        {
            if (!fields.TryGetValue(t.Cell, out var field))
                fields[t.Cell] = field = new Field(terrain, t.Cell, t.Source == "tile" ? 16 : 1);
            int slice = budget / remaining--;
            int used = field.Trace(Cell(frame.Grid), slice, out var points, out var distance, out var state);
            budget -= used;
            result.Add(new(t.Label, t.Kind, t.Source, t.Cell.X, t.Cell.Y, state, distance, points));
        }
        return result;
    }

    // One incremental reverse breadth-first search per goal. Store one direction byte per
    // visited cell in lazily allocated pages, not a full cost array for every destination.
    sealed class Field
    {
        static readonly (int X, int Y)[] Steps =
            [(1,0), (-1,0), (0,1), (0,-1), (1,1), (-1,-1), (1,-1), (-1,1)];
        readonly TerrainCellReader grid;
        readonly Queue<int> frontier = new();
        readonly byte[][] pages;
        readonly int w;
        const int End = 9;

        byte Get(int i) => pages[i >> 12]?[i & 4095] ?? 0;
        void Visit(int i, byte direction)
        {
            (pages[i >> 12] ??= new byte[4096])[i & 4095] = direction;
            frontier.Enqueue(i);
        }

        public Field(Poe2Live.TerrainData map, PathCell target, int radius)
        {
            grid = new(map);
            w = map.Width;
            pages = new byte[(map.Walkable.Length + 4095) >> 12][];
            // A tile centre or a door may be blocked. Seed only the closest open cells.
            int best = radius * radius;
            var starts = new List<int>();
            for (int y = -radius; y <= radius; y++)
            for (int x = -radius; x <= radius; x++)
            {
                int d = x*x + y*y;
                if (d > best || grid.Read(target.X+x, target.Y+y) == 0) continue;
                if (d < best) { starts.Clear(); best = d; }
                starts.Add((target.Y+y)*w + target.X+x);
            }
            foreach (int start in starts) Visit(start, End);
        }

        public int Trace(PathCell from, int budget, out PathCell[] path, out float length, out string status)
        {
            length = 0;
            path = [];
            int used = 0;
            if (grid.Read(from.X, from.Y) == 0) { status = "offGrid"; return 0; }
            int start = from.Y*w + from.X;
            while (Get(start) == 0 && used < budget && frontier.TryDequeue(out int u))
            {
                used++;
                int x = u % w, y = u / w;
                for (int i = 0; i < Steps.Length; i++)
                {
                    var (dx, dy) = Steps[i];
                    int v = u + dx + dy*w;
                    if (grid.Read(x+dx, y+dy) == 0 || Get(v) != 0) continue;
                    if (i >= 4 && (grid.Read(x+dx, y) == 0 || grid.Read(x, y+dy) == 0)) continue;
                    Visit(v, (byte)((i ^ 1) + 1));
                }
            }
            if (Get(start) == 0)
            {
                status = frontier.Count == 0 ? "unreachable" : "planning";
                return used;
            }
            var turns = new List<PathCell>();
            int previous = 0;
            for (int u = start; ;)
            {
                int direction = Get(u);
                if (direction != previous) turns.Add(new(u % w, u / w));
                if (direction == End) break;
                previous = direction;
                var (dx, dy) = Steps[direction-1];
                length += direction > 4 ? 1.41421356f : 1;
                u += dx + dy*w;
            }
            path = turns.ToArray();
            status = path.Length == 1 ? "arrived" : "ready";
            return used;
        }
    }
}
