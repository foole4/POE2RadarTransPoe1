using System.Collections;
using POE2Radar.Core.Game;

namespace POE2Radar.Core.Pathfinding;

public sealed record ExplorationState(string Status, int Radius, int Goal, int Visited, int Total, PathCell[] Points, string Layout, bool Resumed, bool DiskError);

// Only the render thread updates real coverage. Planning runs on a private copy
// so a proposed walk can never contribute to the player's progress.
public sealed partial class Poe1Exploration : IDisposable
{
    static readonly (int X,int Y)[] Steps = [(1,0),(-1,0),(0,1),(0,-1),(1,1),(-1,-1),(1,-1),(-1,1)];
    sealed class Section(Poe2Live.TerrainData map, int radius)
    {
        public readonly int W = map.Width, H = map.Height;
        public readonly BitArray Reachable = new(map.Walkable.Length);
        public readonly BitArray Seen = new(map.Walkable.Length);
        public int Total, Visited;
        static int[] Circle(int r) => Enumerable.Range(-r,2*r+1)
            .Select(y => (int)Math.Sqrt(r*r-y*y)).ToArray();
        readonly int[] spans = Circle(radius);
        readonly int[] unseen = new int[(map.Walkable.Length+31)/32];
        readonly List<(int Left,int Right)>?[] runs = new List<(int,int)>?[map.Height];

        public IEnumerable<(int X,int Y,int End)> Fog(int top,int bottom)
        {
            for (int y=Math.Max(0,top); y<Math.Min(H,bottom); y++)
            {
                if (runs[y] is not { } row)
                {
                    runs[y] = row = [];
                    int left = -1;
                    for (int x=0; x<=W; x++)
                    {
                        int k = y*W+x;
                        if (x<W && (unseen[k>>5] & (1<<(k&31)))!=0)
                        {
                            if (left<0) left=x;
                        }
                        else if (left>=0) { row.Add((left,x)); left=-1; }
                    }
                }
                foreach (var run in row) yield return (run.Left,y,run.Right);
            }
        }

        public void Flood(int start, CancellationToken token)
        {
            var queue = new Queue<int>();
            void Add(int i)
            {
                if (Reachable[i] || map.Walkable[i] == 0) return;
                Reachable[i] = true;
                unseen[i>>5] |= 1<<(i&31);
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

        public void TrimExterior(int depth, CancellationToken token)
        {
            if (depth<=0) return;
            // Flood only exterior void. Enclosed holes are not map boundaries.
            var outside = new BitArray(Reachable.Length);
            var queue = new Queue<int>();
            var rim = new Queue<int>();
            void Visit(int k)
            {
                if (outside[k]) return;
                outside[k]=true;
                if (Reachable[k]) rim.Enqueue(k);
                else if (map.Walkable[k]==0) queue.Enqueue(k);
            }
            void Expand(int k)
            {
                if (k%W>0) Visit(k-1);
                if (k%W<W-1) Visit(k+1);
                if (k>=W) Visit(k-W);
                if (k<W*(H-1)) Visit(k+W);
            }
            for (int x=0;x<W;x++) { Visit(x); Visit((H-1)*W+x); }
            for (int y=0;y<H;y++) { Visit(y*W); Visit(y*W+W-1); }
            int steps=0;
            while (queue.TryDequeue(out int k))
            {
                if ((steps++ & 4095)==0) token.ThrowIfCancellationRequested();
                Expand(k);
            }
            var ignored = new List<int>();
            for (int layer=0;layer<depth && rim.Count>0;layer++)
            {
                token.ThrowIfCancellationRequested();
                for (int n=rim.Count;n>0;n--)
                {
                    int cell=rim.Dequeue();
                    ignored.Add(cell);
                    Expand(cell);
                }
            }
            if (ignored.Count>=Total) return;
            // Keep reachable for transit, exclude from both numerator and denominator.
            Total-=ignored.Count;
            foreach (int cell in ignored)
            {
                Seen[cell]=true;
                unseen[cell>>5] &= ~(1<<(cell&31));
            }
        }

        // For moving circles only the newly exposed part of each row needs marking.
        public int Mark(BitArray bits, int cell, int previous)
        {
            int unused = 0;
            return Mark(bits,cell,previous,null,ref unused);
        }

        int Mark(BitArray bits, int cell, int previous, int[]? fog, ref int pending)
        {
            var circle = spans;
            int r = circle.Length/2;
            int x = cell%W, y = cell/W, added = 0;
            for (int row = Math.Max(0,y-r); row <= Math.Min(H-1,y+r); row++)
            {
                int span = circle[row-y+r];
                int left = Math.Max(0,x-span), right = Math.Min(W-1,x+span);
                int old = row-previous/W+r;
                if (previous >= 0 && (uint)old < circle.Length)
                {
                    int lo = previous%W-circle[old], hi = previous%W+circle[old];
                    if (lo <= left) left = Math.Max(left,hi+1);
                    else if (hi >= right) right = Math.Min(right,lo-1);
                }
                for (int k = row*W+left; k <= row*W+right; k++)
                {
                    if (!Reachable[k] || bits[k]) continue;
                    bits[k] = true;
                    // Coverage spans regions. Only a set bit belongs to the active
                    // region, so consume it and its outstanding count together.
                    if (fog != null)
                    {
                        ref int word = ref fog[k >> 5];
                        int mask = 1 << (k & 31);
                        if ((word & mask) != 0)
                        {
                            word &= ~mask;
                            pending--;
                        }
                    }
                    else
                    {
                        unseen[k>>5] &= ~(1<<(k&31));
                        runs[row] = null;
                    }
                    added++;
                }
            }
            return added;
        }

        public int NewArea(int cell) => Gain(unseen,cell%W,cell/W);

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
            int r = spans.Length/2;
            int count = 0;
            for (int row = Math.Max(0,y-r); row <= Math.Min(H-1,y+r); row++)
            {
                int span = spans[row-y+r];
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

        sealed class Region
        {
            public readonly List<int> Cells = [];
            public readonly List<Region> Children = [];
            public int Depth;
        }

        // Walking-distance bands split at forks. Finish shorter branches before
        // taking the branch leading farthest from the entry.
        IEnumerable<Region> Sweep(int start, CancellationToken token)
        {
            var labels = new int[Reachable.Length];
            var order = new List<int>(Total) { start };
            labels[start] = -1;
            int width = Math.Max(64, 3*radius), layerEnd = 1, depth = 0;
            IEnumerable<int> Neighbours(int u)
            {
                if (u%W > 0) yield return u-1;
                if (u%W < W-1) yield return u+1;
                if (u >= W) yield return u-W;
                if (u < W*(H-1)) yield return u+W;
            }
            for (int i=0; i<order.Count; i++)
            {
                if ((i & 4095)==0) token.ThrowIfCancellationRequested();
                if (i == layerEnd) { depth++; layerEnd = order.Count; }
                foreach (int v in Neighbours(order[i]))
                {
                    if (!Reachable[v] || labels[v]!=0) continue;
                    labels[v] = -1-(depth+1)/width;
                    order.Add(v);
                }
            }
            var regions = new List<Region>();
            foreach (int seed in order)
            {
                int band = labels[seed];
                if (band >= 0) continue;
                var region = new Region { Depth = -band };
                regions.Add(region);
                labels[seed] = regions.Count;
                region.Cells.Add(seed);
                int parent = 0;
                for (int i=0; i<region.Cells.Count; i++)
                {
                    if ((i & 4095)==0) token.ThrowIfCancellationRequested();
                    foreach (int v in Neighbours(region.Cells[i]))
                    {
                        if (labels[v] == band)
                        {
                            labels[v] = regions.Count;
                            region.Cells.Add(v);
                        }
                        else if (parent==0 && labels[v]>0 && labels[v]<regions.Count)
                            parent = labels[v];
                    }
                }
                if (parent>0) regions[parent-1].Children.Add(region);
            }
            for (int i=regions.Count-1; i>=0; i--)
                foreach (var child in regions[i].Children)
                    regions[i].Depth = Math.Max(regions[i].Depth,child.Depth);
            var stack = new Stack<Region>();
            stack.Push(regions[0]);
            while (stack.TryPop(out var region))
            {
                yield return region;
                foreach (var child in region.Children.OrderByDescending(c=>c.Depth))
                    stack.Push(child);
            }
        }

        // Compare new area per travel cost at reachable viewpoints, including
        // viewpoints already visited by the edge of an earlier circle.
        public List<int> Plan(int start, BitArray covered, int remaining, int allowance, int clearance, bool resume, int avoid, CancellationToken token)
        {
            var walls = clearance > 0 ? new Poe1Clearance(map) : null;
            var weights = Poe1Clearance.Weights(clearance);
            var path = new List<int> { start };
            var fog = new int[(Reachable.Length+31)/32];
            using var sweep = Sweep(start,token).GetEnumerator();
            int pending = 0;
            bool Local(int k) => (fog[k >> 5] & (1 << (k & 31))) != 0;
            int spacing = Math.Max(2,radius/4), columns = (W+spacing-1)/spacing;
            var sampled = new int[columns*((H+spacing-1)/spacing)];
            int pass = 0;
            var direction = new byte[Reachable.Length];
            var touched = new List<int>();
            var queue = new PriorityQueue<(int Cell,byte Back),float>();
            var fifo = new Queue<(int Cell,float Distance)>();
            void Push(int cell, byte back, float cost)
            {
                if (walls != null || avoid >= 0) queue.Enqueue((cell,back),cost);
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
                if (walls == null && avoid < 0)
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
                // Ignore small fringes only within the global uncovered budget.
                // They stay unseen and never contribute to actual or predicted visits.
                while (true)
                {
                    if (pending>0)
                    {
                        int fringe = Math.Min(radius*radius/8, sweep.Current.Cells.Count/20);
                        if (pending>fringe || pending>allowance) break;
                        allowance -= pending;
                        foreach (int k in sweep.Current.Cells) fog[k>>5] &= ~(1<<(k&31));
                        pending = 0;
                    }
                    if (!sweep.MoveNext()) throw new InvalidOperationException("Missing exploration region");
                    foreach (int k in sweep.Current.Cells)
                    {
                        if (covered[k]) continue;
                        fog[k >> 5] |= 1 << (k & 31);
                        pending++;
                    }
                }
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
                    // On re-entry reconnect by path cost to the nearest frontier.
                    if (resume && !covered[u]) { end = u; break; }
                    if (cost > horizon) break;
                    int x = u%W, y = u/W;
                    // Sample one low-cost point per small block. Always examine
                    // the first hidden cell too, even for a one-cell remnant.
                    int bucket = y/spacing*columns + x/spacing;
                    bool fallback = !checkedHidden && Local(u);
                    if (!resume && (sampled[bucket] != pass || fallback))
                    {
                        sampled[bucket] = pass;
                        checkedHidden |= fallback;
                        int gain = Math.Min(remaining,Gain(fog,x,y));
                        if (gain > 0)
                        {
                            // Allow enough look-ahead to prefer a broad unexplored
                            // area within the current region.
                            horizon = Math.Min(horizon,cost+1.15f*radius);
                            // Prefer nearby gaps and continuous sweeps over switching
                            // sides for a slightly larger patch.
                            float score = MathF.Sqrt(gain)/(cost+radius*.30f);
                            int tail = path[^1], behind = path[Math.Max(0,path.Count-1-radius/2)];
                            int dx0 = x-tail%W, dy0 = y-tail/W;
                            if (dx0*(tail%W-behind%W)+dy0*(tail/W-behind/W)<0)
                                score *= .65f;
                            if (score > best)
                            {
                                best = score;
                                end = u;
                            }
                            if (gain == Math.Min(remaining,pending)) { end=u; break; }
                        }
                    }
                    for (int k = 0; k < Steps.Length; k++)
                    {
                        var (dx,dy) = Steps[k];
                        int v = u+dx+dy*W;
                        if ((uint)(x+dx) >= W || (uint)(y+dy) >= H || direction[v] != 0 || !Reachable[v]) continue;
                        if (k >= 4 && (!Reachable[u+dx] || !Reachable[u+dy*W])) continue;
                        float step = (k < 4 ? 1f : 1.41421356f)*(walls?.Cost(v,weights) ?? 1f);
                        if (avoid >= 0 && pass == 1)
                        {
                            int ax = v%W-avoid%W, ay = v/W-avoid/W;
                            if (ax*ax+ay*ay <= 36) step += 30;
                        }
                        Push(v,(byte)((k^1)+1),cost+step);
                    }
                }
                if (end < 0 || end == path[^1])
                    throw new InvalidOperationException($"No exploration step from {path[^1]}, pending={pending}, remaining={remaining}, pass={pass}");
                resume = false;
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
                    int added = Mark(covered,leg[i],path[^1],fog,ref pending);
                    remaining -= added;
                    path.Add(leg[i]);
                    if (added > 0) useful = path.Count;
                }
                path.RemoveRange(useful,path.Count-useful);
            }
            return path;
        }
    }

    // Enumerate on the render thread only. Simulated coverage never affects this mask.
    public IEnumerable<(int X,int Y,int End)> Fog(int top,int bottom) =>
        section?.Fog(top,bottom) ?? Enumerable.Empty<(int,int,int)>();

    uint generation;
    Poe2Live.TerrainData? terrain;
    int radius, goal, margin, inset, last = -1, cursor;
    Section? section;
    readonly List<int> history = [];
    Task<Section>? loading;
    Task<List<int>>? planning;
    public string? Failure => (loading?.Exception ?? planning?.Exception)?.GetBaseException().Message;
    CancellationTokenSource? cancel;
    List<int>? walk;
    Poe1Goals.Connector? connector;
    int blocked = -1, joinIndex = -1;

    public void Recover()
    {
        // Retry a failed worker without discarding recorded coverage.
        if (loading is { IsCompleted:true, IsCompletedSuccessfully:false })
        {
            loading=null;
            Stop();
            return;
        }
        if (planning is { IsCompleted:true, IsCompletedSuccessfully:false } || connector!=null && rendered.Length<2)
        {
            Stop();
            return;
        }
        if (walk == null || terrain == null || last < 0 || rendered.Length < 2) return;
        var next = rendered[1];
        int w = terrain.Width;
        int dx = next.X-last%w, dy = next.Y-last/w;
        double scale = Math.Min(1,8/Math.Max(1,Math.Sqrt(dx*dx+dy*dy)));
        Stop();
        blocked = last+(int)Math.Round(dx*scale)+w*(int)Math.Round(dy*scale);
    }
    int renderedCell = -1;
    PathCell[] rendered = [];

    void Stop()
    {
        cancel?.Cancel();
        cancel?.Dispose();
        cancel = null;
        planning = null;
        walk = null;
        connector = null;
        blocked = joinIndex = -1;
        renderedCell = -1;
        rendered = [];
        cursor = 0;
    }

    public void Dispose() { Stop(); SaveHistory(); }

    public ExplorationState? Update(Poe1Live.Frame frame, bool enabled, int percent, int range, int clearance, int edgeInset = 5)
    {
        if (terrain != frame.Map || generation != frame.Generation || !enabled)
        {
            Stop();
            SaveHistory();
            key = "";
            recorded.Clear();
            terrain = frame.Map;
            generation = frame.Generation;
            section = null;
            loading = null;
            history.Clear();
            last = -1;
        }
        if (!enabled || frame.Map is not { } map) return null;
        if (key.Length == 0) OpenHistory(frame,map);
        ExplorationState State(string status, PathCell[]? points = null) =>
            new(status,range,percent,section?.Visited ?? 0,section?.Total ?? 0,points ?? [],key[..12],resumed,diskError);
        int w = map.Width, x = (int)frame.Grid.X, y = (int)frame.Grid.Y;
        if ((uint)x >= w || (uint)y >= map.Height || map.Walkable[y*w+x] == 0) return State("offGrid");
        int cell = y*w+x;
        if (recorded.Add(cell)) { history.Add(cell); dirty = true; }
        if (dirty && Environment.TickCount64 >= nextSave) SaveHistory();
        if (radius != range || goal != percent || margin != clearance || inset != edgeInset)
        {
            Stop();
            loading = null;
            if (radius != range || inset != edgeInset) section = null;
            inset = edgeInset;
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
                    area.TrimExterior(edgeInset,token);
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
        int remaining = (int)Math.Ceiling((double)current.Total*percent/100)-current.Visited;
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
            // Ignore tiny gains on the edge of a circle while a larger gain
            // remains ahead. Keep the first useful step if only scraps remain.
            int threshold = percent==100 ? 1 : Math.Max(1,Math.Min(range*range/16,remaining/8));
            int firstUseful = -1;
            // Drop viewpoints whose entire useful footprint was already seen,
            // including coverage gained while walking off the planned line.
            while (cursor < route.Count)
            {
                int gain = current.NewArea(route[cursor]);
                if (gain>=threshold) break;
                if (gain>0 && firstUseful<0) firstUseful=cursor;
                cursor++;
            }
            if (cursor==route.Count && firstUseful>=0) cursor=firstUseful;
            if (cursor >= route.Count)
            {
                Stop();
                return State("planning");
            }
            int tolerance = Math.Clamp(range/6,3,9);
            int look = Math.Clamp(range,25,60);
            int best = -1;
            for (int i = cursor; i < Math.Min(route.Count,cursor+look); i++)
            {
                int dx = route[i]%w-x, dy = route[i]/w-y;
                int d = dx*dx+dy*dy;
                if (d > look*look || !current.Clear(cell,route[i])) continue;
                // A point inside the tolerance must not pull us back onto a
                // fully revealed return leg.
                int revealed = current.NewArea(route[i]);
                if (revealed==0) continue;
                // Keep a useful turn until its footprint is covered. Do not
                // advance onto a weaker return leg just because it is close.
                if (best>=0 && revealed < current.NewArea(route[best])) break;
                best = i;
                // Advance past bends already within reach, retaining the
                // unvisited tail when only the edge of the circle touched it.
                if (d > tolerance*tolerance) break;
            }
            var points = new List<PathCell> { new(x,y) };
            if (best >= 0)
            {
                connector = null;
                cursor = best;
                if (route[cursor] != cell) points.Add(new(route[cursor]%w,route[cursor]/w));
            }
            else
            {
                // The next useful viewpoint may be behind a wall. Keep its
                // approach field until line of sight returns.
                if (connector == null || joinIndex != cursor)
                {
                    joinIndex = cursor;
                    int anchor = route[cursor];
                    connector = new Poe1Goals.Connector(map,new(anchor%w,anchor/w),clearance);
                }
                string state = connector.Trace(new(x,y),out var bridge);
                if (state == "planning") return State("joining");
                if (state != "ready")
                {
                    // A detour can invalidate the join point without invalidating coverage.
                    Stop();
                    return State("planning");
                }
                points.AddRange(bridge.Skip(1));
            }
            for (int i = cursor+1; i < route.Count; i++)
            {
                int v = route[i];
                if (i+1 < route.Count && route[i+1]-v == v-route[i-1]) continue;
                points.Add(new(v%w,v/w));
            }
            renderedCell = cell;
            rendered = points.ToArray();
            return State("ready",rendered);
        }
        if (planning == null)
        {
            int avoid = blocked;
            Stop();
            var token = (cancel = new()).Token;
            var coverage = new BitArray(current.Seen);
            bool resume = avoid < 0 && (resumed || history.Count > 1);
            int allowance = current.Total-current.Visited-remaining;
            planning = Task.Run(() => current.Plan(cell,coverage,remaining,allowance,clearance,resume,avoid,token),token);
        }
        return State("planning");
    }
}
