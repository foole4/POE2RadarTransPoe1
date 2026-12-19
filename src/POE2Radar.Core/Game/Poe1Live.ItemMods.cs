namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record Affix(string Id,int[]? Values,int Vector);
    public sealed record WeaponStats(int Min,int Max,int AttackMs,int Critical);
    public sealed record ItemProperties(string? Title,string? Rarity,int? Level,int? Required,
        bool? Identified,Affix[] Affixes,string Status,WeaponStats? Weapon);

    // GameOffsets' flattened fields are not a native struct. Locate bounded
    // vectors on the owned Mods component and validate their data independently.
    const int ModStride=56;
    static long ModLong(byte[] bytes,int offset)=>BitConverter.ToInt64(bytes,offset);
    static int VectorLength(byte[] bytes,int offset,int stride,int limit)
    {
        long first=ModLong(bytes,offset),end=ModLong(bytes,offset+8),cap=ModLong(bytes,offset+16);
        if (first==0 && end==0 && cap==0) return 0;
        if (first<65536 || cap>=0x800000000000 || first>end || end>cap ||
            cap-first>stride*limit || (end-first)%stride!=0 || (cap-first)%stride!=0) return -1;
        return (int)((end-first)/stride);
    }

    string? ItemTitle(byte[] data,int off)
    {
        // Generated names may consist of two name records.
        foreach (var stride in new[]{40,16,8})
        {
            int count=VectorLength(data,off,stride,2);
            if (count<1) continue;
            var first=(nint)ModLong(data,off);
            foreach (int field in new[]{16,0,8})
            {
                if (field>=stride) continue;
                var parts=new List<string>();
                for (int i=0;i<count;i++)
                {
                    var row=Ptr(first+i*stride+field);
                    if (row==0) break;
                    string name=Text(Ptr(row),80).Trim();
                    if (name.Length is <2 or >=80 || !name.Any(char.IsLetter) ||
                        !name.All(c=>char.IsLetterOrDigit(c) || " ’'-.".Contains(c))) break;
                    parts.Add(name);
                }
                if (parts.Count==count) return string.Join(" ",parts);
            }
        }
        return null;
    }

    int[]? Rolls(byte[] data,int off)
    {
        long start=ModLong(data,off),end=ModLong(data,off+8);
        if (start==0 && end==0) return [];
        if (start<65536 || end<start || end>=0x800000000000 || end-start>40 || (end-start)%4!=0) return null;
        var bytes=new byte[(int)(end-start)];
        if (bytes.Length>0 && read((nint)start,bytes)!=bytes.Length) return null;
        var values=new int[bytes.Length/4];
        Buffer.BlockCopy(bytes,0,values,0,bytes.Length);
        return values;
    }

    WeaponStats? ReadWeapon(nint item)
    {
        var weapon=Owned(item,"Weapon\0"u8);
        if (weapon==0) return null;
        var row=Ptr(weapon+0x28);
        Span<byte> stats=stackalloc byte[16];
        if (row==0 || read(row+0x14,stats)!=stats.Length) return null;
        int min=BitConverter.ToInt32(stats),max=BitConverter.ToInt32(stats[4..]),
            ms=BitConverter.ToInt32(stats[8..]),crit=BitConverter.ToInt32(stats[12..]);
        return min>=0 && max>=min && max<=100000 && ms is >=100 and <=10000 && crit is >=0 and <=10000
            ? new(min,max,ms,crit) : null;
    }

    ItemProperties? ReadProperties(nint item,string path)
    {
        var weapon=path.StartsWith("Metadata/Items/Weapons/",StringComparison.Ordinal) ? ReadWeapon(item) : null;
        var mods=Owned(item,"Mods\0"u8);
        if (mods==0 && weapon==null) return null;
        var bytes=new byte[0x300];
        ItemProperties Missing()=>new(null,null,null,null,null,[],"Mods не подтверждён",weapon);
        if (mods==0 || read(mods,bytes)!=bytes.Length) return Missing();

        var affixes=new List<Affix>();
        var verified=new HashSet<int>();
        int candidates=0;
        for (int off=0x10;off<=bytes.Length-24 && affixes.Count<48;off+=8)
        {
            int count=VectorLength(bytes,off,ModStride,24);
            if (count<=0 || ++candidates>12) continue;
            var first=(nint)ModLong(bytes,off);
            var records=new byte[count*ModStride];
            if (read(first,records)!=records.Length) continue;
            var group=new List<Affix>();
            for (int i=0;i<records.Length;i+=ModStride)
            {
                var row=(nint)ModLong(records,i+0x28);
                if (row<65536 || (long)row>=0x800000000000) break;
                var key=DefinitionId(row);
                if (key==null || key.Contains(' ')) break;
                group.Add(new(key,Rolls(records,i),off));
            }
            if (group.Count!=count || Ptr(mods+off)!=first || Ptr(mods+off+8)!=first+records.Length) continue;
            verified.Add(off);
            affixes.AddRange(group);
        }
        if (verified.Count==0) return Missing();
        string? title=null,rarity=null;
        int? level=null,required=null;
        bool? identified=null;
        // Only report a header when a name vector, flags and a verified
        // modifier vector all agree with the candidate layout.
        for (int off=0x10;off+0xE0<=bytes.Length;off+=8)
        {
            int r=BitConverter.ToInt32(bytes,off+0x20);
            if (r is <0 or >3 || bytes[off+0x18]>1 || BitConverter.ToUInt32(bytes,off+0x1C)>16) continue;
            int first=off+0x28;
            if (!verified.Any(v=>v>=first && v<=first+96 && (v-first)%24==0)) continue;
            if (Enumerable.Range(0,5).Any(i=>VectorLength(bytes,first+i*24,ModStride,24)<0)) continue;
            string? candidate=ItemTitle(bytes,off);
            if (r>=2 && candidate==null || r<2 && ModLong(bytes,off)!=0) continue;
            if (r<2 && (bytes[off+0x18]!=1 || ModLong(bytes,off+8)!=0 || ModLong(bytes,off+16)!=0)) continue;
            if (r==0 && (!verified.Contains(first) || verified.Contains(first+24))) continue;
            if (r==1 && !verified.Contains(first+24)) continue;
            title=candidate;
            rarity=r switch { 0=>"Normal",1=>"Magic",2=>"Rare",_=>"Unique" };
            identified=bytes[off+0x18]!=0;
            int il=BitConverter.ToInt32(bytes,off+0xD0),req=BitConverter.ToInt32(bytes,off+0xD4);
            if (il is >=1 and <=100 && req is >=0 and <=100) { level=il;required=req; }
            break;
        }
        // A readable generated name can survive a changed rarity layout.
        // Accept only a single distinct name from a short, well-formed vector.
        if (title==null && rarity==null && verified.Count!=0)
        {
            var names=new HashSet<string>();
            for (int off=0x10;off<verified.Min();off+=8)
            {
                if (ModLong(bytes,off)==0) continue;
                if (ItemTitle(bytes,off) is string found) names.Add(found);
            }
            if (names.Count==1) title=names.Single();
        }
        if (Ptr(mods+8)!=item) return null;

        return new(title,rarity,level,required,identified,affixes.ToArray(),
            rarity==null ? "Прочитаны модификаторы · заголовок не подтверждён" : "Заголовок Mods · экспериментально",weapon);
    }
}
