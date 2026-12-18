using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record ScreenLabel(string Path, bool Loot, float X, float Y, float Width, float Height);
    public string LabelStatus { get; private set; } = "Ожидание";
    long nextLabels;
    // Candidate PoE1 layouts. Accept a list only after matching a label node
    // to a known entity in the current zone and checking its UI self pointer.
    readonly record struct LabelList(int Ui, int Root, int Head, int Element, int Entity);
    string labelSearch = "";
    LabelList? labelList;
    void ResetLabels() { labelList = null; nextLabels = 0; labelSearch = ""; }

    nint Head(nint state, LabelList list) =>
        Ptr(Ptr(Ptr(state + list.Ui) + list.Root) + list.Head);

    LabelList? FindLabels(nint state)
    {
        int tables = 0, rootsRead = 0, lists = 0, matches = 0;
        Span<byte> roots = stackalloc byte[0x480];
        Span<byte> fields = stackalloc byte[0x280];
        Span<byte> row = stackalloc byte[48];
        var visited = new HashSet<nint>();
        // Root and label can have different UI layouts. Confirm the actual
        // entity and element pair before relying on a list, not the root class.
        foreach (int ui in new[] { 0x8F0, 0x7E8, 0x8F8, 0x900, 0x8E8, 0x910, 0x908, 0x918, 0x920, 0x8E0, 0x8D8 })
        {
            var table = Ptr(state + ui);
            if (table == 0 || read(table + 0x400, roots) != roots.Length) continue;
            tables++;
            for (int r = 0; r < roots.Length && rootsRead < 512; r += 8)
            {
                var root = (nint)BitConverter.ToInt64(roots[r..]);
                if (root < 0x10000 || root >= 0x7FFFFFFFFFFF || !visited.Add(root)) continue;
                if (read(root + 0x180, fields) != fields.Length) continue;
                rootsRead++;
                for (int i = 0; i <= fields.Length - 16; i += 8)
                {
                    long count = BitConverter.ToInt64(fields[(i+8)..]);
                    if (count is < 1 or > 4096) continue;
                    var head = (nint)BitConverter.ToInt64(fields[i..]);
                    if (head < 0x10000 || head >= 0x7FFFFFFFFFFF || (head & 7) != 0) continue;
                    var node = Ptr(head);
                    if (node == 0 || node == head || Ptr(node+8) != head) continue;
                    lists++;
                    for (int k = 0; k < Math.Min(64L,count) && node != head && node != 0; k++)
                    {
                        if (read(node,row) != row.Length) break;
                        for (int e = 16; e <= 40; e += 8)
                        {
                            var owner = (nint)BitConverter.ToInt64(row[e..]);
                            if (!entityPaths.ContainsKey(owner)) continue;
                            matches++;
                            for (int j = 16; j <= 40; j += 8)
                            {
                                if (j == e) continue;
                                var el = (nint)BitConverter.ToInt64(row[j..]);
                                if (el < 0x10000 || el >= 0x7FFFFFFFFFFF || entityPaths.ContainsKey(el)) continue;
                                if (Ptr(el+0x28) == el || Ptr(el+8) == el)
                                    return new(ui, r+0x400, i+0x180, j, e);
                            }
                        }
                        node = Ptr(node);
                    }
                }
            }
        }
        labelSearch = $"таблиц {tables} · узлов {rootsRead} · списков {lists} · совпадений объектов {matches}";
        return null;
    }

    public ScreenLabel[] ReadLabels(long now, int width, int height)
    {
        var state = Ptr(Ptr(Ptr(moduleBase + Slot) + Current));
        if (width <= 0 || height <= 0 || state == 0 || zone.Area == 0 ||
            Ptr(state + Area) != zone.Area || entityPaths.Count == 0)
        {
            LabelStatus = "Ожидание объектов зоны";
            return [];
        }
        if (labelList == null && now >= nextLabels)
        {
            nextLabels = now + 2000;
            labelList = FindLabels(state);
        }
        if (labelList is not { } list)
        {
            LabelStatus = "Список надписей не найден · " + labelSearch;
            return [];
        }
        var head = Head(state, list);
        var seen = new HashSet<nint>();
        var result = new List<ScreenLabel>();
        int linked = 0;
        for (var node = Ptr(head); node != 0 && node != head && seen.Count < 1024 && seen.Add(node); node = Ptr(node))
        {
            var entity = Ptr(node + list.Entity);
            if (!entityPaths.TryGetValue(entity, out string? path)) continue;
            var element = Ptr(node + list.Element);
            if (element == 0) continue;
            linked++;
            XY pos, size;
            if (Ptr(element+8) == element)
            {
                if (!TryBox(element,width,height,0xB8,out pos,out size)) continue;
            }
            else if (!TryBox(element, width, height, 0x148, out pos, out size) &&
                     !TryBox(element, width, height, 0x140, out pos, out size)) continue;
            if (Metadata(entity) != path || Ptr(node+list.Element) != element) continue;
            bool loot = path.Contains("WorldItem", StringComparison.OrdinalIgnoreCase);
            result.Add(new(path, loot, pos.X, pos.Y, size.X, size.Y));
        }
        if (head == 0 || (linked == 0 && now >= nextLabels)) labelList = null;
        LabelStatus = $"UI +{list.Ui:X}/{list.Root:X}/{list.Head:X} · пара {list.Element:X}/{list.Entity:X} · записей {seen.Count} · связанных {linked} · видимых {result.Count}";
        return ReadArea() == zone.Area && Head(state,list) == head ? result.ToArray() : [];
    }

    bool TryBox(nint element, int width, int height, int parentOffset, out XY pos, out XY size)
    {
        pos = size = default;
        bool scroll = false;
        float sx = width / 2560f, sy = height / 1600f;
        bool modern = parentOffset == 0xB8;
        int sizeOffset = modern ? 0x270 : parentOffset + 0x50;
        int position = modern ? 0x100 : 0xC0, modifier = modern ? 0x108 : 0xA8;
        Span<byte> data = stackalloc byte[sizeOffset+8];
        for (int depth = 0; depth < 20; depth++)
        {
            if (read(element, data) != data.Length || BitConverter.ToInt64(data[(modern ? 8 : 0x28)..]) != element) return false;
            uint flags = BitConverter.ToUInt32(data[(modern ? 0x168 : parentOffset+8)..]);
            if ((flags & 0x800) == 0) return false;
            float mul = BitConverter.ToSingle(data[(modern ? 0x118 : 0xD8)..]);
            if (!(mul is > 0 and <= 10)) return false;
            XY scale = data[modern ? 0x172 : 0xB0] switch { 1 => new XY(sx), 2 => new XY(sy), 3 => new XY(sx,sy), _ => XY.One };
            scale *= mul;
            pos += new XY(BitConverter.ToSingle(data[position..]),BitConverter.ToSingle(data[(position+4)..])) * scale;
            if (scroll) pos += new XY(BitConverter.ToSingle(data[modifier..]),BitConverter.ToSingle(data[(modifier+4)..])) * scale;
            scroll = (flags & 0x400) != 0;
            if (depth == 0)
            {
                size = new XY(BitConverter.ToSingle(data[sizeOffset..]),BitConverter.ToSingle(data[(sizeOffset+4)..])) * scale;
                if (!(size.X >= 6 && size.X < width*.8f && size.Y >= 5 && size.Y < height*.3f)) return false;
            }
            element = (nint)BitConverter.ToInt64(data[parentOffset..]);
            if (element == 0) return depth > 0 && pos.X < width && pos.Y < height && pos.X+size.X > 0 && pos.Y+size.Y > 0;
            if (element < 0x10000 || element >= 0x7FFFFFFFFFFF) return false;
        }
        return false;
    }
}
