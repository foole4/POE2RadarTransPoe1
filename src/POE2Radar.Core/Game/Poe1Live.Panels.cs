using Ui = POE2Radar.Core.Game.Poe1Offsets.Ui;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record PanelNode(string Panel, string Path, string Kind, string? Text,
        bool? Local, bool? IsVisible, float X, float Y, float Width, float Height,
        string? Slot, int? Column, int? Row, int? Columns, int? Rows, PanelItem? Item);
    public sealed record PanelSnapshot(DateTimeOffset Time, int Width, int Height, string Status,
        int? FlagOffset, int[] FlagCandidates, int Failed, bool Limited, PanelNode[] Nodes,
        PlayerEffect[] Buffs, PlayerSkill[] Skills, string PlayerStatus, double ReadMs);
    static readonly (string Name,int Offset,int Index)[] PanelRoots = [
        ("Inventory",Ui.Inventory,47),("Stash",Ui.Stash,49),("Guild Stash",Ui.GuildStash,51),
        ("NPC",Ui.NpcDialog,-1),("Rewards",Ui.Rewards,-1),("Purchase",Ui.Purchase,117),
        ("Atlas",Ui.Atlas,30),("Waypoint",Ui.World,45),("League",Ui.League,36),
        ("Affinities",Ui.Options,198),("Skills",Ui.SkillBar,-1)];
    static readonly Dictionary<int,string> Equipment = new()
    {
        [20]="Шлем",[21]="Амулет",[24]="Оружие Л",[23]="Оружие П",[26]="Смена Л",[25]="Смена П",
        [27]="Броня",[28]="Кольцо Л",[29]="Кольцо П",[31]="Перчатки",[32]="Пояс",
        [33]="Ботинки",[34]="Флаконы",[35]="Рюкзак"
    };

    static bool? CombineVisibility(bool? parent,bool? local) =>
        parent==false || local==false ? false : parent==true && local==true ? true : null;

    // The bit mask is known, its field can move. Require both visible and
    // invisible examples, including the ground layer and mutually exclusive panels.
    int[] InferFlags(nint root, nint[] children)
    {
        var samples=new Dictionary<int,byte[]>();
        // Top-level indices also move as windows open. Follow their named links.
        foreach (var (i,offset) in new[]{(2,0x758),(6,Ui.Ground),(26,0x7F0),(30,Ui.Atlas),
            (36,Ui.League),(45,Ui.World),(47,Ui.Inventory),(49,Ui.Stash),(51,Ui.GuildStash),(117,Ui.Purchase)})
        {
            var address=Ptr(root+offset);
            if (!children.Contains(address)) continue;
            if (!AddressOk(address) || Ptr(address+Ui.Parent)!=root) continue;
            var bytes=new byte[0x268];
            if (read(address,bytes)==bytes.Length) samples[i]=bytes;
        }
        if (samples.Count<8) return [];
        var rootBytes = new byte[0x268];
        if (read(root,rootBytes)!=rootBytes.Length) return [];
        var scores=new List<(int Offset,int Score)>();
        for (int off=0x1E8;off<=0x260;off+=4)
        {
            bool On(int i)=>samples.TryGetValue(i,out var data) && (BitConverter.ToUInt32(data,off)&Ui.VisibleBit)!=0;
            if ((BitConverter.ToUInt32(rootBytes,off)&Ui.VisibleBit)==0 ||
                (!On(6) && !On(2)) || On(49)&&On(51)) continue;
            int hidden=samples.Keys.Count(i=>!On(i));
            if (hidden<3 || hidden>samples.Count-2) continue;
            int active=samples.Values.Count(b=>(BitConverter.ToUInt32(b,off)&0x2000)!=0);
            if (active<3 && off!=0x1E8) continue;
            scores.Add((off,active*2+(On(2)&&On(6)?4:0)+(On(26)?2:0)+(off==0x1E8?1:0)));
        }
        return scores.OrderByDescending(x=>x.Score).Select(x=>x.Offset).ToArray();
    }

    static string PanelKind(string panel,string path, string? text)
    {
        if (panel is "Stash" or "Guild Stash")
        {
            if (path.StartsWith("2/0/0/1/4/2/") || path.StartsWith("2/0/0/1/0/")) return "tab";
            if (path.StartsWith("2/0/0/1/1/"))
            {
                var tail=path.Split('/');
                if (tail.Length==6) return "page";
                if (tail.Length>=9 && tail[7]=="1" && tail[8]=="0") return "subtab";
                if (tail.Length==10 && tail[7]=="1" && tail[8]=="1") return "page";
                if (tail.Length>=9 && tail[7]=="0") return "switch";
            }
        }
        if (panel=="Purchase" && path.StartsWith("8/0/")) return "tab";
        if (panel=="Purchase" && path.StartsWith("8/1/") && path.Split('/').Length==3) return "page";
        if (panel=="Atlas" && path.StartsWith("0/")) return "map";
        if (panel=="Waypoint" && path.Contains("/0/0/2/")) return "map";
        if (text!=null) return "text";
        return "node";
    }

    string? PanelCaption(nint address,byte[] data)
    {
        for (int off=0x280;off+32<=data.Length;off+=8)
        {
            long len=BitConverter.ToInt64(data,off+16), cap=BitConverter.ToInt64(data,off+24);
            if (len is <1 or >192 || cap<len || cap>4096 || cap<7) continue;
            nint p=cap==7 ? address+off : (nint)BitConverter.ToInt64(data,off);
            if (!AddressOk(p)) continue;
            string text=Text(p,(int)len);
            if (text.Length!=len || !text.Any(char.IsLetterOrDigit) || text.Contains('�') ||
                text.Any(c=>char.IsControl(c) && c!='\n' && c!='\r') ||
                text.Contains("Metadata/") || text.Contains(".dds")) continue;
            return text.Trim();
        }
        return null;
    }

    readonly record struct PanelWork(string Panel,nint Address,nint Parent,string Path,
        XY Origin,XY ParentSize,bool? ParentVisible,string? Slot,int Depth);
    long nextEffects;
    nint effectPlayer;
    PlayerEffect[] lastBuffs=[];
    PlayerSkill[] lastSkills=[];
    string effectStatus="";

    public PanelSnapshot ReadPanels(int width,int height,int flagOverride,bool absolute)
    {
        long started=System.Diagnostics.Stopwatch.GetTimestamp();
        double Elapsed()=>System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var time=DateTimeOffset.UtcNow;
        var state=LabelState;
        var root=Ptr(state+Ui.InGameUi);
        var area=zone.Area;
        var player=zone.Player;
        PanelSnapshot Empty(string message)=>new(time,width,height,message,null,[],0,false,[],[],[],"",Elapsed());
        if (root==0 || state==0 || area==0 || Ptr(state+Area)!=area || width<=0 || height<=0)
            return Empty("Ожидание игровой зоны");
        var ground=Ptr(root+Ui.Ground);
        long span=Ptr(ground+Ui.Children+8)-Ptr(ground+Ui.Children);
        if (ground==0 || span is not (16 or 32 or 48 or 64)) return Empty("Не подтверждена структура UI");
        int stride=(int)span/2;
        var children=ChildrenOf(root,Ui.Children,stride,4096);
        if (children==null || !children.Contains(ground)) return Empty("Корень UI изменился");
        var candidates=InferFlags(root,children);
        int? flags=flagOverride!=0 ? flagOverride : candidates.Length>0 ? candidates[0] : null;
        if (flags is <0x100 or >0x260) flags=null;
        bool? Visible(nint address)
        {
            if (flags is not int offset) return null;
            Span<byte> bytes=stackalloc byte[4];
            return read(address+offset,bytes)==4 ? (BitConverter.ToUInt32(bytes)&Ui.VisibleBit)!=0 : null;
        }
        float scale=height/Ui.ReferenceHeight;
        var view=Value<XY>(root+Ui.Size);
        if (view.Y is >=400 and <=10000 && Math.Abs(view.Y-Ui.ReferenceHeight)<2) scale=height/view.Y;
        var nodes=new List<PanelNode>();
        int failed=0;
        bool limited=false;
        var queue=new Queue<PanelWork>();
        var roots=new List<(int Offset,nint Address)>();
        // Validate parent chains up to InGameUi, including the outer NPC container.
        foreach (var (panel,offset,index) in PanelRoots)
        {
            var address=Ptr(root+offset);
            if (address==0 || address==root) { failed++; continue; }
            var parent=Ptr(address+Ui.Parent);
            bool? visible=Visible(root);
            XY origin=default;
            var p=parent;
            for (int i=0;i<8 && p!=root && AddressOk(p);i++)
            {
                visible=CombineVisibility(visible,Visible(p));
                origin+=Value<XY>(p+Ui.Position);
                p=Ptr(p+Ui.Parent);
            }
            if (p!=root || index>=0 && !children.Contains(address)) { failed++;continue; }
            roots.Add((offset,address));
            queue.Enqueue(new(panel,address,parent,"",origin,view,visible,null,0));
        }
        var pages=new List<(nint Address,bool? Visible)>();
        var seen=new HashSet<nint>();
        var buffer=new byte[0x500];
        while (queue.TryDequeue(out var work))
        {
            if (seen.Count>=5000 || (seen.Count%64==0 && seen.Count>0 && Elapsed()>90)) { limited=true; break; }
            if (!seen.Add(work.Address)) continue;
            if (read(work.Address,buffer)!=buffer.Length || (nint)BitConverter.ToInt64(buffer,Ui.Parent)!=work.Parent)
            { failed++; continue; }
            bool? local=flags is int field ? (BitConverter.ToUInt32(buffer,field)&Ui.VisibleBit)!=0 : null;
            bool? visible=CombineVisibility(work.ParentVisible,local);
            var raw=Pair(buffer,Ui.Position);
            var size=Pair(buffer,Ui.Size);
            var pos=absolute ? raw : raw+work.Origin;
            if (!float.IsFinite(pos.X)||!float.IsFinite(pos.Y)||Math.Abs(pos.X)>100000||Math.Abs(pos.Y)>100000)
                { pos=default; size=default; }
            if (!Valid(size)) size=default;
            var path=work.Path;
            var isRoot=work.Depth==0;
            bool itemPanel=work.Panel is "Stash" or "Guild Stash" or "Purchase" or "Inventory" or "Rewards" or "League" or "Atlas";
            var item=itemPanel && !isRoot && visible!=false ? ReadPanelItem(work.Address,buffer) : null;
            string? caption=visible!=false || isRoot ? PanelCaption(work.Address,buffer) : null;
            var kind=isRoot ? "panel" : item!=null ? "item" : PanelKind(work.Panel,path,caption);
            if (work.Panel=="Inventory" && work.Depth==2 && work.Slot!=null) kind="slot";
            if (isRoot || kind=="page") pages.Add((work.Address,local));
            int? x=null,y=null,w=null,h=null;
            if (item!=null && work.ParentSize.X>0 && size.X>0)
            {
                // Infer pitch only for rectangular inventories with aligned cells.
                var rel=pos-work.Origin;
                int iw=BitConverter.ToInt32(buffer,Ui.Item+8), ih=BitConverter.ToInt32(buffer,Ui.Item+12);
                float pitch=work.Slot=="Рюкзак" ? work.ParentSize.X/12 :
                    work.Slot=="Флаконы" ? work.ParentSize.X/5 :
                    item.Source=="+0x450" && iw is >=1 and <=4 && ih is >=1 and <=4 &&
                    Math.Abs(size.X/iw-size.Y/ih)<1 ? size.X/iw : 0;
                // Normal and quad grids cover the same nominal 936 UI units.
                // Reject irregular special-tab slots instead of guessing their indices.
                if (pitch==0 && Math.Abs(work.ParentSize.X-936)<4)
                {
                    if (work.Panel=="Purchase" || Math.Abs(size.X-78)<1 || Math.Abs(size.Y-78)<1) pitch=78;
                    if (work.Panel is "Stash" or "Guild Stash" && (Math.Abs(size.X-39)<1 || Math.Abs(size.Y-39)<1)) pitch=39;
                }
                if (pitch>1 && rel.X>=-1 && rel.Y>=-1 && rel.X+size.X<=work.ParentSize.X+2 &&
                    rel.Y+size.Y<=work.ParentSize.Y+2 && size.X>=pitch*.95f && size.Y>=pitch*.95f)
                {
                    static bool Aligned(float v)=>Math.Abs(v-MathF.Round(v))<.08f;
                    if (Aligned(rel.X/pitch)&&Aligned(rel.Y/pitch)&&Aligned(size.X/pitch)&&Aligned(size.Y/pitch))
                    {
                        x=(int)MathF.Round(rel.X/pitch); y=(int)MathF.Round(rel.Y/pitch);
                        w=(int)MathF.Round(size.X/pitch); h=(int)MathF.Round(size.Y/pitch);
                    }
                }
            }
            nodes.Add(new(work.Panel,path,kind,caption,local,visible,pos.X*scale,pos.Y*scale,
                size.X*scale,size.Y*scale,work.Slot,x,y,w,h,item));
            if (visible==false) continue;
            if (BitConverter.ToInt64(buffer,Ui.Children)==BitConverter.ToInt64(buffer,Ui.Children+8)) continue;
            if (work.Depth>=22) { limited=true; continue; }
            var list=ChildrenOf(work.Address,Ui.Children,stride,4096);
            if (list==null) { failed++; continue; }
            for (int i=0;i<list.Length;i++)
            {
                if (queue.Count+seen.Count>=6000) { limited=true;break; }
                if (!AddressOk(list[i])) continue;
                var slot=work.Panel=="Inventory" && path=="3" ? Equipment.GetValueOrDefault(i) : work.Slot;
                queue.Enqueue(new(work.Panel,list[i],work.Address,isRoot?i.ToString():path+"/"+i,
                    pos,size,visible,slot,work.Depth+1));
            }
        }
        if (pages.Any(p=>Visible(p.Address)!=p.Visible)) return Empty("Переключение вкладки");
        if (player!=effectPlayer || Environment.TickCount64>=nextEffects)
        {
            lastBuffs=PlayerBuffs(player,out var bs);
            lastSkills=PlayerSkills(player,out var ss);
            effectStatus=bs+" · "+ss;
            effectPlayer=player;
            nextEffects=Environment.TickCount64+1500;
        }
        if (LabelState!=state || Ptr(state+Area)!=area || Ptr(area+Character)!=player ||
            Ptr(state+Ui.InGameUi)!=root || roots.Any(r=>Ptr(root+r.Offset)!=r.Address))
            return Empty("Смена зоны или окна");
        return new(time,width,height,flags==null ? "Не определён флаг видимости" :
            $"UI · шаг {stride} · масштаб {scale:F3}",flags,candidates,failed,limited,nodes.ToArray(),
            lastBuffs,lastSkills,effectStatus,Elapsed());
    }
}
