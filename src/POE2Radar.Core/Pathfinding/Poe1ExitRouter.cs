using POE2Radar.Core.Game;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Pathfinding;

public sealed record ExitRoute(int Exits, string Status, float Distance, PathCell[] Points);

/// <summary>
/// Reverse multi-source Dijkstra. Once a cell is settled its next step leads to the
/// lowest-cost reachable exit. Advancing the player does not invalidate the search.
/// </summary>
public sealed class Poe1ExitRouter
{
    static readonly (int X, int Y)[] Steps =
        [(1,0), (-1,0), (0,1), (0,-1), (1,1), (-1,-1), (1,-1), (-1,1)];
    readonly HashSet<int> exits = [];
    readonly PriorityQueue<int, float> frontier = new();
    Poe2Live.TerrainData? map;
    float[] costs = [];
    // 0 = unseen, 1..8 = direction back to source, 9 = source, high bit = settled.
    byte[] next = [];
    uint generation;
    ExitRoute? cached;
    int clearance = -1;
    Poe1Clearance? walls;
    float[] weights = [];
    int lastStart = -1;

    public static bool IsExit(string path)
    {
        const StringComparison ic = StringComparison.OrdinalIgnoreCase;
        return (path.Contains("AreaTransition", ic) || path.Contains("/Transitions/", ic))
            && !path.Contains("Waypoint", ic) && !path.Contains("Portal", ic);
    }

    public ExitRoute Update(Poe1Live.Frame frame, int budget = 16000, int wallClearance = 0)
    {
        if (generation != frame.Generation || map != frame.Map)
        {
            generation = frame.Generation;
            clearance = -1;
            map = frame.Map;
            exits.Clear();
            frontier.Clear();
            cached = null;
            costs = [];
            next = [];
        }
        if (map == null) return new(0, "noMap", 0, []);
        int w = map.Width, h = map.Height;
        int Cell(XY p) => p.X >= 0 && p.Y >= 0 && p.X < w && p.Y < h ? (int)p.Y * w + (int)p.X : -1;
        bool added = false;
        foreach (var dot in frame.Objects)
        {
            if (dot.Grid is not { } p || !IsExit(dot.Path)) continue;
            int cell = Cell(p);
            if (cell >= 0) added |= exits.Add(cell);
        }
        if (exits.Count == 0) return new(0, "searching", 0, []);
        if (added || clearance != wallClearance)
        {
            clearance = wallClearance;
            walls = clearance > 0 ? Poe1Clearance.For(map) : null;
            weights = walls == null ? [] : Poe1Clearance.Weights(clearance);
            cached = null;
            frontier.Clear();
            if (next.Length == 0)
            {
                next = new byte[map.Walkable.Length];
                costs = new float[next.Length];
            }
            else Array.Clear(next);
            foreach (int target in exits)
            {
                if (map.Walkable[target] != 0) Seed(target);
                else
                {
                    // Some doors occupy a blocked cell. End beside it, never draw through it.
                    for (int i = 0; i < 4; i++)
                    {
                        int x = target % w + Steps[i].X, y = target / w + Steps[i].Y;
                        if ((uint)x < w && (uint)y < h && map.Walkable[y*w+x] != 0) Seed(y*w+x);
                    }
                }
            }
        }
        int start = Cell(frame.Grid);
        if (start < 0 || map.Walkable[start] == 0) return new(exits.Count, "offGrid", 0, []);
        if (cached != null && start == lastStart) return cached;

        // Limit work per render tick on large or disconnected maps.
        while (next[start] < 128 && budget-- > 0 && frontier.TryDequeue(out int u, out float distance))
        {
            if (next[u] >= 128) continue;
            next[u] |= 128;
            int x = u % w, y = u / w;
            for (int i = 0; i < Steps.Length; i++)
            {
                var (dx, dy) = Steps[i];
                int nx = x + dx, ny = y + dy;
                if ((uint)nx >= w || (uint)ny >= h) continue;
                int v = ny*w+nx;
                if (map.Walkable[v] == 0 || next[v] >= 128) continue;
                if (i >= 4 && (map.Walkable[u+dx] == 0 || map.Walkable[u+dy*w] == 0)) continue;
                float score = distance + (i < 4 ? 1f : 1.41421356f)*(walls?.Cost(v,weights) ?? 1f);
                if (next[v] != 0 && score >= costs[v]) continue;
                costs[v] = score;
                next[v] = (byte)((i ^ 1) + 1);
                frontier.Enqueue(v, score);
            }
        }
        if (next[start] < 128)
            return new(exits.Count, frontier.Count == 0 ? "unreachable" : "planning", 0, []);

        // Retain every turn; shortcuts across corners would cross blocked cells.
        var points = new List<PathCell>();
        float length = 0;
        int previous = -1;
        for (int u = start; ;)
        {
            int direction = (next[u] & 127) - 1;
            if (direction != previous) points.Add(new(u % w, u / w));
            if (direction == 8) break;
            length += direction < 4 ? 1 : 1.41421356f;
            previous = direction;
            u += Steps[direction].X + Steps[direction].Y * w;
        }
        lastStart = start;
        return cached = new(exits.Count, points.Count == 1 ? "arrived" : "ready",
            length, points.ToArray());
    }

    void Seed(int cell)
    {
        if (next[cell] != 0) return;
        costs[cell] = 0;
        next[cell] = 9;
        frontier.Enqueue(cell, 0);
    }
}
