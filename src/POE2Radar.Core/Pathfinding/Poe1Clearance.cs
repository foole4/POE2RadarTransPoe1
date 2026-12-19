using POE2Radar.Core.Game;

namespace POE2Radar.Core.Pathfinding;

// Shared between the exit router and all goals. Compute exact squared Euclidean
// distances on demand, capped at the largest selectable clearance.
public sealed class Poe1Clearance
{
    public const int Limit = 12;
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Poe2Live.TerrainData,Poe1Clearance> Cache = new();
    public static Poe1Clearance For(Poe2Live.TerrainData map) => Cache.GetValue(map, m => new(m));

    readonly Poe2Live.TerrainData map;
    readonly byte[] squared;
    readonly byte[]?[] rows;

    internal Poe1Clearance(Poe2Live.TerrainData map)
    {
        this.map = map;
        squared = new byte[map.Walkable.Length];
        rows = new byte[map.Height][];
    }

    byte[] Row(int y)
    {
        if (rows[y] is { } known) return known;
        int w = map.Width, start = y*w;
        var result = new byte[w];
        int last = -1;
        for (int x = 0; x < w; x++)
        {
            if (map.Walkable[start+x] == 0) last = x;
            result[x] = (byte)Math.Min(Limit, x-last);
        }
        last = w;
        for (int x = w-1; x >= 0; x--)
        {
            if (result[x] == 0) last = x;
            result[x] = (byte)Math.Min((int)result[x], last-x);
        }
        return rows[y] = result;
    }

    int DistanceSquared(int cell)
    {
        if (squared[cell] != 0) return squared[cell];
        int x = cell % map.Width, y = cell / map.Width;
        int edge = Math.Min(Limit, Math.Min(y+1, map.Height-y));
        int best = edge*edge;
        for (int d = 0; d*d < best; d++)
        {
            int above = Row(y-d)[x], below = Row(y+d)[x];
            best = Math.Min(best, d*d + Math.Min(above*above, below*below));
        }
        return squared[cell] = (byte)best;
    }

    public static float[] Weights(int radius)
    {
        var values = new float[Limit*Limit+1];
        for (int i = 0; i < values.Length; i++)
        {
            float deficit = Math.Max(0, radius-MathF.Sqrt(i));
            values[i] = 1 + 4*deficit*deficit;
        }
        return values;
    }

    public float Cost(int cell, float[] weights) => weights[DistanceSquared(cell)];
}
