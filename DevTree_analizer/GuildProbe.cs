using System;
using System.Collections.Generic;
using System.Linq;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared;
using ExileCore.Shared.Helpers;

namespace DevTree;

public partial class DevPlugin
{
    private sealed class GuildScan
    {
        internal long Root, At;
        internal int Index, Loaded, Visited, Candidates, Failed;
        internal bool Limited;
        internal readonly List<(Element Cell, Entity Item, string Source)> Hits = new();
    }
    private GuildScan _guildScan;

    // Guild tabs may contain a second tab strip or a specialised layout.
    // Only accept a reference to an item independently present in GuildInventories.
    private GuildScan FindGuildItems(IngameUIElements ui, bool refresh)
    {
        var panel = ui.GuildStashElement;
        if (panel?.IsVisible != true) return _guildScan = null;
        var index = (int)panel.IndexVisibleStash;
        long now = Environment.TickCount64;
        if (!refresh && _guildScan is { } cached && cached.Root == panel.Address &&
            cached.Index == index && now - cached.At < 200) return cached;
        var scan = new GuildScan { Root = panel.Address, Index = index, At = now };
        var items = new Dictionary<long,Entity>();
        foreach (var holder in GameController.IngameState.Data.ServerData.GuildInventories.Take(256))
        {
            try
            {
                if (holder?.Inventory?.Items is not { } entries) continue;
                foreach (var item in entries.Take(600))
                    if (item?.Address > 0) items[item.Address] = item;
            }
            catch (Exception) { scan.Failed++; }
        }
        scan.Loaded = items.Count;
        var found = new HashSet<long>();
        var seen = new HashSet<long>();
        try
        {
            if (panel.VisibleStash is { IsVisible: true } grid)
                foreach (var cell in grid.VisibleInventoryItems.Take(600))
                    if (cell?.IsVisible == true && cell.Item is { Address: > 0 } item && found.Add(item.Address))
                        scan.Hits.Add((cell,item,"VisibleStash"));
        }
        catch (Exception) { scan.Failed++; }

        var bounds = panel.GetClientRectCache;
        var queue = new Queue<Element>();
        queue.Enqueue(panel);
        while (queue.Count > 0 && seen.Count < 4096)
        {
            var node = queue.Dequeue();
            try
            {
                if (node == null || node.Address == 0 || !seen.Add(node.Address) || !node.IsVisible) continue;
                scan.Visited++;
                foreach (var child in node.Children)
                {
                    if (queue.Count + seen.Count >= 4096) { scan.Limited = true; break; }
                    queue.Enqueue(child);
                }
                var r = node.GetClientRectCache;
                if (!(r.Width >= 8 && r.Height >= 8 && r.Width <= bounds.Width * .35 &&
                    r.Height <= bounds.Height * .35 && r.X >= bounds.X-1 && r.Y >= bounds.Y-1 &&
                    r.X+r.Width <= bounds.X+bounds.Width+1 && r.Y+r.Height <= bounds.Y+bounds.Height+1)) continue;
                scan.Candidates++;
                if (items.Count == 0 || scan.Candidates > 1200)
                {
                    if (scan.Candidates > 1200) scan.Limited = true;
                    continue;
                }
                // Inspect the element itself, never dereference unknown values.
                var pointers = ui.M.ReadPointersArray(node.Address, node.Address + 0x600);
                Entity owner = null;
                int offset = 0;
                for (int i = 0; i < pointers.Count; i++)
                {
                    if (!items.TryGetValue(pointers[i],out var match)) continue;
                    if (owner != null && owner.Address != match.Address) { owner = null; break; }
                    owner = match;
                    offset = i*8;
                }
                if (owner != null && found.Add(owner.Address))
                    scan.Hits.Add((node,owner,$"Guild tree +0x{offset:X}"));
            }
            catch (Exception) { scan.Failed++; }
        }
        if (!panel.IsVisible || panel.IndexVisibleStash != index) return _guildScan = null;
        return _guildScan = scan;
    }
}
