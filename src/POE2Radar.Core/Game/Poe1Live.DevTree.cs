using System.Text;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    static string Hex(long value) => $"0x{value:X}";
    static bool AddressOk(long p) => p is >= 0x10000 and < 0x7FFFFFFFFFFF && (p & 7) == 0;

    List<object> ComponentsForTree(nint entity)
    {
        var result = new List<object>();
        var table = Ptr(Ptr(entity + 8) + 0x28) + 0x28;
        var first = Ptr(table);
        long size = Ptr(table + 8) - first;
        if (first == 0 || size is <= 0 or > 4096 || size % 16 != 0) return result;
        Span<byte> name = stackalloc byte[64];
        for (int i = 0; i < size; i += 16)
        {
            var p = Ptr(first + i);
            int index = Value<int>(first + i + 8);
            if (p == 0 || index is < 0 or >= 256 || read(p,name) != name.Length) continue;
            int end = name.IndexOf((byte)0);
            if (end <= 0) continue;
            string component = Encoding.ASCII.GetString(name[..end]);
            if (component.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                result.Add(new { component, index, address = Hex(Component(entity,index)) });
        }
        return result;
    }

    public object CaptureDevTree(int pid, int width, int height)
    {
        var now = Environment.TickCount64;
        var frame = Sample(now);
        if (frame == null) throw new InvalidOperationException(Status);
        var game = Ptr(moduleBase + Slot);
        var current = Ptr(game + Current);
        var state = Ptr(current);
        var area = zone.Area;
        if (area == 0 || Ptr(state + Area) != area) throw new InvalidOperationException("Смена локации");
        var labels = ReadLabels(now,width,height);
        var ids = entityIds.ToLookup(pair => pair.Value, pair => pair.Key);
        var entities = frame.Objects.Select(o =>
        {
            var world = Value<XY>(Component(o.Address,0) + 0x2B8);
            bool consistent = Valid(world) && o.Grid is XY grid && XY.Distance(world / Poe2.WorldToGridRatio,grid) < 1;
            return new {
                address = Hex(o.Address), ids = ids[o.Address].ToArray(), o.Path, o.DisplayName, o.Item,
                o.Hp, o.MaxHp, o.Rarity, gridX = o.Grid?.X, gridY = o.Grid?.Y,
                worldX = consistent ? (float?)world.X : null, worldY = consistent ? (float?)world.Y : null,
                components = ComponentsForTree(o.Address)
            };
        }).ToArray();
        var ui = InspectUi(state,labels,width,height);
        if (ReadArea() != area || Ptr(area + Character) != zone.Player)
            throw new InvalidOperationException("Смена локации");
        return new {
            schema = "poe1-devtree/1", utc = DateTimeOffset.UtcNow, pid, width, height,
            frame.Code, frame.Name, frame.Generation, Status, Diagnostics, LabelStatus,
            roots = new {
                module = Hex(moduleBase), slot = Hex(Slot), game = Hex(game), currentOffset = Hex(Current),
                current = Hex(current), state = Hex(state), areaOffset = Hex(Area), area = Hex(area),
                info = Hex(Ptr(area + Info)), infoOffset = Hex(Info),
                playerOffset = Hex(Character), player = Hex(zone.Player), gridX = frame.Grid.X, gridY = frame.Grid.Y,
                treeOffset = Hex(frame.TreeOffset), gridOffset = Hex(frame.GridOffset),
                mapWidth = frame.Map?.Width, mapHeight = frame.Map?.Height, frame.TileStatus, labelList
            },
            entities, ui,
            tiles = frame.Tiles.Select(t => new { t.Path, gridX = t.Grid?.X, gridY = t.Grid?.Y,
                parts = t.Parts?.Select(p => new { p.X, p.Y }).ToArray() }).ToArray(),
            labels = labels.Select(l => new { element = Hex(l.Element), entity = Hex(l.Entity),
                l.Text, l.Path, l.Loot, l.Source, l.X, l.Y, l.Width, l.Height }).ToArray()
        };
    }

    // Inspect UI independently of FindLabels. Candidate nodes never drive input.
    object InspectUi(nint state, ScreenLabel[] labels, int width, int height)
    {
        const int limit = 12000;
        var pending = new Queue<(nint Address, string Path, int Depth)>();
        var seen = new HashSet<nint>();
        var probes = new HashSet<nint>();
        var nodes = new List<object>();
        bool truncated = false;
        void Add(long address, string path, int depth)
        {
            if (!AddressOk(address) || seen.Contains((nint)address)) return;
            if (seen.Count >= limit || depth > 48) { truncated = true; return; }
            seen.Add((nint)address);
            pending.Enqueue(((nint)address,path,depth));
        }
        foreach (var l in labels) Add(l.Element,"label/" + Hex(l.Element),0);
        // Look for UI elements in state and one indirection below it. Keep
        // rejected directory entries out of the actual child traversal budget.
        var tables = new List<(nint Address,string Path)> { (state,"state") };
        var directories = new HashSet<nint> { state };
        Span<byte> directory = stackalloc byte[0x2000];
        Span<byte> probe = stackalloc byte[0x80];
        var layouts = new List<object>();
        for (int t = 0; t < tables.Count; t++)
        {
            var table = tables[t];
            int count = ReadPrefix(table.Address,directory);
            for (int i = 0; i + 8 <= count; i += 8)
            {
                var p = (nint)BitConverter.ToInt64(directory[i..]);
                if (!AddressOk(p)) continue;
                if (t == 0 && i >= 0x100 && i < 0xC00 && directories.Add(p))
                    tables.Add((p,"state+" + Hex(i)));
                if (probes.Count >= 24000) { truncated = true; break; }
                if (!probes.Add(p) || read(p,probe) != probe.Length) continue;
                // A self pointer alone is weak evidence. Also report unfamiliar
                // layouts when a vector points to another self-linked object.
                for (int field = 8; field <= 0x60; field += 8)
                {
                    if (BitConverter.ToInt64(probe[field..]) != p) continue;
                    string source = table.Path + "+" + Hex(i);
                    if (field is 8 or 0x28) Add(p,source,0);
                    for (int vec = 8; vec <= probe.Length-24 && layouts.Count < 512; vec += 8)
                    {
                        long begin = BitConverter.ToInt64(probe[vec..]);
                        long end = BitConverter.ToInt64(probe[(vec+8)..]);
                        long cap = BitConverter.ToInt64(probe[(vec+16)..]);
                        if (!AddressOk(begin) || !AddressOk(end) || end <= begin || end > cap ||
                            cap - begin > 524288) continue;
                        var child = Ptr((nint)begin);
                        if (child == 0 || child == p || Ptr(child+field) != child) continue;
                        var backLinks = new List<string>();
                        for (int j = 8; j < 0x200; j += 8)
                            if (Ptr(child+j) == p) backLinks.Add(Hex(j));
                        layouts.Add(new { address = Hex(p), source, selfOffset = Hex(field),
                            vectorOffset = Hex(vec), vector = Hex(begin), count = (end-begin)/8,
                            firstChild = Hex(child), backLinks });
                    }
                }
            }
        }

        var header = new byte[0x400];
        var childData = new byte[4096 * 8];
        while (pending.TryDequeue(out var entry))
        {
            var (el,path,depth) = entry;
            int n = ReadPrefix(el,header);
            if (n < 0x180) continue;
            long At(int i) => BitConverter.ToInt64(header,i);
            int self = At(8) == el ? 8 : At(0x28) == el ? 0x28 : 0;
            if (self == 0) continue;
            int parentField = self == 8 ? 0xB8 : 0x148;
            if (self != 8 && (!AddressOk(At(0x148)) || Ptr((nint)At(0x148)+self) != At(0x148)) &&
                AddressOk(At(0x140)) && Ptr((nint)At(0x140)+self) == At(0x140)) parentField = 0x140;
            long parent = At(parentField);
            if (parent != 0 && !AddressOk(parent)) continue;
            Add(parent,path + "/..",depth+1);
            var children = new List<string>();
            long start = At(self+8), bytes = At(self+16)-start;
            if (AddressOk(start) && bytes > 0 && bytes % 8 == 0 && bytes <= 65536 * 8)
            {
                if (bytes > childData.Length) truncated = true;
                int count = read((nint)start,childData.AsSpan(0,(int)Math.Min(bytes,childData.Length)));
                for (int i = 0; i+8 <= count; i += 8)
                {
                    long child = BitConverter.ToInt64(childData,i);
                    if (!AddressOk(child)) continue;
                    children.Add(Hex(child));
                    Add(child,path + "/" + (i/8),depth+1);
                }
            }
            var links = new Dictionary<string,string>();
            var texts = new Dictionary<string,string>();
            for (int i = 0; i+8 <= n; i += 8)
            {
                if (entityPaths.ContainsKey((nint)At(i))) links[Hex(i)] = Hex(At(i));
                if (i < 0x100 || i+32 > n || texts.Count >= 6) continue;
                long len = At(i+16), cap = At(i+24);
                if (len is < 2 or > 256 || cap < len || cap > 4096 || (cap != 7 && !AddressOk(At(i)))) continue;
                string s = Text(cap == 7 ? el+i : (nint)At(i),(int)len);
                if (s.Length == len && s.Any(char.IsLetterOrDigit) && !s.Contains('�') &&
                    !s.Any(c => char.IsControl(c) && c != '\r' && c != '\n'))
                    texts[Hex(i)] = s;
            }
            uint flags = BitConverter.ToUInt32(header,self == 8 ? 0x168 : parentField+8);
            float? Number(int i) => i+4 <= n && float.IsFinite(BitConverter.ToSingle(header,i))
                ? BitConverter.ToSingle(header,i) : null;
            int pos = self == 8 ? 0x100 : 0xC0, size = self == 8 ? 0x270 : parentField+0x50;
            var box = TryBox(el,width,height,parentField,out var p,out var sz)
                ? new { x = p.X, y = p.Y, width = sz.X, height = sz.Y } : null;
            nodes.Add(new {
                address = Hex(el), path, parent = Hex(parent), children, selfOffset = Hex(self),
                parentOffset = Hex(parentField), childrenOffset = Hex(self+8), flags = Hex(flags),
                visibleBit = (flags & 0x800) != 0, localX = Number(pos), localY = Number(pos+4),
                localWidth = Number(size), localHeight = Number(size+4), box, texts, links
            });
        }
        return new { nodes, layouts, truncated, candidates = seen.Count, directoryProbes = probes.Count, directories = tables.Count };
    }
}
