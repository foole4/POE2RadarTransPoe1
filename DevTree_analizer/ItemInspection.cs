using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared;
using ExileCore.Shared.Helpers;

namespace DevTree;

public partial class DevPlugin
{
    // This is an optional reference measurement. Export matched offsets only,
    // never the contents of the memory ranges used to find them.
    private object InspectCell(IngameUIElements ui, Element target, Element hover,
        Func<long,string> id, ElementSnapshot snapshot)
    {
        var chain=new Dictionary<long,int>();
        var element=target;
        for (int i=0;i<6 && element?.Address>0;i++)
        {
            if (!chain.TryAdd(element.Address,i)) break;
            element=element.Parent;
        }
        if (hover?.Address>0) chain.TryAdd(hover.Address,6);
        var matches=new List<(string Panel,long Cell,Entity Item)>();
        foreach (var pair in OpenGrids(ui))
            snapshot.Read("visible cells",()=>{
                foreach (var cell in pair.Grid.VisibleInventoryItems.Take(600))
                    if (cell?.IsVisible==true && chain.ContainsKey(cell.Address) && cell.Item?.Address>0)
                        matches.Add((pair.Panel,cell.Address,cell.Item));
                return null;
            });
        if (ui.GuildStashElement?.IsVisible==true && FindGuildItems(ui,true) is { } scan)
            foreach (var hit in scan.Hits)
                if (chain.ContainsKey(hit.Cell.Address)) matches.Add(("Guild Stash",hit.Cell.Address,hit.Item));
        if (matches.Count==0) return new { status="No matching visible inventory cell" };
        var match=matches.OrderBy(m=>chain[m.Cell]).First();
        var entity=match.Item;
        var component=entity.GetComponent<Mods>();
        var cellOffsets=snapshot.Read("cell links",()=>{
            var fields=ui.M.ReadPointersArray(match.Cell,match.Cell+0x600);
            return Enumerable.Range(0,fields.Count).Where(i=>fields[i]==entity.Address)
                .Select(i=>$"0x{i*8:X}").ToArray();
        });
        var info=new { panel=match.Panel, cell=id(match.Cell), depth=chain[match.Cell],
            item=id(entity.Address),path=entity.Path,cellOffsets };
        if (component==null || component.Address==0) return new { info,status="No Mods component" };
        var header=ui.M.ReadPointersArray(component.Address,component.Address+0x400);
        object Group(string name)
        {
            var sequence=component.GetType().GetProperty(name)?.GetValue(component) as IEnumerable;
            if (sequence==null) return null;
            var rows=sequence.Cast<object>().OfType<RemoteMemoryObject>().Take(24).ToArray();
            if (rows.Length==0) return null;
            var start=rows[0].Address;
            var strides=rows.Zip(rows.Skip(1),(a,b)=>b.Address-a.Address).Distinct().ToArray();
            var links=Enumerable.Range(0,header.Count-1).Where(i=>header[i]==start)
                .Select(i=>new { offset=$"0x{i*8:X}",bytes=header[i+1]-start }).ToArray();
            var records=rows.Select(row=>snapshot.Read(name+" record",()=>{
                var type=row.GetType();
                var key=type.GetProperty("RawName")?.GetValue(row) as string;
                var record=type.GetProperty("ModRecord")?.GetValue(row);
                var address=record?.GetType().GetProperty("Address")?.GetValue(record);
                long pointer=address==null?0:Convert.ToInt64(address);
                var fields=ui.M.ReadPointersArray(row.Address,row.Address+56);
                var offsets=Enumerable.Range(0,fields.Count).Where(i=>pointer>0 && fields[i]==pointer)
                    .Select(i=>$"0x{i*8:X}").ToArray();
                return new { address=id(row.Address),key,definitionOffsets=offsets };
            })).ToArray();
            return new { count=rows.Length,strides,links,records };
        }
        var groups=new[]{"ImplicitMods","ExplicitMods","EnchantedMods","ScourgeMods","CrucibleMods"}
            .ToDictionary(k=>k,k=>snapshot.Read(k,()=>Group(k)));
        return new { info,mods=id(component.Address),groups,
            rarity=snapshot.Read("rarity",()=>component.ItemRarity.ToString()),
            level=snapshot.Read("level",()=>component.ItemLevel) };
    }
}
