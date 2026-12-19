namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    // Search only the map-specific tail of direct Atlas children. Geometry
    // and IsVisible are independent of whether a data row can be resolved.
    readonly record struct AtlasLink(int Field,int Via);
    AtlasLink? atlasLink;
    long nextAtlasDiscovery;
    int atlasSample;
    uint atlasGeneration;

    (string Id,string? Name)? AtlasRow(nint row)
    {
        if (row<65536 || (long)row>=0x800000000000) return null;
        var idPtr=Ptr(row);
        if (idPtr==0 || (idPtr&1)!=0) return null;
        var id=Text(idPtr,96);
        if (!id.StartsWith("MapWorlds",StringComparison.Ordinal) || id.Length is <=9 or >=96 ||
            !id.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')) return null;
        var label=Text(Ptr(row+8),96).Trim();
        if (label.Length is <2 or >=96 || label==id ||
            !label.Any(c=>char.IsAsciiLetter(c)||c is >= 'А' and <= 'я') ||
            !label.All(c=>char.IsLetterOrDigit(c)||" ’'-.,()".Contains(c))) label="";
        return (id,label.Length==0?null:label);
    }

    void ResolveAtlasNames(List<PanelNode> nodes,List<(int Index,nint Address)> entries)
    {
        if (entries.Count<2) return;
        if (atlasGeneration!=generation)
        {
            atlasGeneration=generation;
            atlasLink=null;
            nextAtlasDiscovery=0;
        }
        long now=Environment.TickCount64;
        const int start=0x280,end=0x500;
        if (atlasLink==null && now>=nextAtlasDiscovery)
        {
            nextAtlasDiscovery=now+1200;
            var found=new Dictionary<AtlasLink,HashSet<string>>();
            void Observe(AtlasLink link,nint row)
            {
                if (AtlasRow(row) is not { } value) return;
                if (!found.TryGetValue(link,out var ids)) found[link]=ids=new();
                ids.Add(value.Id);
            }
            var tail=new byte[end-start];
            var fields=new byte[0x80];
            for (int j=0;j<Math.Min(entries.Count,6);j++)
            {
                var addr=entries[(atlasSample+j)%entries.Count].Address;
                if (read(addr+start,tail)!=tail.Length) continue;
                for (int k=0;k<tail.Length;k+=8)
                {
                    var p=(nint)BitConverter.ToInt64(tail,k);
                    if (p<65536 || (long)p>=0x800000000000) continue;
                    Observe(new(start+k,-1),p);
                    if (read(p,fields)!=fields.Length) continue;
                    for (int i=0;i<fields.Length;i+=8)
                        Observe(new(start+k,i),(nint)BitConverter.ToInt64(fields,i));
                }
            }
            atlasSample=(atlasSample+6)%entries.Count;
            atlasLink=found.Where(x=>x.Value.Count>=2).OrderByDescending(x=>x.Value.Count)
                .ThenBy(x=>x.Key.Via).Select(x=>(AtlasLink?)x.Key).FirstOrDefault();
        }
        if (atlasLink is not { } link) return;
        int resolved=0;
        foreach (var (idx,addr) in entries)
        {
            var ptr=Ptr(addr+link.Field);
            if (ptr==0) continue;
            var row=link.Via<0 ? ptr : Ptr(ptr+link.Via);
            if (AtlasRow(row) is not { } map || Ptr(addr+link.Field)!=ptr) continue;
            nodes[idx]=nodes[idx] with {
                Text=map.Name,MapId=map.Id,
                MapSource=link.Via<0?$"+0x{link.Field:X}":$"+0x{link.Field:X} → +0x{link.Via:X}"
            };
            resolved++;
        }
        if (resolved==0) atlasLink=null;
    }
}
