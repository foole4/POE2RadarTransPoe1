using Ui = POE2Radar.Core.Game.Poe1Offsets.Ui;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    static bool IsLootPath(string path) => path.Contains("/WorldItem",StringComparison.OrdinalIgnoreCase);

    public sealed record ScreenLabel(string Path, bool Loot, float X, float Y, float Width, float Height)
    {
        [System.Text.Json.Serialization.JsonIgnore] public long Entity { get; init; }
        [System.Text.Json.Serialization.JsonIgnore] public long Element { get; init; }
        public string? Text { get; init; }
        public string Source { get; init; } = "UI";
    }
    private nint LabelState => Ptr(Ptr(Ptr(moduleBase + Slot) + Current));

    public bool IsCurrentHover(ScreenLabel label)
    {
        var state = LabelState;
        if (state == 0 || zone.Area == 0 || Ptr(state+Area) != zone.Area || label.Element == 0 ||
            Ptr(state+Ui.Hover) != label.Element || !entityPaths.TryGetValue((nint)label.Entity,out var path) ||
            path != label.Path || Metadata((nint)label.Entity) != path) return false;
        foreach (int offset in UiRoots)
        {
            var ground = Ptr(Ptr(state+offset)+Ui.Ground);
            if (ground != 0 && Ptr(ground+Ui.HoveredLabel) == label.Element) return true;
        }
        return false;
    }

    public ScreenLabel[] OffscreenLabels { get; private set; } = [];
    public string LabelStatus { get; private set; } = "Ожидание";
    long nextLabels;
    // Candidate PoE1 layouts. Accept a list only after matching a label node
    // to a known entity in the current zone and checking its UI self pointer.
    readonly record struct LabelList(int Ui, int Root, int Head, int Element, int Entity, bool Vector = false);
    string labelSearch = "";
    LabelList? labelList;
    void ResetLabels() { ResetGround(); labelList = null; nextLabels = 0; labelSearch = ""; }

    nint Head(nint state, LabelList list)
    {
        var table = list.Ui < 0 ? state : Ptr(state + list.Ui);
        return Ptr(Ptr(table + list.Root) + list.Head);
    }

    // Read only text on linked UI elements. Reject invalid inline/heap strings.
    string? LabelText(nint element)
    {
        foreach (int offset in Ui.TextCandidates)
        {
            var field = element + offset;
            long length = Value<long>(field + 16), capacity = Value<long>(field + 24);
            if (length is < 2 or > 160 || capacity < length || capacity > 4096) continue;
            var text = Text(capacity < 8 ? field : Ptr(field), (int)length);
            if (text.Length == length && text.Any(char.IsLetter) && !text.Contains('�') &&
                !text.Contains("Metadata/") && !text.Any(c => char.IsControl(c) && c != '\n' && c != '\r'))
                return text.Trim();
        }
        return null;
    }

    int ReadPrefix(nint address, Span<byte> destination)
    {
        int length = destination.Length;
        while (length >= 64)
        {
            int count = read(address,destination[..length]);
            if (count >= 8 && count <= length) return count;
            length /= 2;
        }
        return 0;
    }

    // VisibleItemLabel: UI element and a numeric entity id in a 32-byte row.
    // Validate against the area tree, element self-pointer and entity metadata.
    bool VisibleRow(nint node, out nint owner, out nint element)
    {
        owner = element = 0;
        var id = Value<uint>(node+Ui.EntityId);
        if (!entityIds.TryGetValue(id,out owner) || !entityPaths.ContainsKey(owner)) return false;
        element = Ptr(node);
        return element != 0 && (Ptr(element+8)==element || Ptr(element+0x28)==element);
    }

    int VectorLength(nint state, LabelList list, nint first)
    {
        var end = Head(state,list with { Head = list.Head+8 });
        long bytes = end-first;
        return first!=0 && bytes is >=32 and <=131072 && bytes%32==0 ? (int)(bytes/32) : 0;
    }

    LabelList? FindLabels(nint state)
    {
        int tables = 0, rootsRead = 0, lists = 0, matches = 0, vectors = 0;
        int vectorBudget = 1400;
        LabelList? visible = null;
        Span<byte> roots = stackalloc byte[0xC00];
        Span<byte> fields = stackalloc byte[0x580];
        Span<byte> row = stackalloc byte[48];
        var visited = new HashSet<nint>();
        // The UI directory may be embedded in the game state. Try its direct
        // entries as well as pointer tables. A partial page must not reject a table.
        var candidates = new List<int> { Ui.InGameUi, Ui.AlternateUi, -1, 0x8F0, 0x7E8, 0x900, 0x918, 0x520, 0x308 };
        for (int offset = 0x700; offset <= 0xA00; offset += 8)
            if (!candidates.Contains(offset)) candidates.Add(offset);
        foreach (var ui in candidates)
        {
            var table = ui < 0 ? state : Ptr(state + ui);
            if (table == 0) continue;
            int start = ui < 0 ? 0x200 : 0;
            int available = ReadPrefix(table + start,roots);
            if (available < 8) continue;
            tables++;
            for (int r = 0; r <= available-8 && rootsRead < 1536; r += 8)
            {
                var root = (nint)BitConverter.ToInt64(roots[r..]);
                if (root < 0x10000 || root >= 0x7FFFFFFFFFFF || !visited.Add(root)) continue;
                int fieldBytes = ReadPrefix(root + 0x180, fields);
                if (fieldBytes < 16) continue;
                rootsRead++;
                for (int i = 0; i <= fieldBytes - 16; i += 8)
                {
                    long count = BitConverter.ToInt64(fields[(i+8)..]);

                    var head = (nint)BitConverter.ToInt64(fields[i..]);
                    if (head < 0x10000 || head >= 0x7FFFFFFFFFFF || (head & 7) != 0) continue;
                    long bytes = count - head;
                    if (visible == null && bytes is >=32 and <=131072 && bytes%32==0 &&
                        i+24<=fieldBytes && BitConverter.ToInt64(fields[(i+16)..])>=count &&
                        (Ptr(root+8)==root || Ptr(root+0x28)==root))
                    {
                        vectors++;
                        for (int k=0; k<Math.Min(32L,bytes/32) && vectorBudget>0; k++)
                        {
                            vectorBudget--;
                            if (!VisibleRow(head+32*k,out var owner,out _) ||
                                !entityPaths[owner].Contains("WorldItem",StringComparison.OrdinalIgnoreCase)) continue;
                            visible=new(ui,r+start,i+0x180,0,28,true);
                            break;
                        }
                    }
                    if (count is < 1 or > 4096) continue;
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
                                    return new(ui, r+start, i+0x180, j, e);
                            }
                        }
                        node = Ptr(node);
                    }
                }
            }
        }
        labelSearch = $"таблиц {tables} · узлов {rootsRead} · списков {lists} · векторов {vectors} · совпадений объектов {matches}";
        return visible;
    }

    public ScreenLabel[] ReadLabels(long now, int width, int height, XY? cursor = null)
    {
        OffscreenLabels = [];
        var state = LabelState;
        if (width <= 0 || height <= 0 || state == 0 || zone.Area == 0 ||
            Ptr(state + Area) != zone.Area || entityPaths.Count == 0)
        {
            LabelStatus = "Ожидание объектов зоны";
            return [];
        }
        var direct = GroundLabels(state,width,height,cursor,now);
        if (direct != null)
        {
            LabelStatus = GroundStatus;
            if (ReadArea() == zone.Area) return direct;
            OffscreenLabels = [];
            return [];
        }
        if (labelList == null && now >= nextLabels)
        {
            nextLabels = now + 2000;
            labelList = FindLabels(state);
        }
        if (labelList is not { } list)
        {
            LabelStatus = GroundStatus + " · резервный поиск: " + labelSearch;
            return [];
        }
        var head = Head(state, list);
        var seen = new HashSet<nint>();
        var result = new List<ScreenLabel>();
        int linked = 0;
        int total = list.Vector ? VectorLength(state,list,head) : 1024;
        var node = list.Vector ? head : Ptr(head);
        for (int index = 0; index < total && node!=0 && (list.Vector || node!=head) && seen.Add(node);
            index++, node = list.Vector ? node+32 : Ptr(node))
        {
            nint entity,element;
            if (list.Vector)
            {
                if (!VisibleRow(node,out entity,out element)) continue;
            }
            else
            {
                entity=Ptr(node+list.Entity);
                element=Ptr(node+list.Element);
            }
            if (element==0 || !entityPaths.TryGetValue(entity,out string? path)) continue;
            linked++;
            XY pos, size;
            if (Ptr(element+8) == element)
            {
                if (!TryBox(element,width,height,0xB8,out pos,out size)) continue;
            }
            else if (!TryBox(element, width, height, 0x148, out pos, out size) &&
                     !TryBox(element, width, height, 0x140, out pos, out size)) continue;
            if (Metadata(entity) != path || Ptr(node+list.Element) != element) continue;
            if (list.Vector && (!VisibleRow(node,out var current,out _) || current!=entity)) continue;
            bool loot = IsLootPath(path);
            result.Add(new(path, loot, pos.X, pos.Y, size.X, size.Y)
            {
                Entity = entity, Element = element, Text = LabelText(element), Source = list.Vector ? "UI-ID" : "UI"
            });
        }
        if (head == 0 || (linked == 0 && now >= nextLabels)) labelList = null;
        LabelStatus = GroundStatus + " · " + $"{(list.Vector ? "UI-ID" : "UI")} {(list.Ui < 0 ? "state" : $"+{list.Ui:X}")}/{list.Root:X}/{list.Head:X} · пара {list.Element:X}/{list.Entity:X} · записей {seen.Count} · связанных {linked} · видимых {result.Count}";
        return ReadArea() == zone.Area && Head(state,list) == head ? result.ToArray() : [];
    }

    bool TryBox(nint element, int width, int height, int parentOffset, out XY pos, out XY size, bool panels = false)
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
            if ((flags & Ui.VisibleBit) == 0) return false;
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
                if (panels)
                {
                    if (!(size.X >= 2 && size.X <= width && size.Y >= 2 && size.Y <= height)) return false;
                }
                else if (!(size.X >= 6 && size.X < width*.8f && size.Y >= 5 && size.Y < height*.3f)) return false;
            }
            element = (nint)BitConverter.ToInt64(data[parentOffset..]);
            if (element == 0) return depth > 0 && pos.X < width && pos.Y < height && pos.X+size.X > 0 && pos.Y+size.Y > 0;
            if (element < 0x10000 || element >= 0x7FFFFFFFFFFF) return false;
        }
        return false;
    }
}
