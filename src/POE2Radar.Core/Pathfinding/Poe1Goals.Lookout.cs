using POE2Radar.Core.Game;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Pathfinding;

public sealed partial class Poe1Goals
{
    System.Collections.BitArray? entranceSide;

    bool OnEntranceSide(XY player) => entranceSide != null && terrain != null &&
        player.X >= 0 && player.Y >= 0 && player.X < terrain.Width && player.Y < terrain.Height &&
        entranceSide[(int)player.Y * terrain.Width + (int)player.X];

    // Lookout has three identical transitions. Two belong to boss_big.arm,
    // one on each side of the teleport. The third identifies the starting island.
    Target? LookoutEntrance(Poe1Live.Frame frame)
    {
        const string path = "Metadata/Terrain/Theopolis/CathedralRoof/Feature/cathedral_roof_sidetransition_v01_01.tdt";
        if (frame.Code != "MapWorldsLookout" || frame.Map is not { } map) return null;
        var doors = frame.Tiles.Where(t => t.Grid.HasValue && t.Path.Equals(path,StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Grid.GetValueOrDefault()).ToArray();
        if (doors.Length != 3) return null;
        var room = frame.Rooms.FirstOrDefault(r => r.Name.EndsWith("/boss_big.arm",StringComparison.OrdinalIgnoreCase));
        bool InRoom(XY p) => room != null && p.X >= room.MinX*23 && p.X < room.MaxX*23 &&
            p.Y >= room.MinY*23 && p.Y < room.MaxY*23;
        // Without a named room require the exact relative spacing observed in Lookout.
        var pairs = (from i in Enumerable.Range(0,3)
                     from j in Enumerable.Range(i+1,2-i)
                     let delta = XY.Abs(doors[i]-doors[j])
                     where room != null ? InRoom(doors[i]) && InRoom(doors[j]) :
                         Math.Max(delta.X,delta.Y) == 17*23 && Math.Min(delta.X,delta.Y) == 0
                     select (i,j)).ToArray();
        if (pairs.Length != 1) return null;
        var (left,right) = pairs[0];
        int w = map.Width, h = map.Height;
        int Approach(XY p)
        {
            int best = -1, distance = 23*23+1;
            for (int dy = -23; dy <= 23; dy++)
            for (int dx = -23; dx <= 23; dx++)
            {
                int x = (int)p.X+dx, y = (int)p.Y+dy, d = dx*dx+dy*dy;
                if (d >= distance || (uint)x >= (uint)w || (uint)y >= (uint)h || map.Walkable[y*w+x] == 0) continue;
                best = y*w+x;
                distance = d;
            }
            return best;
        }
        int start = Approach(doors[3-left-right]), a = Approach(doors[left]), b = Approach(doors[right]);
        if (start < 0 || a < 0 || b < 0) return null;
        // Four-way connectivity equals the route planner's diagonal policy (no corner cutting).
        var seen = new System.Collections.BitArray(map.Walkable.Length);
        var queue = new Queue<int>();
        void Add(int index)
        {
            if (seen[index] || map.Walkable[index] == 0) return;
            seen[index] = true;
            queue.Enqueue(index);
        }
        Add(start);
        while (queue.TryDequeue(out int pos))
        {
            if (pos%w > 0) Add(pos-1);
            if (pos%w < w-1) Add(pos+1);
            if (pos >= w) Add(pos-w);
            if (pos < map.Walkable.Length-w) Add(pos+w);
        }
        if (seen[a] == seen[b]) return null;
        entranceSide = seen;
        int cell = seen[a] ? a : b;
        return new Target(new PathCell(cell%w,cell/w), "Вход в Arena ?", "boss", "arenaDoor", path);
    }
}
