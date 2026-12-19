using System;
using System.Collections.Generic;
using System.Linq;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.MemoryObjects;

namespace DevTree;

// Project remote objects into JSON-safe values before returning from Render.
internal sealed class ElementSnapshot(Func<long,string> id)
{
    internal readonly List<string> Errors = new();
    internal bool Limited;

    internal object Read(string field, Func<object> getter)
    {
        try { return getter(); }
        catch (Exception ex)
        {
            if (Errors.Count < 40) Errors.Add(field + ": " + ex.GetType().Name);
            return null;
        }
    }

    private T[] Take<T>(string field, Func<IEnumerable<T>> source, int max)
    {
        return Read(field, () => {
            var rows = source()?.Take(max+1).ToArray() ?? Array.Empty<T>();
            if (rows.Length <= max) return rows;
            Limited = true;
            return rows.Take(max).ToArray();
        }) as T[] ?? Array.Empty<T>();
    }

    internal Element[] Children(Element node,int limit) => Take("children", () => node.Children,limit);
    private static string Clip(string value) => value?.Length > 256 ? value.Substring(0,256) : value;
    private string Ref(RemoteMemoryObject obj) => obj == null ? null : id(obj.Address);

    internal object Node(Element e)
    {
        if (e == null || e.Address == 0) return null;
        return new {
            address = Ref(e), type = e.GetType().Name,
            parent = Read("parent", () => Ref(e.Parent)),
            index = Read("index", () => e.IndexInParent),
            children = Children(e,128).Select(c => Ref(c)).ToArray(),
            visible = Read("visible", () => e.IsVisible),
            local = Read("local", () => e.IsVisibleLocal),
            active = Read("active", () => e.IsActive),
            highlighted = Read("highlighted", () => e.isHighlighted),
            text = Read("text", () => Clip(e.TextNoTags)),
            texture = Read("texture", () => Clip(e.TextureName)),
            box = Read("box", () => {
                var r = e.GetClientRectCache;
                if (!double.IsFinite(r.X) || !double.IsFinite(r.Y) ||
                    !double.IsFinite(r.Width) || !double.IsFinite(r.Height)) return null;
                return new { x = r.X, y = r.Y, width = r.Width, height = r.Height };
            })
        };
    }

    private object Button(Element e) => e == null ? null : new {
        button = Node(e),
        content = Children(e,12).Select(child => Read("button child", () => Node(child))).ToArray()
    };

    private object Grid(Inventory grid)
    {
        if (grid == null || grid.Address == 0) return null;
        return new {
            address = Ref(grid), visible = Read("grid visible", () => grid.IsVisible),
            kind = Read("kind", () => grid.InvType.ToString()),
            server = Read("server", () => Ref(grid.ServerInventory)),
            serverIdCandidate = Read("server id", () => grid.ServerInventoryId)
        };
    }

    private object Panel(StashElement panel)
    {
        if (panel == null || !panel.IsVisible) return null;
        int index = panel.IndexVisibleStash;
        var current = Read("current", () => panel.VisibleStash) as Inventory;
        var container = Read("container", () => panel.StashTabContainer) as StashTabContainer;
        var entries = Take("entries", () => panel.Inventories,256)
            .Select((entry,i) => Read("entry", () => new {
                index = i, name = Read("tab name", () => Clip(entry.TabName)),
                button = Read("tab button", () => Button(entry.TabButton)),
                inventory = Read("tab inventory", () => Grid(entry.Inventory))
            })).ToArray();
        var top = Take("switches", () => container?.TabSwitchBar?.SwitchButtons,256)
            .Select(b => Read("switch", () => Button(b))).ToArray();
        var nested = Read("nested", () => current?.IsNestedInventory);
        var subIndex = Read("nested index", () => current?.NestedVisibleInventoryIndex);
        var subBar = Read("nested bar", () => current?.NestedTabSwitchBar) as StashTopTabSwitcher;
        var switches = Take("nested switches", () => subBar?.SwitchButtons,256)
            .Select(b => Read("nested switch", () => Button(b))).ToArray();
        var subGrids = nested is true || subBar?.Address > 0
            ? Take("sub inventories", () => current?.SubInventories,256)
                .Select((g,i) => new { index = i, inventory = Read("sub grid", () => Grid(g)) }).ToArray()
            : null;
        return new {
            panel = Node(panel), index, entries,
            tabStrip = Read("tab strip", () => Node(container?.TabSwitchBar)), buttons = top,
            menu = Read("menu", () => Node(panel.ViewAllStashButton)),
            tabList = Take("tab list", () => panel.TabListButtons,256)
                .Select(b => Read("list button", () => Node(b))).ToArray(),
            current = Read("current grid", () => Grid(current)), nested, subIndex,
            subBar = Node(subBar), subButtons = switches, subGrids,
            unchanged = Read("panel stability", () => panel.IsVisible && index == panel.IndexVisibleStash &&
                current?.Address == panel.VisibleStash?.Address && Equals(subIndex,current?.NestedVisibleInventoryIndex))
        };
    }

    internal object Navigation(IngameUIElements ui) => new {
        stash = Read("stash", () => Panel(ui.StashElement)),
        guild = Read("guild", () => Panel(ui.GuildStashElement))
    };
}
