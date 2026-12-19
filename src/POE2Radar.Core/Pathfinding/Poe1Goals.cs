using POE2Radar.Core.Game;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Pathfinding;

public sealed record GoalRule(string Zone, bool Tile, string Pattern, string Label, bool Exact = true,
    bool FileNameOnly = false, string Kind = "custom", bool Room = false)
{
    public bool Matches(string path)
    {
        if (Exact) return path.Equals(Pattern, StringComparison.OrdinalIgnoreCase);
        var text = FileNameOnly ? path.AsSpan(path.LastIndexOf('/') + 1) : path.AsSpan();
        return text.Contains(Pattern, StringComparison.OrdinalIgnoreCase);
    }
}
public sealed record GoalRoute(string Label, string Kind, string Source, int X, int Y, string Status,
    float Distance, PathCell[] Points, string Path, string? NearbyTile, string Color = "#ffbf4c", bool OtherSection = false);

/// <summary>Resolve rules against this instance. Persist only paths and area codes, never coordinates.</summary>
public sealed partial class Poe1Goals
{
    readonly record struct Target(PathCell Cell, string Label, string Kind, string Source, string Path, int HalfX = 0, int HalfY = 0)
    {
        public bool AreaGoal => Source is "tile" or "room";
        public (PathCell, bool, int, int) Key => (Cell, AreaGoal, HalfX, HalfY);
    }
    int clearance;
    readonly List<Target> staticTargets = [];
    (IReadOnlyList<Poe1Live.Dot> Tiles, IReadOnlyList<Poe1Live.RoomHint> Rooms, IReadOnlyList<GoalRule> Rules, bool Exits, bool Bosses, bool ArenaHints, string Zone)? tileKey;
    readonly Dictionary<PathCell, Poe1Live.Dot> knownExits = [];
    readonly Dictionary<(PathCell, bool, int, int), Field> fields = [];
    public Poe1Live.Dot[] Exits => knownExits.Values.ToArray();
    uint generation;
    Poe2Live.TerrainData? terrain;
    // Reserve gold for the independent nearest-exit route.
    static readonly string[] Palette = [
        "#59f3cc", "#ff6479", "#75acff", "#f3ef58", "#d990ff", "#69e853", "#ff9151", "#5de5ff",
        "#ff78cd", "#c0ee61", "#a699ff", "#ffb7a1", "#43d994", "#f768ff", "#78d4ff", "#fff69f",
        "#ff5060", "#97ffda", "#8998ff", "#ff9984", "#99ed44", "#dbbaff", "#40c4ef", "#ff9ecc",
        "#c8ffa8", "#fa8253", "#65ffff", "#c979ff", "#ffd78c", "#60f080", "#ffa5ff", "#bcdbff"
    ];
    readonly Dictionary<PathCell, string> colors = [];
    readonly Dictionary<PathCell, int> exitNumbers = [];

    public static string? Guess(string path, bool tile)
    {
        const StringComparison ic = StringComparison.OrdinalIgnoreCase;
        if (path.Contains("Waypoint", ic) || path.Contains("Portal", ic)) return null;
        if (Poe1ExitRouter.IsExit(path) || tile && (path.Contains("/Exit", ic) ||
            path.Contains("_exit", ic) || path.Contains("/Entrance", ic))) return "exit";
        // Tile boss matching belongs to the editable catalog. Removing a rule must stick.
        if (!tile && path.StartsWith("Metadata/Monsters/", ic) && path.Contains("Boss", ic)) return "boss";
        return null;
    }

    public static IEnumerable<Poe1Live.Dot> ArenaCandidates(IReadOnlyList<Poe1Live.Dot> tiles)
    {
        // Prefer a single entrance or arena feature over repeated floor/wall assets.
        static int Rank(string path)
        {
            var file = path[(path.LastIndexOf('/')+1)..].ToLowerInvariant();
            if (!file.Contains("arena") && !file.Contains("boss")) return 0;
            if (file.Contains("entrance") || file.Contains("transition")) return 3;
            if (file.Contains("wall") || file.Contains("floor") || file.Contains("decor") ||
                file.Contains("pillar") || file.Contains("fence")) return 0;
            return file.Contains("boss") ? 2 : 1;
        }
        return tiles.Where(t => t.Grid != null).GroupBy(t => t.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Group:g, Score:Rank(g.Key))).Where(g => g.Score > 0 && g.Group.Count() <= 3)
            .OrderByDescending(g => g.Score).ThenBy(g => g.Group.Count()).SelectMany(g => g.Group);
    }

    // Two Crater layouts shared this walkability pattern around the boss.
    // Blank.tdt alone would match hundreds of unrelated cells.
    static Target? CraterHint(Poe1Live.Frame frame)
    {
        if (frame.Code != "MapWorldsTribunal" || frame.Map is not { Width: 1495, Height: 1495 } map ||
            frame.RawTiles.Count != 65 * 65 || frame.RawTiles[16 * 65 + 54] != "Metadata/Terrain/Blank.tdt")
            return null;

        const int x = 1260, y = 375;
        string[] mask = [
            "......###",
            "........#",
            "........#",
            ".........",
            ".........",
            ".........",
            ".##......",
            ".........",
            ".......##"
        ];
        for (int row = 0; row < mask.Length; row++)
        for (int col = 0; col < mask[row].Length; col++)
        {
            int index = (y + (row - 4) * 10) * map.Width + x + (col - 4) * 10;
            if ((map.Walkable[index] == 0) != (mask[row][col] == '#')) return null;
        }
        return new Target(new PathCell(x, y), "Босс Crater ?", "boss", "terrain",
            "Metadata/Monsters/Scavengers/MapScavengerBossWitch");
    }

    public IReadOnlyList<GoalRoute> Update(Poe1Live.Frame frame, bool allExits, bool bosses,
        IReadOnlyList<GoalRule> rules, int budget = 90000, bool arenaHints = false, int wallClearance = 0)
    {
        if (generation != frame.Generation || terrain != frame.Map)
        {
            generation = frame.Generation;
            terrain = frame.Map;
            knownExits.Clear();
            fields.Clear();
            colors.Clear();
            exitNumbers.Clear();
            tileKey = null;
        }
        if (terrain == null) return [];
        if (clearance != wallClearance)
        {
            clearance = wallClearance;
            fields.Clear();
        }
        int w = terrain.Width, h = terrain.Height;
        bool Inside(XY p) => p.X >= 0 && p.Y >= 0 && p.X < w && p.Y < h;
        static PathCell Cell(XY p) => new((int)p.X, (int)p.Y);
        foreach (var dot in frame.Objects)
            if (dot.Grid is { } p && Inside(p) && Poe1ExitRouter.IsExit(dot.Path))
                knownExits[Cell(p)] = dot;
        var active = rules.Where(r => r.Zone.Equals(frame.Code, StringComparison.OrdinalIgnoreCase) || r.Zone == "*")
            .OrderBy(r => r.Zone == "*").ThenByDescending(r => r.Exact).ThenByDescending(r => r.Pattern.Length).ToArray();
        var targets = new List<Target>();
        void Consider(Poe1Live.Dot dot, bool tile)
        {
            if (dot.Hp == 0 || dot.Grid is not { } p || !Inside(p)) return;
            var rule = active.FirstOrDefault(r => !r.Room && r.Tile == tile && r.Matches(dot.Path));
            string? kind = rule?.Kind ?? (allExits ? Guess(dot.Path, tile) : null);
            if (kind == null || kind == "exit" && !allExits || kind == "boss" && !bosses) return;
            var cell = Cell(p);
            string label = rule?.Label ?? (kind == "exit" ? "Выход" : "Босс") + (tile ? " ?" : "");
            (tile ? staticTargets : targets).Add(new(cell, label, kind, tile ? "tile" : "object", dot.Path));
        }
        foreach (var dot in knownExits.Values) Consider(dot, false);
        foreach (var dot in frame.Objects)
            if (!Poe1ExitRouter.IsExit(dot.Path)) Consider(dot, false);
        var key = (frame.Tiles, frame.Rooms, rules, allExits, bosses, arenaHints, frame.Code);
        if (tileKey != key)
        {
            tileKey = key;
            staticTargets.Clear();
            entranceSide = null;
            foreach (var room in frame.Rooms.DistinctBy(r => (r.Name,r.MinX,r.MinY,r.MaxX,r.MaxY)))
            {
                var rule = active.FirstOrDefault(r => r.Room && r.Matches(room.Name));
                if (rule == null || rule.Kind == "boss" && !bosses) continue;
                int x2 = (room.MinX+room.MaxX)*23, y2 = (room.MinY+room.MaxY)*23;
                if ((uint)(x2/2) >= w || (uint)(y2/2) >= h) continue;
                // A whole-coordinate centre falls between two cell centres.
                staticTargets.Add(new(new(x2/2,y2/2),rule.Label,rule.Kind,"room",room.Name,
                    1-x2%2,1-y2%2));
            }
            foreach (var tile in frame.Tiles) Consider(tile, true);
            if (bosses && arenaHints && !staticTargets.Any(t => t.Kind == "boss"))
            {
                if (LookoutEntrance(frame) is { } door) staticTargets.Add(door);
                else if (CraterHint(frame) is { } crater) staticTargets.Add(crater);
                else foreach (var hint in ArenaCandidates(frame.Tiles)
                    .Where(t => !active.Any(r => r.Tile && r.Matches(t.Path))).Take(3))
                    if (hint.Grid is { } p && Inside(p))
                        staticTargets.Add(new(Cell(p), "Арена ?", "boss", "tile", hint.Path));
            }
            // Number before filtering against live objects and the route limit.
            // Coordinates stay fixed while the player moves around this instance.
            var groups = staticTargets.Select((target, index) => (target, index))
                .Where(pair => pair.target.Kind != "exit")
                .GroupBy(pair => pair.target.Label, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var group in groups)
            {
                if (group.Count() < 2) continue;
                int n = 0;
                foreach (var (target, index) in group.OrderBy(p => p.target.Cell.Y).ThenBy(p => p.target.Cell.X))
                    staticTargets[index] = target with { Label = $"{target.Label} #{++n}" };
            }
        }

        // A loaded boss (including a corpse) supersedes the terrain prediction.
        var chosen = targets.Concat(staticTargets.Where(t => t.Source == "arenaDoor" ?
                OnEntranceSide(frame.Grid) : t.Source != "terrain" ||
                !frame.Objects.Any(o => o.Grid != null && o.Path.StartsWith(t.Path, StringComparison.OrdinalIgnoreCase))))
            .OrderBy(t => t.Kind != "custom").ThenBy(t => t.Source == "tile")
            .ThenBy(t => t.Kind != "boss").ThenBy(t => t.Kind != "exit")
            .Where(t => t.Source != "tile" || t.Kind == "custom" || !targets.Any(o =>
                o.Source == "object" && o.Kind == t.Kind && Math.Abs(o.Cell.X-t.Cell.X) <= 16 &&
                Math.Abs(o.Cell.Y-t.Cell.Y) <= 16))
            .DistinctBy(t => t.Cell).Take(Palette.Length).ToArray();
        var activeCells = chosen.Select(t => t.Cell).ToHashSet();
        foreach (var old in colors.Keys.Where(c => !activeCells.Contains(c)).ToArray()) colors.Remove(old);
        foreach (var cell in chosen.Select(t => t.Cell))
            if (!colors.ContainsKey(cell)) colors[cell] = Palette.First(c => !colors.ContainsValue(c));
        var keys = chosen.Select(t => t.Key).ToHashSet();
        foreach (var old in fields.Keys.Where(k => !keys.Contains(k)).ToArray()) fields.Remove(old);
        var result = new List<GoalRoute>();
        if (!Inside(frame.Grid)) return result;
        int remaining = chosen.Length;
        foreach (var t in chosen)
        {
            bool tile = t.AreaGoal;
            if (!fields.TryGetValue(t.Key, out var field))
                fields[t.Key] = field = new Field(terrain, t, clearance);
            int slice = budget / remaining--;
            int used = field.Trace(Cell(frame.Grid), slice, out var points, out var distance, out var state);
            budget -= used;
            // Keep the guessed landmark accessible even after its route is replaced by a loaded exit.
            string? nearby = null;
            if (!tile && Poe1ExitRouter.IsExit(t.Path))
            {
                var candidate = staticTargets.Where(o => Guess(o.Path, true) == "exit" &&
                    Math.Abs(o.Cell.X - t.Cell.X) <= 16 && Math.Abs(o.Cell.Y - t.Cell.Y) <= 16)
                    .OrderBy(o => (o.Cell.X - t.Cell.X) * (o.Cell.X - t.Cell.X) +
                                  (o.Cell.Y - t.Cell.Y) * (o.Cell.Y - t.Cell.Y))
                    .Select(o => o.Path).FirstOrDefault();
                nearby = candidate;
            }
            var label = t.Label;
            if (t.Kind == "exit")
            {
                if (!exitNumbers.TryGetValue(t.Cell, out int number))
                {
                    number = exitNumbers.Count + 1;
                    exitNumbers.Add(t.Cell, number);
                }
                label = $"Выход №{number}" + (tile ? " ?" : "");
            }
            result.Add(new(label, t.Kind, t.Source, t.Cell.X, t.Cell.Y, state, distance, points, t.Path, nearby, colors[t.Cell],
                tile && points.Length != 0 && field.BeyondClosest(points[^1])));
        }
        return result;
    }

    // One incremental reverse search per goal. Store one direction byte per
    // visited cell in lazily allocated pages, not a full cost array for every destination.
    internal sealed class Connector(Poe2Live.TerrainData map, PathCell anchor, int clearance)
    {
        readonly Field field = new(map,new Target(anchor,"","","",""),clearance);

        public string Trace(PathCell player, out PathCell[] path)
        {
            field.Trace(player,16000,out path,out _,out var status);
            return status;
        }
    }

    sealed class Field
    {
        static readonly (int X, int Y)[] Steps =
            [(1,0), (-1,0), (0,1), (0,-1), (1,1), (-1,-1), (1,-1), (-1,1)];
        readonly TerrainCellReader grid;
        readonly Queue<int> frontier = new();
        readonly PriorityQueue<(int Cell, byte Direction),float> weighted = new();
        readonly Dictionary<int,float> pending = [];
        readonly Poe1Clearance? walls;
        readonly float[] weights = [];
        readonly int halfX, halfY;
        bool Empty => frontier.Count == 0 && weighted.Count == 0;
        readonly byte[][] pages;
        readonly int w;
        const int End = 9;
        readonly PriorityQueue<int, long> approaches = new();
        readonly PathCell target;
        readonly bool tile;
        long closestSquared = long.MaxValue;

        // The first walkable seed is globally closest. If our path ends farther
        // away, every closer component has been exhausted without reaching us.
        public bool BeyondClosest(PathCell end)
        {
            long dx = 2L*(end.X-target.X)+halfX, dy = 2L*(end.Y-target.Y)+halfY;
            return dx*dx + dy*dy > closestSquared;
        }

        byte Get(int i) => pages[i >> 12]?[i & 4095] ?? 0;
        void Visit(int i, byte direction, float cost = 0)
        {
            if (walls != null)
            {
                if (pending.TryGetValue(i,out float old) && old <= cost) return;
                pending[i] = cost;
                weighted.Enqueue((i,direction),cost);
                return;
            }
            (pages[i >> 12] ??= new byte[4096])[i & 4095] = direction;
            frontier.Enqueue(i);
        }

        public Field(Poe2Live.TerrainData map, Target goal, int radius)
        {
            var target = goal.Cell;
            bool tile = goal.AreaGoal;
            halfX = goal.HalfX;
            halfY = goal.HalfY;
            if (radius > 0)
            {
                walls = Poe1Clearance.For(map);
                weights = Poe1Clearance.Weights(radius);
            }
            grid = new(map);
            w = map.Width;
            this.target = target;
            this.tile = tile;
            pages = new byte[(map.Walkable.Length + 4095) >> 12][];
            if (tile || grid.Read(target.X, target.Y) != 0) Offer(target.X, target.Y);
            else
                foreach (var (dx, dy) in Steps.Take(4))
                    if (grid.Read(target.X+dx, target.Y+dy) != 0) Offer(target.X+dx, target.Y+dy);
        }

        void Offer(int x, int y)
        {
            if ((uint)x >= (uint)w || (uint)y >= (uint)grid.Height) return;
            long dx = 2L*(x-target.X)+halfX, dy = 2L*(y-target.Y)+halfY;
            approaches.Enqueue(y*w+x, dx*dx + dy*dy);
        }

        // Enumerate each cell once by increasing squared distance. The centre column
        // opens rows, each row expands outwards. Blocked cells still open successors.
        void NextApproach()
        {
            approaches.TryDequeue(out int cell, out long squared);
            int x = cell % w, y = cell / w;
            if (tile)
            {
                if (x == target.X)
                {
                    if (y <= target.Y) Offer(x, y-1);
                    if (y >= target.Y) Offer(x, y+1);
                }
                if (x <= target.X) Offer(x-1, y);
                if (x >= target.X) Offer(x+1, y);
            }
            if (grid.Read(x,y) != 0 && Get(cell) == 0)
            {
                closestSquared = Math.Min(closestSquared, squared);
                Visit(cell, End);
            }
            // A blocked object may be approached from any adjacent side.
            if (!tile)
                while (approaches.TryDequeue(out int side, out _)) Visit(side, End);
        }

        public int Trace(PathCell from, int budget, out PathCell[] path, out float length, out string status)
        {
            length = 0;
            path = [];
            int used = 0;
            if (grid.Read(from.X, from.Y) == 0) { status = "offGrid"; return 0; }
            int start = from.Y*w + from.X;
            while (Get(start) == 0 && used < budget)
            {
                if (Empty)
                {
                    if (approaches.Count == 0) break;
                    NextApproach();
                    used++;
                    continue;
                }
                used++;
                int u;
                float cost = 0;
                if (walls == null) u = frontier.Dequeue();
                else
                {
                    // Only finalised directions are traceable. Pending costs live
                    // just on the search boundary, not in a full grid per goal.
                    weighted.TryDequeue(out var step, out cost);
                    u = step.Cell;
                    if (Get(u) != 0) continue;
                    pending.Remove(u);
                    (pages[u >> 12] ??= new byte[4096])[u & 4095] = step.Direction;
                }
                int x = u % w, y = u / w;
                for (int i = 0; i < Steps.Length; i++)
                {
                    var (dx, dy) = Steps[i];
                    int v = u + dx + dy*w;
                    if (grid.Read(x+dx, y+dy) == 0 || Get(v) != 0) continue;
                    if (i >= 4 && (grid.Read(x+dx, y) == 0 || grid.Read(x, y+dy) == 0)) continue;
                    float score = walls == null ? 0 : cost + (i < 4 ? 1 : 1.41421356f)*walls.Cost(v,weights);
                    Visit(v, (byte)((i ^ 1) + 1),score);
                }
            }
            if (Get(start) == 0)
            {
                status = Empty && approaches.Count == 0 ? "unreachable" : "planning";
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
