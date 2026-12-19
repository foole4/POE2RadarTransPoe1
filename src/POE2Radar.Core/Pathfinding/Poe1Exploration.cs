using System.Collections;
using POE2Radar.Core.Game;

namespace POE2Radar.Core.Pathfinding;

public sealed record ExplorationState(string Status, int Radius, int Goal, int Visited, int Total, PathCell[] Points);

// Only the render thread updates real coverage. Planning runs on a private copy
// so a proposed walk can never contribute to the player's progress.
public sealed class Poe1Exploration : IDisposable
{
    static readonly (int X,int Y)[] Steps = [(1,0),(-1,0),(0,1),(0,-1),(1,1),(-1,-1),(1,-1),(-1,1)];
    sealed class Section(Poe2Live.TerrainData map, int radius)
    {
        public readonly int W = map.Width, H = map.Height;
        public readonly BitArray Reachable = new(map.Walkable.Length);
        public readonly BitArray Seen = new(map.Walkable.Length);
        public int Total, Visited;
        readonly int[] spans = Enumerable.Range(-radius,2*radius+1)
            .Select(y => (int)Math.Sqrt(radius*radius-y*y)).ToArray();

        public void Flood(int start, CancellationToken token)
        {
            var queue = new Queue<int>();
            void Add(int i)
            {
                if (Reachable[i] || map.Walkable[i] == 0) return;
                Reachable[i] = true;
                queue.Enqueue(i);
            }
            Add(start);
            while (queue.TryDequeue(out int i))
            {
                if ((Total++ & 4095) == 0) token.ThrowIfCancellationRequested();
                if (i%W > 0) Add(i-1);
                if (i%W < W-1) Add(i+1);
                if (i >= W) Add(i-W);
                if (i < W*(H-1)) Add(i+W);
            }
        }

        // For moving circles only the newly exposed part of each row needs marking.
        public int Mark(BitArray bits, int cell, int previous, int[]? fog = null)
        {
            int x = cell%W, y = cell/W, added = 0;
            for (int row = Math.Max(0,y-radius); row <= Math.Min(H-1,y+radius); row++)
            {
                int span = spans[row-y+radius];
                int left = Math.Max(0,x-span), right = Math.Min(W-1,x+span);
                int old = row-previous/W+radius;
                if (previous >= 0 && (uint)old < spans.Length)
                {
                    int lo = previous%W-spans[old], hi = previous%W+spans[old];
                    if (lo <= left) left = Math.Max(left,hi+1);
                    else if (hi >= right) right = Math.Min(right,lo-1);
                }
                for (int k = row*W+left; k <= row*W+right; k++)
                {
                    if (!Reachable[k] || bits[k]) continue;
                    bits[k] = true;
                    if (fog != null) fog[k >> 5] &= ~(1 << (k & 31));
                    added++;
                }
            }
            return added;
        }

        public bool Clear(int a, int b)
        {
            int x = a%W, y = a/W, dx = b%W-x, dy = b/W-y;
            int n = Math.Max(Math.Abs(dx),Math.Abs(dy)), prior = a;
            for (int i = 1; i <= n; i++)
            {
                int nx = x+(int)Math.Round(dx*(double)i/n), ny = y+(int)Math.Round(dy*(double)i/n);
                if (!Reachable[ny*W+nx] || !Reachable[ny*W+prior%W] || !Reachable[prior/W*W+nx]) return false;
                prior = ny*W+nx;
            }
            return true;
        }

        // Count the same circle as Mark without altering the proposed coverage.
        // Each packed word contains only reachable cells still hidden by fog.
        int Gain(int[] fog, int x, int y)
        {
            int count = 0;
            for (int row = Math.Max(0,y-radius); row <= Math.Min(H-1,y+radius); row++)
            {
                int span = spans[row-y+radius];
                int left = row*W + Math.Max(0,x-span);
                int right = row*W + Math.Min(W-1,x+span);
                int first = left >> 5, last = right >> 5;
                uint lo = uint.MaxValue << (left & 31);
                uint hi = uint.MaxValue >> (31-(right & 31));
                if (first == last)
                    count += System.Numerics.BitOperations.PopCount((uint)fog[first] & lo & hi);
                else
                {
                    count += System.Numerics.BitOperations.PopCount((uint)fog[first] & lo);
                    for (int i = first+1; i < last; i++)
                        count += System.Numerics.BitOperations.PopCount((uint)fog[i]);
                    count += System.Numerics.BitOperations.PopCount((uint)fog[last] & hi);
                }
            }
            return count;
        }

        // Compare new area per travel cost at reachable viewpoints, including
        // viewpoints already visited by the edge of an earlier circle.
        public List<int> Plan(int start, BitArray covered, int remaining, int clearance, CancellationToken token)
        {
            var walls = clearance > 0 ? new Poe1Clearance(map) : null;
            var weights = Poe1Clearance.Weights(clearance);
            var path = new List<int> { start };
            var fog = new int[(Reachable.Length+31)/32];
            new BitArray(covered).Not().And(Reachable).CopyTo(fog,0);
            int spacing = Math.Max(2,radius/4), columns = (W+spacing-1)/spacing;
            var sampled = new int[columns*((H+spacing-1)/spacing)];
            int pass = 0;
            var direction = new byte[Reachable.Length];
            var touched = new List<int>();
            var queue = new PriorityQueue<(int Cell,byte Back),float>();
            var fifo = new Queue<(int Cell,float Distance)>();
            void Push(int cell, byte back, float cost)
            {
                if (walls != null) queue.Enqueue((cell,back),cost);
                else
                {
                    direction[cell] = back;
                    touched.Add(cell);
                    fifo.Enqueue((cell,cost));
                }
            }
            bool Pop(out int cell,out float cost)
            {
                cost = 0;
                if (walls == null)
                {
                    bool found = fifo.TryDequeue(out var next);
                    (cell,cost) = next;
                    return found;
                }
                while (queue.TryDequeue(out var node,out cost))
                {
                    if (direction[node.Cell] != 0) continue;
                    cell = node.Cell;
                    direction[cell] = node.Back;
                    touched.Add(cell);
                    return true;
                }
                cell = -1;
                return false;
            }
            var leg = new List<int>();
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                foreach (int i in touched) direction[i] = 0;
                touched.Clear();
                queue.Clear();
                fifo.Clear();
                Push(path[^1],9,0);
                pass++;
                int end = -1;
                bool checkedHidden = false;
                float best = 0, horizon = float.PositiveInfinity;
                while (Pop(out int u,out float cost))
                {
                    if ((touched.Count & 2047) == 0) token.ThrowIfCancellationRequested();
                    if (cost > horizon) break;
                    int x = u%W, y = u/W;
                    // Sample one low-cost point per small block. Always examine
                    // the first hidden cell too, even for a one-cell remnant.
                    int bucket = y/spacing*columns + x/spacing;
                    bool fallback = !checkedHidden && !covered[u];
                    if (sampled[bucket] != pass || fallback)
                    {
                        sampled[bucket] = pass;
                        checkedHidden |= fallback;
                        int gain = Math.Min(remaining,Gain(fog,x,y));
                        if (gain > 0)
                        {
                            // Allow enough look-ahead to prefer a broad unexplored
                            // area over detouring for a sliver at the circle rim.
                            horizon = Math.Min(horizon,cost+2.5f*radius);
                            float score = gain/(cost+radius*.45f);
                            if (score > best)
                            {
                                best = score;
                                end = u;
                            }
                            if (gain == remaining) break;
                        }
                    }
                    for (int k = 0; k < Steps.Length; k++)
                    {
                        var (dx,dy) = Steps[k];
                        int v = u+dx+dy*W;
                        if ((uint)(x+dx) >= W || (uint)(y+dy) >= H || direction[v] != 0 || !Reachable[v]) continue;
                        if (k >= 4 && (!Reachable[u+dx] || !Reachable[u+dy*W])) continue;
                        float step = (k < 4 ? 1f : 1.41421356f)*(walls?.Cost(v,weights) ?? 1f);
                        Push(v,(byte)((k^1)+1),cost+step);
                    }
                }
                if (end < 0) throw new InvalidOperationException("Unreachable exploration cell");
                leg.Clear();
                for (int v = end; v != path[^1];)
                {
                    leg.Add(v);
                    var (dx,dy) = Steps[direction[v]-1];
                    v += dx+dy*W;
                }
                // Stop as soon as the moving circle has revealed the useful
                // area. Do not walk the last few steps into an already visible end.
                int useful = path.Count;
                for (int i = leg.Count-1; i >= 0 && remaining > 0; i--)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    int added = Mark(covered,leg[i],path[^1],fog);
                    remaining -= added;
                    path.Add(leg[i]);
                    if (added > 0) useful = path.Count;
                }
                path.RemoveRange(useful,path.Count-useful);
            }
            return path;
        }
    }

    uint generation;
    Poe2Live.TerrainData? terrain;
    int radius, goal, margin, last = -1, cursor;
    Section? section;
    readonly List<int> history = [];
    Task<Section>? loading;
    Task<List<int>>? planning;
    CancellationTokenSource? cancel;
    List<int>? walk;
    int renderedCell = -1;
    PathCell[] rendered = [];

    void Stop()
    {
        cancel?.Cancel();
        cancel?.Dispose();
        cancel = null;
        planning = null;
        walk = null;
        renderedCell = -1;
        rendered = [];
        cursor = 0;
    }

    public void Dispose() => Stop();

    public ExplorationState? Update(Poe1Live.Frame frame, bool enabled, int percent, int range, int clearance)
    {
        if (terrain != frame.Map || generation != frame.Generation || !enabled)
        {
            Stop();
            terrain = frame.Map;
            generation = frame.Generation;
            section = null;
            loading = null;
            history.Clear();
            last = -1;
        }
        if (!enabled || frame.Map is not { } map) return null;
        ExplorationState State(string status, PathCell[]? points = null) =>
            new(status,range,percent,section?.Visited ?? 0,section?.Total ?? 0,points ?? []);
        int w = map.Width, x = (int)frame.Grid.X, y = (int)frame.Grid.Y;
        if ((uint)x >= w || (uint)y >= map.Height || map.Walkable[y*w+x] == 0) return State("offGrid");
        int cell = y*w+x;
        if (last != cell) history.Add(cell);
        if (radius != range || goal != percent || margin != clearance)
        {
            Stop();
            loading = null;
            if (radius != range) section = null;
            radius = range;
            goal = percent;
            margin = clearance;
        }
        if (loading is { IsCompleted: true })
        {
            if (!loading.IsCompletedSuccessfully) return State("error");
            section = loading.Result;
            loading = null;
            int prev = -1;
            foreach (int pos in history)
            {
                if (!section.Reachable[pos]) continue;
                section.Visited += section.Mark(section.Seen,pos,prev);
                prev = pos;
            }
            last = cell;
        }
        if (section == null || !section.Reachable[cell])
        {
            if (loading == null)
            {
                Stop();
                section = null;
                var token = (cancel = new()).Token;
                loading = Task.Run(() => {
                    var area = new Section(map,range);
                    area.Flood(cell,token);
                    return area;
                },token);
            }
            last = cell;
            return State("mapping");
        }
        var current = section;
        if (last != cell)
        {
            current.Visited += current.Mark(current.Seen,cell,last);
            last = cell;
        }
        int remaining = (int)Math.Ceiling(current.Total*percent/100d)-current.Visited;
        if (remaining <= 0) { Stop(); return State("complete"); }
        if (planning is { IsCompleted: true })
        {
            if (!planning.IsCompletedSuccessfully) return State("error");
            walk = planning.Result;
            planning = null;
        }
        if (walk is { } route)
        {
            if (cell == renderedCell) return State("ready",rendered);
            int best = -1, distance = int.MaxValue;
            for (int i = cursor; i < Math.Min(route.Count,cursor+Math.Max(64,range*2)); i++)
            {
                int dx = route[i]%w-x, dy = route[i]/w-y;
                int d = dx*dx+dy*dy;
                if (d >= distance || d > range*range || !current.Clear(cell,route[i])) continue;
                best = i;
                distance = d;
                if (d == 0) break;
            }
            if (best >= 0 && (best < route.Count-1 || distance > 0))
            {
                cursor = best;
                var points = new List<PathCell> { new(x,y) };
                for (int i = best; i < route.Count; i++)
                {
                    int v = route[i];
                    if (i == best && v == cell) continue;
                    if (i > best && i+1 < route.Count && route[i+1]-v == v-route[i-1]) continue;
                    points.Add(new(v%w,v/w));
                }
                renderedCell = cell;
                rendered = points.ToArray();
                return State("ready",rendered);
            }
            Stop();
        }
        if (planning == null)
        {
            Stop();
            var token = (cancel = new()).Token;
            var coverage = new BitArray(current.Seen);
            planning = Task.Run(() => current.Plan(cell,coverage,remaining,clearance,token),token);
        }
        return State("planning");
    }
}
