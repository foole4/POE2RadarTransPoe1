using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record ScreenLabel(string Path, bool Loot, float X, float Y, float Width, float Height);
    public string LabelStatus { get; private set; } = "Ожидание";
    long nextLabels;
    // Candidate PoE1 layouts. Accept a list only after matching a label node
    // to a known entity in the current zone and checking its UI self pointer.
    readonly record struct LabelList(int Ui, int Root, int Head);
    LabelList? labelList;
    void ResetLabels() { labelList = null; nextLabels = 0; }

    nint Head(nint state, LabelList list) =>
        Ptr(Ptr(Ptr(state + list.Ui) + list.Root) + list.Head);

    LabelList? FindLabels(nint state)
    {
        Span<byte> roots = stackalloc byte[0x280];
        Span<byte> fields = stackalloc byte[0x180];
        foreach (int ui in new[] { 0x8F0, 0x7E8, 0x8F8, 0x900, 0x8E8, 0x910 })
        {
            var table = Ptr(state + ui);
            if (table == 0 || read(table + 0x500, roots) != roots.Length) continue;
            for (int r = 0; r < roots.Length; r += 8)
            {
                var root = (nint)BitConverter.ToInt64(roots[r..]);
                if (root < 0x10000 || root >= 0x7FFFFFFFFFFF || Ptr(root + 0x28) != root) continue;
                if (read(root + 0x200, fields) != fields.Length) continue;
                for (int i = 0; i <= fields.Length - 16; i += 8)
                {
                    long count = BitConverter.ToInt64(fields[(i+8)..]);
                    if (count is < 1 or > 4096) continue;
                    var head = (nint)BitConverter.ToInt64(fields[i..]);
                    if (head < 0x10000 || head >= 0x7FFFFFFFFFFF) continue;
                    var node = Ptr(head);
                    for (int k = 0; k < Math.Min(8L,count) && node != head && node != 0; k++, node = Ptr(node))
                    {
                        var el = Ptr(node + 16);
                        if (el != 0 && Ptr(el + 0x28) == el && entityPaths.ContainsKey(Ptr(node + 24)))
                            return new(ui, r + 0x500, i + 0x200);
                    }
                }
            }
        }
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
            LabelStatus = "Список надписей не найден. Подойдите к предмету и покажите его подпись.";
            return [];
        }
        var head = Head(state, list);
        var seen = new HashSet<nint>();
        var result = new List<ScreenLabel>();
        int linked = 0;
        for (var node = Ptr(head); node != 0 && node != head && seen.Count < 1024 && seen.Add(node); node = Ptr(node))
        {
            var entity = Ptr(node + 24);
            if (!entityPaths.TryGetValue(entity, out string? path)) continue;
            var element = Ptr(node + 16);
            if (element == 0 || Ptr(element + 0x28) != element) continue;
            linked++;
            if (!TryBox(element, width, height, 0x148, out var pos, out var size) &&
                !TryBox(element, width, height, 0x140, out pos, out size)) continue;
            if (Metadata(entity) != path || Ptr(node+16) != element) continue;
            bool loot = path.Contains("WorldItem", StringComparison.OrdinalIgnoreCase);
            result.Add(new(path, loot, pos.X, pos.Y, size.X, size.Y));
        }
        if (head == 0 || (linked == 0 && now >= nextLabels)) labelList = null;
        LabelStatus = $"UI +{list.Ui:X}/{list.Root:X}/{list.Head:X} · записей {seen.Count} · связанных {linked} · видимых {result.Count}";
        return ReadArea() == zone.Area && Head(state,list) == head ? result.ToArray() : [];
    }

    bool TryBox(nint element, int width, int height, int parentOffset, out XY pos, out XY size)
    {
        pos = size = default;
        bool scroll = false;
        float sx = width / 2560f, sy = height / 1600f;
        Span<byte> data = stackalloc byte[0x1A0];
        for (int depth = 0; depth < 20; depth++)
        {
            if (read(element, data) != data.Length || BitConverter.ToInt64(data[0x28..]) != element) return false;
            uint flags = BitConverter.ToUInt32(data[(parentOffset+8)..]);
            if ((flags & 0x800) == 0) return false;
            float mul = BitConverter.ToSingle(data[0xD8..]);
            if (!(mul is > 0 and <= 10)) return false;
            XY scale = data[0xB0] switch { 1 => new XY(sx), 2 => new XY(sy), 3 => new XY(sx,sy), _ => XY.One };
            scale *= mul;
            pos += new XY(BitConverter.ToSingle(data[0xC0..]),BitConverter.ToSingle(data[0xC4..])) * scale;
            if (scroll) pos += new XY(BitConverter.ToSingle(data[0xA8..]),BitConverter.ToSingle(data[0xAC..])) * scale;
            scroll = (flags & 0x400) != 0;
            if (depth == 0)
            {
                size = new XY(BitConverter.ToSingle(data[(parentOffset+0x50)..]),BitConverter.ToSingle(data[(parentOffset+0x54)..])) * scale;
                if (!(size.X >= 6 && size.X < width*.8f && size.Y >= 5 && size.Y < height*.3f)) return false;
            }
            element = (nint)BitConverter.ToInt64(data[parentOffset..]);
            if (element == 0) return depth > 0 && pos.X < width && pos.Y < height && pos.X+size.X > 0 && pos.Y+size.Y > 0;
            if (element < 0x10000 || element >= 0x7FFFFFFFFFFF) return false;
        }
        return false;
    }
}
