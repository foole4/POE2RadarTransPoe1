namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record PanelGem(int Socket, string Name, string Path, int? Level, uint? Experience);
    public sealed record PanelItem(string Name, string Path, string? Icon, int? Stack, PanelGem? Gem,
        PanelGem[] Gems, string Source, int? Quality=null, ItemProperties? Properties=null);
    public sealed record PlayerEffect(string Name, int? Charges, float? Seconds);
    public sealed record PlayerSkill(int Id, string? Name, int? Uses);

    nint Owned(nint entity, ReadOnlySpan<byte> name)
    {
        var component = NamedComponent(entity,name);
        return component != 0 && Ptr(component+8)==entity ? component : 0;
    }

    string ItemName(nint item,string path)
    {
        var component = Owned(item,"Base\0"u8);
        var row = component==0 ? 0 : Ptr(component+0x10);
        string? expected = ReferenceName(path);
        return (row==0 ? null : BaseName(row,expected)) ?? expected ?? Path.GetFileName(path);
    }

    PanelGem? ReadPanelGem(nint item,string path,int socket)
    {
        if (!path.StartsWith("Metadata/Items/Gems/",StringComparison.OrdinalIgnoreCase)) return null;
        var gem = Owned(item,"SkillGem\0"u8);
        var name = ItemName(item,path);
        // Accept a level only beside consistent cumulative experience bounds.
        if (gem!=0)
        {
            Span<byte> data = stackalloc byte[0x48];
            if (read(gem,data)==data.Length)
                foreach (int off in new[]{0x2C,0x1C,0x24,0x34})
                {
                    int level = BitConverter.ToInt32(data[off..]);
                    uint xp = BitConverter.ToUInt32(data[(off-4)..]);
                    uint prev = BitConverter.ToUInt32(data[(off+4)..]);
                    uint next = BitConverter.ToUInt32(data[(off+8)..]);
                    if (level is >=1 and <=50 && prev<=xp && (next>prev && xp<=next || next==0 && prev>0))
                        return new(socket,name,path,level,xp);
                }
        }
        return new(socket,name,path,null,null);
    }

    PanelItem? ReadPanelItem(nint node,byte[] data)
    {
        foreach (int offset in PanelItemFields)
        {
            var item=(nint)BitConverter.ToInt64(data,offset);
            if (!AddressOk(item) || item==node) continue;
            var path=Metadata(item);
            if (!path.StartsWith("Metadata/Items/",StringComparison.OrdinalIgnoreCase) || path.Any(char.IsControl)) continue;
            var render=Owned(item,"RenderItem\0"u8);
            string? icon=render==0 ? null : Text(Ptr(render+0x28),256).Replace('\\','/');
            if (icon?.StartsWith("Art/2DItems/",StringComparison.OrdinalIgnoreCase)!=true) icon=null;
            var stack=Owned(item,"Stack\0"u8);
            int quantity=stack==0 ? 0 : Value<int>(stack+0x18);
            var sockets=Owned(item,"Sockets\0"u8);
            var gems=new List<PanelGem>();
            if (sockets!=0)
            {
                // Six contiguous slots, including empty sockets. Do not compact indices.
                for (int i=0;i<6;i++)
                {
                    var child=Ptr(sockets+0x48+8*i);
                    if (!AddressOk(child)) continue;
                    var gem=ReadPanelGem(child,Metadata(child),i);
                    if (gem!=null && Ptr(sockets+0x48+8*i)==child) gems.Add(gem);
                }
            }
            int? quality=null;
            var qualityComponent=Owned(item,"Quality\0"u8);
            if (qualityComponent!=0)
            {
                var q=Value<int>(qualityComponent+0x18);
                if (q is >0 and <=100) quality=q;
            }
            var standalone=ReadPanelGem(item,path,-1);
            string name=standalone?.Name ?? ItemName(item,path);
            var properties=ReadProperties(item,path);
            if (Ptr(node+offset)!=item || Metadata(item)!=path) return null;
            return new(name,path,icon,quantity is >0 and <=1000000 ? quantity : null,
                standalone,gems.ToArray(),$"+0x{offset:X}",quality,properties);
        }
        return null;
    }
    static readonly int[] PanelItemFields = [Poe1Offsets.Ui.Item,0x380];

    // Older component layouts are candidates only. Never publish an arbitrary
    // counter without a corresponding definition or a validated skill record.
    string? DefinitionId(nint row)
    {
        if (!AddressOk(row)) return null;
        var p=Ptr(row);
        if (!AddressOk(p)) return null;
        var s=Text(p,96);
        return s.Length is >1 and <96 && s.Any(char.IsAsciiLetter) &&
            s.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'||c==' ') ? s : null;
    }

    PlayerEffect[] PlayerBuffs(nint player,out string status)
    {
        status="Buffs не подтверждены";
        var buffs=Owned(player,"Buffs\0"u8);
        if (buffs==0) return [];
        for (int off=0x10;off<=0x300;off+=8)
        {
            var rows=ChildrenOf(buffs,off,8,256);
            if (rows==null || rows.Length==0 || !AddressOk(rows[0])) continue;
            var result=new List<PlayerEffect>();
            foreach (var buff in rows)
            {
                if (!AddressOk(buff)) continue;
                var name=DefinitionId(Ptr(buff+8));
                if (name==null) continue;
                float max=Value<float>(buff+0x18), timer=Value<float>(buff+0x1C);
                int count=Value<ushort>(buff+0x42);
                result.Add(new(name,count is >0 and <=999 ? count : null,
                    max is >0.01f and <86400 && timer>0 && timer<=max ? timer : null));
            }
            if (result.Count>0 && result.Count*2>=rows.Length && (off==0x160 || result.Count>=2))
            {
                status=$"Buffs +0x{off:X} · {result.Count}/{rows.Length}";
                return result.ToArray();
            }
        }
        return [];
    }

    PlayerSkill[] PlayerSkills(nint player,out string status)
    {
        status="ActorSkills не подтверждены";
        var actor=Owned(player,"Actor\0"u8);
        if (actor==0) return [];
        // Candidate vector of skill pointers. Match the GrantedEffectsPerLevel
        // row to a textual skill id before exposing a candidate.
        for (int off=0x300;off<=0xA00;off+=8)
        {
            var rows=ChildrenOf(actor,off,8,256);
            if (rows==null || rows.Length<2 || !AddressOk(rows[0])) continue;
            var result=new List<PlayerSkill>();
            foreach (var skill in rows)
            {
                if (!AddressOk(skill)) continue;
                int id=Value<ushort>(skill+0x10);
                var effects=Ptr(skill+0x18);
                if (id==0 || !AddressOk(effects)) continue;
                var name=DefinitionId(Ptr(effects)) ?? DefinitionId(effects);
                if (name==null) continue;
                int uses=Value<int>(skill+0x84);
                result.Add(new(id,name,uses is >0 and <100 ? uses : null));
            }
            if (result.Count>=2 && result.Count*2>=rows.Length)
            {
                status=$"ActorSkills +0x{off:X} · {result.Count}/{rows.Length}";
                return result.ToArray();
            }
        }
        return [];
    }
}
