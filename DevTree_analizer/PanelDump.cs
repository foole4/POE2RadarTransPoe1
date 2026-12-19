using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared;
using ExileCore.Shared.Enums;
using ExileCore.Shared.Helpers;

namespace DevTree;

public partial class DevPlugin
{
    private (uint hash,uint id,int[][] hits)? identitySample;

    private static readonly InventoryIndex[] PanelSlots = {
        InventoryIndex.PlayerInventory, InventoryIndex.Helm, InventoryIndex.Amulet,
        InventoryIndex.Chest, InventoryIndex.LWeapon, InventoryIndex.RWeapon,
        InventoryIndex.LRing, InventoryIndex.RRing, InventoryIndex.Gloves,
        InventoryIndex.Belt, InventoryIndex.Boots, InventoryIndex.Flask,
        InventoryIndex.LWeaponSwap, InventoryIndex.RWeaponSwap, InventoryIndex.Trinket,
        InventoryIndex.PlayerExpandedInventory
    };

    private static IEnumerable<(string Panel, Inventory Grid)> OpenGrids(IngameUIElements ui)
    {
        if (ui.InventoryPanel?.IsVisible == true)
            foreach (var slot in PanelSlots)
            {
                var grid = ui.InventoryPanel[slot];
                if (grid?.IsVisible == true) yield return (slot.ToString(), grid);
            }
        if (ui.StashElement?.IsVisible == true && ui.StashElement.VisibleStash is { IsVisible: true } stash)
            yield return ("Stash", stash);
    }

    private void DrawPanelFrames()
    {
        try
        {
            _panelError = "";
            var ui = GameController.IngameState?.IngameUi;
            if (ui == null) return;
            GuildScan guild = null;
            try { guild = FindGuildItems(ui,false); }
            catch (Exception ex) { _panelError = "Guild: " + ex.GetType().Name; }
            if (guild != null)
            {
                _panelError = $"Guild: loaded {guild.Loaded}, visible nodes {guild.Visited}, frames {guild.Hits.Count}, errors {guild.Failed}";
                foreach (var hit in guild.Hits)
                    if (hit.Cell.IsVisible) Graphics.DrawFrame(hit.Cell.GetClientRectCache, Settings.FrameColor, 2);
            }
            foreach (var (_, grid) in OpenGrids(ui))
                foreach (var cell in grid.VisibleInventoryItems.Take(600))
                    if (cell?.IsVisible == true && cell.Item?.Address > 0)
                        Graphics.DrawFrame(cell.GetClientRectCache, Settings.FrameColor, 2);
        }
        catch (Exception e) { _panelError = "Item outlines: " + e.GetType().Name; }
    }

    // These describe the installed interop types, not verified addresses in the game.
    private static object LayoutHints(bool deep)
    {
        string[] names = {
            "InventoryOffsets", "NormalInventoryItemOffsets", "ServerDataOffsets",
            "ServerInventoryOffsets", "ServerStashTabOffsets", "SkillGemOffsets",
            "SocketsComponentOffsets", "StashElementOffsets", "StashTabContainerOffsets",
            "ActorComponentOffsets", "ActorSkillOffsets", "ActorSkillCooldownOffsets"
        };
        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "GameOffsets");
        if (assembly == null) return null;
        var layouts = new Dictionary<string,Dictionary<string,string>>();
        foreach (var type in assembly.GetTypes().Where(t => names.Contains(t.Name) || deep && t.IsValueType && !t.IsEnum && !t.ContainsGenericParameters && t.Name.EndsWith("Offsets")))
        {
            var hints = new Dictionary<string,string>();
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                try { hints[field.Name] = $"0x{System.Runtime.InteropServices.Marshal.OffsetOf(type,field.Name).ToInt64():X}"; }
                catch (Exception) { hints[field.Name] = null; }
            }
            layouts[type.Name] = hints;
        }
        return new { assembly = assembly.FullName, layouts };
    }

    private object CapturePanels(bool deep=false)
    {
        var started = DateTimeOffset.UtcNow;
        var state = GameController.IngameState;
        var ui = state?.IngameUi;
        var player = GameController.Player;
        if (ui == null || ui.Address == 0 || player == null || player.Address == 0)
            throw new InvalidOperationException("Load a character first.");
        var server = state.Data.ServerData;
        bool hidden = Settings.HideAddresses;
        var errors = new List<string>();
        var ids = new Dictionary<long,string>();
        bool truncated = false;
        string Id(long address)
        {
            if (address == 0) return null;
            if (!hidden) return $"0x{address:X}";
            if (!ids.TryGetValue(address, out var key)) ids[address] = key = "ref-" + (ids.Count + 1);
            return key;
        }
        object Safe(string key, Func<object> read)
        {
            try { return read(); }
            catch (Exception ex)
            {
                if (errors.Count < 50) errors.Add(key + ": " + ex.GetType().Name);
                return null;
            }
        }
        // Match only the already known graph/room instance to direct and vector
        // references. Keep relative offsets when the user has hidden addresses.
        object MapLinks(object parent, object child, int size)
        {
            if (parent is not RemoteMemoryObject root || child is not RemoteMemoryObject target ||
                root.Address <= 0 || target.Address <= 0) return null;
            var words = ui.M.ReadPointersArray(root.Address,root.Address+size);
            var links = new List<string>();
            for (int i = 0; i < words.Count; i++)
            {
                long first = words[i];
                if (first == target.Address) links.Add($"direct +0x{i*8:X}");
                if (i+2 >= words.Count || first < 0x10000 || first >= 0x7FFFFFFFFFFF || first%8 != 0) continue;
                long end = words[i+1], cap = words[i+2];
                if (end <= first || end > first+65536 || cap < end || cap > first+131072 || (end-first)%8 != 0) continue;
                if (target.Address >= first && target.Address < end)
                    links.Add($"inline +0x{i*8:X} bytes={end-first} delta={target.Address-first}");
                if (end-first > 1024) continue;
                try
                {
                    var items = ui.M.ReadPointersArray(first,end);
                    for (int j = 0; j < items.Count; j++)
                        if (items[j] == target.Address) links.Add($"vector +0x{i*8:X} index={j}");
                }
                catch (Exception) { continue; }
            }
            return new { parent = Id(root.Address), child = Id(target.Address), links };
        }
        // Only explicitly named scalar properties can leave the plugin thread.
        object Fields(object obj, string names)
        {
            if (obj == null) return null;
            var row = new Dictionary<string,object>();
            if (obj is RemoteMemoryObject remote) row["address"] = Id(remote.Address);
            foreach (var name in names.Split(' '))
                row[name] = Safe(name, () => {
                    var prop = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                    if (prop == null) throw new MissingMemberException();
                    var value = prop.GetValue(obj);
                    if (value is float f && !float.IsFinite(f) || value is double d && !double.IsFinite(d)) return null;
                    if (value is Enum) return value.ToString();
                    return value is string || value?.GetType().IsPrimitive == true ? value : null;
                });
            return row;
        }
        object Rows<T>(string key, Func<IEnumerable<T>> source, int limit, Func<T,object> describe)
            => Safe(key, () => {
                var result = new List<object>();
                var items = source();
                if (items == null) return null;
                foreach (var entry in items)
                {
                    if (result.Count == limit) { truncated = true; break; }
                    result.Add(Safe(key + "[]", () => describe(entry)));
                }
                return result;
            });
        object Rect(Element e)
        {
            var r = e.GetClientRectCache;
            return double.IsFinite(r.X) && double.IsFinite(r.Y) && double.IsFinite(r.Width) && double.IsFinite(r.Height)
                ? new { x = r.X, y = r.Y, width = r.Width, height = r.Height } : null;
        }
        var details = new Dictionary<string,object>();
        object Gem(Entity e)
        {
            Inspect(e);
            return e == null ? null : new {
            address = Id(e.Address), path = e.Path, name = Safe("Base", () => e.GetComponent<Base>()?.Name),
            gem = Safe("SkillGem", () => Fields(e.GetComponent<SkillGem>(), "Level MaxLevel TotalExpGained"))
            };
        }
        void Inspect(Entity e)
        {
            if (!deep || e == null || e.Address == 0 || details.ContainsKey(Id(e.Address))) return;
            if (details.Count >= 1800) { truncated = true; return; }
            details[Id(e.Address)] = Safe("Detail", () => {
                var mods = Safe("Mods", () => e.GetComponent<Mods>()) as Mods;
                object Group(string key) => Safe(key, () => {
                    var list = mods?.GetType().GetProperty(key)?.GetValue(mods) as System.Collections.IEnumerable;
                    return list == null ? null : Rows(key, () => list.Cast<object>(), 64, mod => new {
                        fields = Fields(mod,"RawName Name DisplayName Group Level Value1 Value2 Value3 Value4 Translation"),
                        record = Safe("ModRecord", () => Fields(mod.GetType().GetProperty("ModRecord")?.GetValue(mod),
                            "Key MinLevel Tier AffixType Domain TypeName UserFriendlyName"))
                    });
                });
                return new {
                    path = e.Path,
                    basis = Safe("Base", () => Fields(e.GetComponent<Base>(),
                        "Name ItemCellsSizeX ItemCellsSizeY InfluenceFlag isCorrupted isSynthesized")),
                    quality = Safe("Quality", () => Fields(e.GetComponent<Quality>(), "ItemQuality")),
                    stack = Safe("Stack", () => Fields(e.GetComponent<ExileCore.PoEMemory.Components.Stack>(), "Size FullStack")),
                    weapon = Safe("Weapon", () => Fields(e.GetComponent<Weapon>(),
                        "WeaponType DamageMin DamageMax AttackTime CritChance WeaponRange")),
                    sockets = Safe("Sockets", () => Fields(e.GetComponent<Sockets>(), "NumberOfSockets LargestLinkSize IsRGB")),
                    mods = Fields(mods,"UniqueName Identified ItemRarity ItemLevel RequiredLevel IsMirrored CountFractured Synthesised"),
                    groups = new[] { "ImplicitMods","ExplicitMods","EnchantedMods","FracturedMods","ScourgeMods","CrucibleMods","SynthesisMods" }
                        .ToDictionary(k=>k,Group)
                };
            });
        }
        int remaining = 1800;
        object Item(Entity e)
        {
            if (e == null || e.Address == 0) return null;
            if (remaining-- <= 0) { truncated = true; return null; }
            var sockets = Safe("Sockets", () => e.GetComponent<Sockets>()) as Sockets;
            return new {
                item = Gem(e), sockets = Fields(sockets, "NumberOfSockets LargestLinkSize"),
                gems = sockets == null ? null : Rows("SocketedGems", () => sockets.SocketedGems, 12,
                    g => new { socket = g.SocketIndex, item = Gem(g.GemEntity) })
            };
        }
        object Holder(InventoryHolder h)
        {
            var inv = h.Inventory;
            if (remaining <= 0) truncated = true;
            return new { holder = Fields(h,"Id TypeId"),
                inventory = Fields(inv,"InventType InventSlot Columns Rows IsRequested ItemCount"),
                items = inv == null || remaining <= 0 ? null : Rows("Items", () => inv.Items, 600, Item) };
        }
        var references = new List<object>();
        var slots = hidden ? null : ui.M.ReadPointersArray(ui.Address,ui.Address+10000);
        object Panel(string name, Element el, bool dialogue = false)
        {
            if (el == null || el.Address == 0) return null;
            if (slots != null)
                references.Add(new { name, address = Id(el.Address),
                    offsets = Enumerable.Range(0, slots.Count).Where(i => slots[i] == el.Address)
                        .Select(i => $"0x{i*8:X}").ToArray() });
            var children = new List<object>();
            if (dialogue && el.IsVisible)
            {
                var queue = new Queue<Element>();
                var seen = new HashSet<long>();
                queue.Enqueue(el);
                while (queue.Count > 0 && seen.Count < 400)
                {
                    var node = queue.Dequeue();
                    if (node == null || !seen.Add(node.Address) || !node.IsVisible) continue;
                    children.Add(new { address = Id(node.Address), parent = Id(node.Parent?.Address ?? 0),
                        text = Safe("Text", () => node.TextNoTags), box = Safe("Rect", () => Rect(node)),
                        item = Safe("Reward", () => node.Entity is { } e && e.Path?.StartsWith("Metadata/Items/")==true ? Gem(e) : null) });
                    foreach (var child in node.Children.Take(400)) queue.Enqueue(child);
                }
                if (queue.Count > 0) truncated = true;
            }
            return new { name, panel = Fields(el,"IsVisible"), box = Safe("Rect", () => Rect(el)), children };
        }
        var panels = new[] {
            Safe("Inventory", () => Panel("Inventory",ui.InventoryPanel)),
            Safe("Stash", () => Panel("Stash",ui.StashElement)),
            Safe("Guild", () => Panel("Guild Stash",ui.GuildStashElement)),
            Safe("Dialog", () => Panel("NPC",ui.NpcDialog,true)),
            Safe("Rewards", () => Panel("Rewards",ui.QuestRewardWindow,true)),
            Safe("SkillBar", () => Panel("SkillBar",ui.SkillBar))
        };
        const string tab = "Name VisibleIndex TabType RemoveOnly IsHidden Flags Affinity";
        var nav = new ElementSnapshot(Id);
        object Calibrate()
        {
            var data = state.Data;
            var area = _diagnosticArea;
            if (area == null || data.Address<=0 || server.Address<=0) return null;
            uint Field(string name) => unchecked((uint)Convert.ToInt64(area.GetType().GetProperty(name)?.GetValue(area)));
            uint hash = Field("Hash"), id = Field("InstanceId");
            if (hash==0 || id==0) return null;
            var a = ui.M.ReadPointersArray(data.Address,data.Address+8192).ToArray();
            var b = ui.M.ReadPointersArray(server.Address,server.Address+4096).ToArray();
            int[] Match(long[] words,uint value) => Enumerable.Range(0,words.Length*2)
                .Where(i=>unchecked((uint)(words[i/2]>>(32*(i%2))))==value).Select(i=>i*4).ToArray();
            int[] Links(long[] words,long target) => Enumerable.Range(0,words.Length)
                .Where(i=>words[i]==target).Select(i=>i*8).ToArray();
            int[][] hits = { Match(a,hash), Links(a,server.Address), Match(b,id), Links(b,data.Address) };
            bool saved=false;
            if (hits.All(h=>h.Length>0) && state.Data.Address==data.Address)
            {
                if (identitySample is { } prior && prior.hash!=hash && prior.id!=id)
                {
                    var common = hits.Select((h,i)=>h.Intersect(prior.hits[i]).ToArray()).ToArray();
                    if (common.All(h=>h.Length==1))
                    {
                        var dir=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PoE1Radar");
                        System.IO.Directory.CreateDirectory(dir);
                        System.IO.File.WriteAllText(System.IO.Path.Combine(dir,"IdentityOffsets.json"),
                            System.Text.Json.JsonSerializer.Serialize(common.Select(h=>h[0]).ToArray()));
                        saved=true;
                    }
                }
                identitySample=(hash,id,hits);
            }
            return new { hash,id,hits,saved };
        }
        var navigation = nav.Navigation(ui);
        object AreaValues(object source)
        {
            if (source == null) return null;
            var values = new Dictionary<string,object>();
            foreach (var prop in source.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!new[] { "Hash","AreaHash","InstanceId","AreaInstanceId","AreaId","Id","Seed","AreaSeed","Name","AreaName","Level","AreaLevel" }
                    .Contains(prop.Name,StringComparer.OrdinalIgnoreCase)) continue;
                if (prop.PropertyType.IsPrimitive || prop.PropertyType == typeof(string))
                    values[prop.Name] = Safe(prop.Name, () => prop.GetValue(source));
            }
            return values;
        }
        var result = new {
            schema = "poe1-panels/1", started, hidden, ui = Id(ui.Address), player = Id(player.Address),
            server = Id(server.Address), references, panels, navigation, navigationErrors = nav.Errors, navigationLimited = nav.Limited,
            grids = Rows("Grids", () => OpenGrids(ui), 66, g => new {
                panel = g.Panel, grid = Fields(g.Grid,"InvType ServerInventoryId ItemCount"),
                cells = Rows("Cells", () => g.Grid.VisibleInventoryItems, 600, c => new {
                    cell = Fields(c,"IsVisible InventPosX InventPosY ItemWidth ItemHeight"),
                    box = Rect(c), item = Gem(c.Item) })
            }),
            stash = Safe("Stash", () => Fields(ui.StashElement,"IsVisible IndexVisibleStash")),
            guildScan = Safe("GuildScan", () => {
                var scan = FindGuildItems(ui,true);
                if (scan == null) return null;
                return new {
                    scan.Index, scan.Loaded, scan.Visited, scan.Candidates, scan.Failed, scan.Limited,
                    hits = scan.Hits.Select(hit => new {
                        address = Id(hit.Cell.Address), hit.Source, box = Safe("GuildRect", () => Rect(hit.Cell)),
                        item = Safe("GuildItem", () => Gem(hit.Item))
                    }).ToArray()
                };
            }),
            guild = Safe("Guild", () => Fields(ui.GuildStashElement,"IsVisible IndexVisibleStash")),
            tabs = Rows("Tabs", () => server.PlayerStashTabs, 500, t => Fields(t,tab)),
            guildTabs = Rows("GuildTabs", () => server.GuildStashTabs, 500, t => Fields(t,tab)),
            buffs = Rows("Buffs", () => player.GetComponent<Buffs>()?.BuffsList, 256,
                b => Fields(b,"Name DisplayName Charges BuffCharges BuffStacks Timer MaxTime IsInvisible")),
            skills = Rows("Skills", () => player.GetComponent<Actor>()?.ActorSkills, 256,
                s => Fields(s,"Name InternalName Id IsOnSkillBar SkillSlotIndex IsOnCooldown RemainingUses Cost")),
            inventories = Rows("Player", () => server.PlayerInventories, 256, Holder),
            guildInventories = Rows("Guild", () => server.GuildInventories, 256, Holder),
            npcInventories = Rows("NPC", () => server.NPCInventories, 64, Holder),
            // Optional reference data for comparing the native radar with the same instance.
            mapReference = !deep ? null : Safe("MapReference", () => new
            {
                area = Fields(state.Data.CurrentArea,"Id Name"),
                graphs = Rows("AreaGraphs", () => state.Data.AreaGraphs, 64, graph => new
                {
                    graphLinks = Safe("GraphLinks", () => MapLinks(state.Data,graph,0x2000)),
                    roomLinks = Safe("RoomLinks", () => MapLinks(graph,graph.Rooms.FirstOrDefault(),0x180)),
                    rooms = Rows("Rooms", () => graph.Rooms, 1024, room => new
                    {
                        instance = Safe("RoomInstance", () => Fields(room,"Name")),
                        room.Name, minX = room.MinCoord.X, minY = room.MinCoord.Y,
                        maxX = room.MaxCoord.X, maxY = room.MaxCoord.Y
                    })
                }),
                tiles = Rows("Tiles", () => state.Data.Tiles, 65536, tile => new
                {
                    tile.Name, tile.Path, x = tile.Coordinate.X, y = tile.Coordinate.Y
                })
            }),
            identityOffsets = deep ? Safe("IdentityOffsets", Calibrate) : null,
            mapIdentity = !deep ? null : Safe("MapIdentity", () => new {
                area = AreaValues(_diagnosticArea), stateFields = AreaValues(state),
                world = AreaValues(state.GetType().GetProperty("Data")?.GetValue(state)),
                playerGrid = new { x = player.GridPosNum.X, y = player.GridPosNum.Y },
                objects = Rows("GridPos", () => GameController.Entities, 512, e => new {
                    address = Id(e.Address), path = e.Path, x = e.GridPosNum.X, y = e.GridPosNum.Y
                })
            }),
            layoutHints = Safe("LayoutHints", () => LayoutHints(deep)),
            details, errors, truncated, finished = DateTimeOffset.UtcNow
        };
        if (GameController.IngameState?.IngameUi?.Address != ui.Address || GameController.Player?.Address != player.Address)
            throw new InvalidOperationException("Character or UI changed during capture.");
        return result;
    }
}
