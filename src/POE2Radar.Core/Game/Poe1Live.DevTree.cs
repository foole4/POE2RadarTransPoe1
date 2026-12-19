using System.Text;
using UiFields = POE2Radar.Core.Game.Poe1Offsets.Ui;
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

    private Dictionary<(int Branch,nint Table,int Offset),nint>? priorClick;
    private nint priorState;
    private DateTimeOffset priorTime;
    private uint clickGeneration;

    public object CaptureDevTree(int pid, int width, int height, bool inspecting = false)
    {
        var now = Environment.TickCount64;
        var frame = Sample(now);
        if (frame == null) throw new InvalidOperationException(Status);
        var game = Ptr(moduleBase + Slot);
        var current = Ptr(game + Current);
        var state = Ptr(current);
        var area = zone.Area;
        if (area == 0 || Ptr(state + Area) != area) throw new InvalidOperationException("Смена локации");
        var clickTime = DateTimeOffset.UtcNow;
        Dictionary<(int Branch,nint Table,int Offset),nint> clickValues = [];
        var comparison = inspecting ? CompareClick(state,frame.Generation,clickTime,clickValues) : null;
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
        var ui = InspectUi(state,labels,width,height,inspecting);
        if (ReadArea() != area || Ptr(area + Character) != zone.Player)
            throw new InvalidOperationException("Смена локации");
        if (inspecting)
        {
            priorClick = clickValues;
            priorState = state;
            priorTime = clickTime;
            clickGeneration = frame.Generation;
        }
        return new {
            schema = "poe1-devtree/1", utc = DateTimeOffset.UtcNow, pid, width, height,
            frame.Code, frame.Name, frame.Generation, Status, Diagnostics, LabelStatus,
            roots = new {
                module = Hex(moduleBase), slot = Hex(Slot), game = Hex(game), currentOffset = Hex(Current),
                current = Hex(current), state = Hex(state), areaOffset = Hex(Area), area = Hex(area),
                info = Hex(Ptr(area + Info)), infoOffset = Hex(Info),
                panelCandidates = PanelCandidates(state),
                playerOffset = Hex(Character), player = Hex(zone.Player), gridX = frame.Grid.X, gridY = frame.Grid.Y,
                treeOffset = Hex(frame.TreeOffset), gridOffset = Hex(frame.GridOffset),
                mapWidth = frame.Map?.Width, mapHeight = frame.Map?.Height, frame.TileStatus, labelList
            },
            entities, ui, comparison, OffscreenLabels, groundUi = InspectGroundAnchors(state,inspecting),
            tiles = frame.Tiles.Select(t => new { t.Path, gridX = t.Grid?.X, gridY = t.Grid?.Y,
                parts = t.Parts?.Select(p => new { p.X, p.Y }).ToArray() }).ToArray(),
            labels = labels.Select(l => new { element = Hex(l.Element), entity = Hex(l.Entity),
                l.Text, l.Path, l.Loot, l.Source, l.X, l.Y, l.Width, l.Height }).ToArray()
        };
    }

    object PanelCandidates(nint state)
    {
        var root = Ptr(state + UiFields.InGameUi);
        string Link(int offset) => Hex(root == 0 ? 0 : Ptr(root + offset));
        return new {
            inGameUi = Hex(root), inventory = Link(UiFields.Inventory), inventoryAlias = Link(UiFields.InventoryAlias),
            stash = Link(UiFields.Stash), guildStash = Link(UiFields.GuildStash),
            npc = Link(UiFields.NpcDialog), rewards = Link(UiFields.Rewards), skillBar = Link(UiFields.SkillBar)
        };
    }

    // Include the known anchors even if the generic UI self-pointer probe failed.
    object InspectGroundAnchors(nint state,bool inspecting)
    {
        var links = new List<object>();
        var visited = new HashSet<nint>();
        var fields = new List<object>();
        void Capture(string name,nint address,int length)
        {
            if (!inspecting || address==0 || !visited.Add(address)) return;
            var data = new byte[length];
            int bytes = ReadPrefix(address,data);
            fields.Add(new { name, address=Hex(address), bytes, hex=Convert.ToHexString(data,0,bytes) });
        }
        var cursorElement = Ptr(state+Poe1Offsets.Ui.Hover);
        foreach (int root in UiRoots)
        {
            var ingame = Ptr(state+root);
            var ground = Ptr(ingame+Poe1Offsets.Ui.Ground);
            var hovered = Ptr(ground+Poe1Offsets.Ui.HoveredLabel);
            bool matched = hovered!=0 && hovered==cursorElement;
            links.Add(new { root=Hex(root), inGameUi=Hex(ingame), ground=Hex(ground),
                hover=Hex(cursorElement), hoveredLabel=Hex(hovered), matched });
            Capture("InGameUi",ingame,0x400);
            Capture("Ground",ground,0x800);
            if (matched) Capture("HoveredLabel",hovered,0x500);
        }
        if (groundTree is { } tree)
        {
            Capture("Normal",tree.Normal,0x400);
            Capture("Hovered",tree.Hovered,0x400);
        }
        return new { status=GroundStatus, links, fields };
    }

    // Changes between clicks are leads, never an assertion of hover or visibility.
    object CompareClick(nint state, uint zoneId, DateTimeOffset captured,
        Dictionary<(int Branch,nint Table,int Offset),nint> values)
    {
        var tables = new List<(nint Address,int Branch)> { (state,-1) };
        var visited = new HashSet<nint> { state };
        var changes = new List<object>();
        bool comparable = priorState == state && clickGeneration == zoneId && priorClick != null;
        string? stateBytes = null;
        Span<byte> data = stackalloc byte[0xC00];
        int total = 0;
        for (int i = 0; i < tables.Count; i++)
        {
            var (table,branch) = tables[i];
            string path = branch < 0 ? "state" : "state+" + Hex(branch);
            int bytes = ReadPrefix(table,data);
            if (i == 0) stateBytes = Convert.ToHexString(data[..bytes]);
            for (int j = 0; j+8 <= bytes; j += 8)
            {
                nint value = (nint)BitConverter.ToInt64(data[j..]);
                if (value != 0 && !AddressOk(value)) continue;
                if (i == 0 && j >= 0x100 && value != 0 && visited.Add(value))
                    tables.Add((value,j));
                // Overlapping buffers can reuse a field address under another
                // parent. Compare only the same path on the same table.
                var key = (branch,table,j);
                values[key] = value;
                if (!comparable || !priorClick!.TryGetValue(key,out var old) || old == value) continue;
                total++;
                if (changes.Count < 256)
                    changes.Add(new { path = path+"+"+Hex(j), field = Hex(table+j),
                        before = Hex(old), after = Hex(value), entity = entityPaths.GetValueOrDefault(value) });
            }
        }
        return new { comparable, captured, previous = comparable ? (DateTimeOffset?)priorTime : null,
            stateBytes, total, changes };
    }

    // Inspect UI independently of FindLabels. Candidate nodes never drive input.
    object InspectUi(nint state, ScreenLabel[] labels, int width, int height, bool inspecting)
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
        // During inspection, look for known ground text before imposing any
        // Self, Children, visibility or entity-link assumptions on the object.
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in objects)
        {
            if (o.Path.EndsWith("/Waypoint",StringComparison.OrdinalIgnoreCase))
            {
                targets.Add("Waypoint");
                targets.Add("Путевая точка");
            }
            if (o.Item?.BaseName is { Length: >= 3 } name) targets.Add(name);
            if (o.Item?.ReferenceName is { Length: >= 3 } reference) targets.Add(reference);
        }
        var textMatches = new List<object>();
        Span<byte> buffer = stackalloc byte[0x440];
        int textBudget = 4096, stringsRead = 0;
        var layouts = new List<object>();
        Span<byte> firstChildData = stackalloc byte[0x200];
        int vectorBudget = 2048;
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
                if (!probes.Add(p)) continue;
                int available = ReadPrefix(p, inspecting && targets.Count > 0 ? buffer : buffer[..0x80]);
                if (available < 0x80) continue;
                var probe = buffer[..0x80];
                if (inspecting && textMatches.Count < 128 && targets.Count > 0)
                {
                    for (int off = 0; off+32 <= available && textBudget > 0; off += 8)
                    {
                        long length = BitConverter.ToInt64(buffer[(off+16)..]);
                        long capacity = BitConverter.ToInt64(buffer[(off+24)..]);
                        if (length is < 3 or > 160 || capacity < length || capacity > 4096) continue;
                        var ptr = capacity == 7 ? p+off : (nint)BitConverter.ToInt64(buffer[off..]);
                        if (!AddressOk(ptr)) continue;
                        textBudget--;
                        var text = Text(ptr,(int)length);
                        if (text.Length != length) continue;
                        stringsRead++;
                        var match = text.Split('\n').Select(line => line.Trim()).FirstOrDefault(targets.Contains);
                        if (match == null) continue;
                        textMatches.Add(new { address = Hex(p), path = table.Path + "+" + Hex(i),
                            textOffset = Hex(off), match, linkedEntity = entityPaths.GetValueOrDefault(p) });
                    }
                }
                int field = 0;
                for (int f = 8; f <= 0x60; f += 8)
                    if (BitConverter.ToInt64(probe[f..]) == p) { field = f; break; }
                string source = table.Path + "+" + Hex(i);
                if (field is 8 or 0x28) Add(p,source,0);
                // Also find vectors with a common parent reference in two children,
                // even when the assumed Self field is absent.
                for (int vec = 8; vec <= probe.Length-24 && layouts.Count < 512 && vectorBudget > 0; vec += 8)
                {
                    long begin = BitConverter.ToInt64(probe[vec..]);
                    long end = BitConverter.ToInt64(probe[(vec+8)..]);
                    long cap = BitConverter.ToInt64(probe[(vec+16)..]);
                    if (!AddressOk(begin) || !AddressOk(end) || end <= begin || end > cap ||
                        cap - begin > 524288) continue;
                    vectorBudget--;
                    var child = Ptr((nint)begin);
                    if (child == 0 || child == p || read(child,firstChildData) != firstChildData.Length) continue;
                    bool sameSelf = field != 0 && BitConverter.ToInt64(firstChildData[field..]) == child;
                    var second = end-begin >= 16 ? Ptr((nint)begin+8) : 0;
                    var backLinks = new List<string>();
                    for (int j = 8; j < firstChildData.Length; j += 8)
                        if (BitConverter.ToInt64(firstChildData[j..]) == p &&
                            (sameSelf || (second != 0 && second != child && Ptr(second+j) == p))) backLinks.Add(Hex(j));
                    if (!sameSelf && backLinks.Count == 0) continue;
                    layouts.Add(new { address = Hex(p), source, selfOffset = sameSelf ? Hex(field) : null,
                        vectorOffset = Hex(vec), vector = Hex(begin), count = (end-begin)/8,
                        firstChild = Hex(child), backLinks });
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
            var box = TryBox(el,width,height,parentField,out var p,out var sz,panels: true)
                ? new { x = p.X, y = p.Y, width = sz.X, height = sz.Y } : null;
            nodes.Add(new {
                address = Hex(el), path, parent = Hex(parent), children, selfOffset = Hex(self),
                parentOffset = Hex(parentField), childrenOffset = Hex(self+8), flags = Hex(flags),
                visibleBit = (flags & 0x800) != 0, localX = Number(pos), localY = Number(pos+4),
                localWidth = Number(size), localHeight = Number(size+4), box, texts, links
            });
        }
        return new { nodes, layouts, textMatches, targets, stringsRead, textBudgetExhausted = textBudget == 0, truncated, candidates = seen.Count, directoryProbes = probes.Count, directories = tables.Count };
    }
}
