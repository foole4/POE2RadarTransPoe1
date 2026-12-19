using Ui = POE2Radar.Core.Game.Poe1Offsets.Ui;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record PanelNode(string Panel, string Path, string Kind, string? Text,
        bool? Local, bool? IsVisible, float X, float Y, float Width, float Height,
        string? Slot, int? Column, int? Row, int? Columns, int? Rows, PanelItem? Item,
        int? GridColumns=null,int? GridRows=null,string? MapId=null,string? MapSource=null);
    public sealed record PanelSnapshot(DateTimeOffset Time, int Width, int Height, string Status,
        int? FlagOffset, int[] FlagCandidates, int Failed, bool Limited, PanelNode[] Nodes,
        PlayerEffect[] Buffs, PlayerSkill[] Skills, string PlayerStatus, double ReadMs,bool BackpackRead=false);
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

    string? PanelCaption(nint address,byte[] data,bool tab=false)
    {
        for (int off=tab?0x200:0x280;off+32<=data.Length;off+=8)
        {
            long len=BitConverter.ToInt64(data,off+16), cap=BitConverter.ToInt64(data,off+24);
            if (len is <1 or >192 || cap<len || cap>4096 || cap<7) continue;
            nint p=cap==7 ? address+off : (nint)BitConverter.ToInt64(data,off);
            if (p<65536 || (long)p>=0x800000000000 || (p&1)!=0) continue;
            string text=Text(p,(int)len);
            if (text.Length!=len || !text.Any(char.IsLetterOrDigit) || text.Contains('�') ||
                text.Any(c=>char.IsControl(c) && c!='\n' && c!='\r') ||
                text.Contains("Metadata/") || text.Contains(".dds")) continue;
            text=text.Trim();
            if (tab && (text.Length>48 || text.Any(char.IsControl) ||
                text.EndsWith("_layout") || text.EndsWith("_icon") || text.EndsWith("_bar"))) continue;
            if (text.StartsWith("Fontin",StringComparison.OrdinalIgnoreCase) ||
                text.Contains('/') || text.Contains('\\') ||
                text is "right_icon" or "left_icon" or "fade_bar" or "content_layout" ||
                text.EndsWith("_container",StringComparison.OrdinalIgnoreCase) ||
                text.EndsWith(".ogg",StringComparison.OrdinalIgnoreCase)) continue;
            return text;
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

    static void ProjectGrids(List<PanelNode> nodes,float scale)
    {
        var parents=nodes.ToDictionary(n=>(n.Panel,n.Path));
        var groups=Enumerable.Range(0,nodes.Count).Where(i=>nodes[i].Item!=null)
            .GroupBy(i=>(nodes[i].Panel,Parent:nodes[i].Path[..Math.Max(0,nodes[i].Path.LastIndexOf('/'))]));
        foreach (var group in groups)
        {
            if (!parents.TryGetValue(group.Key,out var parent)) continue;
            int cols=parent.Slot switch {
                "Рюкзак"=>12, "Флаконы"=>5,
                _ when parent.Panel=="Atlas" && Math.Abs(parent.Width/scale-312)<2=>4,
                _ when Math.Abs(parent.Width/scale-936)<2=>12,
                _=>0
            };
            if (cols==0) continue;
            static bool Aligned(float v)=>Math.Abs(v-MathF.Round(v))<.06f;
            bool Fits(PanelNode n,float pitch)
            {
                float x=(n.X-parent.X)/pitch,y=(n.Y-parent.Y)/pitch,w=n.Width/pitch,h=n.Height/pitch;
                return w is >=.95f and <=2.05f && h is >=.95f and <=4.05f &&
                    x>=-.05f && y>=-.05f && x+w<=parent.Width/pitch+.05f && y+h<=parent.Height/pitch+.05f &&
                    Aligned(x)&&Aligned(y)&&Aligned(w)&&Aligned(h);
            }
            // Both stash types fill the same area. Use all siblings before
            // deciding whether a 78-unit square is one cell or four.
            if (parent.Panel is "Guild Stash" or "Stash" &&
                group.Count(i=>Fits(nodes[i],parent.Width/24))>group.Count(i=>Fits(nodes[i],parent.Width/12)))
                cols=24;
            float pitch=parent.Width/cols;
            if (pitch<=0 || !Aligned(parent.Height/pitch)) continue;
            int Cells(float px)=>(int)MathF.Round(px/pitch);
            foreach (int i in group)
            {
                var n=nodes[i];
                if (Fits(n,pitch)) nodes[i]=n with {
                    Column=Cells(n.X-parent.X),Row=Cells(n.Y-parent.Y),Columns=Cells(n.Width),Rows=Cells(n.Height),
                    GridColumns=cols,GridRows=Cells(parent.Height)
                };
            }
        }
    }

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
        var atlasEntries=new List<(int Index,nint Address)>();
        int failed=0;
        bool limited=false;
        int expectedBag=-1,seenBag=0;
        var queue=new Queue<PanelWork>();
        var roots=new List<(int Offset,nint Address)>();
        // The Atlas may also be referenced as the hovered panel. Confirm the
        // huge square canvas and its node collection before using a fallback.
        bool AtlasShape(nint candidate)
        {
            if (!AddressOk(candidate) || Ptr(candidate+Ui.Parent)!=root || Visible(candidate)!=true) return false;
            var parts=ChildrenOf(candidate,Ui.Children,stride,64);
            if (parts is not { Length: >0 } || !AddressOk(parts[0]) || Ptr(parts[0]+Ui.Parent)!=candidate) return false;
            var canvas=Value<XY>(parts[0]+Ui.Size);
            return canvas.X>2500 && Math.Abs(canvas.X-canvas.Y)<2 &&
                ChildrenOf(parts[0],Ui.Children,stride,512) is { Length: >=100 };
        }
        nint indexedAtlas=children.Length>30 ? children[30] : 0;
        nint activeAtlas=AtlasShape(indexedAtlas) ? indexedAtlas : 0;
        // Validate parent chains up to InGameUi, including the outer NPC container.
        foreach (var (panel,offset,index) in PanelRoots)
        {
            var address=Ptr(root+offset);
            if (panel=="Atlas" && activeAtlas!=0) address=activeAtlas;
            if (panel=="Purchase" && activeAtlas!=0 && address==activeAtlas) continue;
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
            if (panel!="Atlas" || activeAtlas==0) roots.Add((offset,address));
            queue.Enqueue(new(panel,address,parent,"",origin,view,visible,null,0));
        }
        var pages=new List<(nint Address,bool? Visible)>();
        var seen=new HashSet<nint>();
        var buffer=new byte[0x500];
        int hiddenMenuBudget=384;
        var captionBuffer=new byte[0x700];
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
            bool bag=work.Panel=="Inventory" && work.Slot=="Рюкзак" && visible==true;
            if(work.Panel=="Inventory" && work.Slot=="Рюкзак" && work.Depth==3) seenBag++;
            if(bag && work.Depth==2) expectedBag=0;
            bool itemPanel=work.Panel is "Stash" or "Guild Stash" or "Purchase" or "Inventory" or "Rewards" or "League" or "Atlas";
            var item=itemPanel && !isRoot && visible!=false ? ReadPanelItem(work.Address,buffer) : null;
            bool stash=work.Panel is "Stash" or "Guild Stash";
            bool menu=stash && (path is "2/0/0/1/4" or "2/0/0/1/4/2" ||
                path.StartsWith("2/0/0/1/4/2/")) && work.Depth<=12;
            bool tab=stash && PanelKind(work.Panel,path,null) is ("tab" or "subtab");
            string? caption=null;
            if (tab && (visible!=false || menu))
            {
                var source=read(work.Address,captionBuffer)==captionBuffer.Length ? captionBuffer : buffer;
                caption=PanelCaption(work.Address,source,true);
            }
            else if (visible!=false || isRoot) caption=PanelCaption(work.Address,buffer);
            var kind=isRoot ? "panel" : item!=null ? "item" : PanelKind(work.Panel,path,caption);
            if (work.Panel=="Inventory" && work.Depth==2 && work.Slot!=null) kind="slot";
            if (isRoot || kind=="page") pages.Add((work.Address,local));
            // Special tabs place a single item in a dedicated slot. Its inner
            // offset may be a virtual grid position outside the actual window.
            if (item!=null && !absolute && work.Panel is ("Stash" or "Guild Stash") &&
                size.X is >0 and <100 && XY.Distance(size,work.ParentSize)<1)
                pos=work.Origin;
            if (work.Panel=="Atlas" && kind=="map" && work.Depth==2)
            {
                caption=null;
                if (visible==true && size.X is >=35 and <=88 && Math.Abs(size.X-size.Y)<1)
                    atlasEntries.Add((nodes.Count,work.Address));
            }
            nodes.Add(new(work.Panel,path,kind,caption,local,visible,pos.X*scale,pos.Y*scale,
                size.X*scale,size.Y*scale,work.Slot,null,null,null,null,item));
            // The dropdown owns the ordered labels even when closed. Preserve
            // inherited visibility and never inspect hidden grids for items.
            if (visible==false && (!menu || hiddenMenuBudget<=0)) continue;
            if (BitConverter.ToInt64(buffer,Ui.Children)==BitConverter.ToInt64(buffer,Ui.Children+8)) continue;
            if (work.Depth>=22) { limited=true; continue; }
            var list=ChildrenOf(work.Address,Ui.Children,stride,4096);
            if (list==null) { if(bag && work.Depth==2) expectedBag=-1; failed++; continue; }
            if(bag && work.Depth==2) expectedBag=list.Count(a=>AddressOk(a));
            int? shift=null;
            if (work.Panel=="Inventory" && path=="3")
            {
                // Decorations inserted before the equipment block vary per session.
                for (int j=15;j<list.Length && j<256;j++)
                    if (AddressOk(list[j]) && XY.Distance(Value<XY>(list[j]+Ui.Size),new XY(936,390))<2 &&
                        AddressOk(list[j-1]) && XY.Distance(Value<XY>(list[j-1]+Ui.Size),new XY(390,156))<2)
                    { shift=j-35; break; }
            }
            for (int i=0;i<list.Length;i++)
            {
                if (queue.Count+seen.Count>=6000) { limited=true;break; }
                if (!AddressOk(list[i])) continue;
                if (visible==false)
                {
                    if (path=="2/0/0/1/4" && i!=2) continue;
                    if (hiddenMenuBudget--<=0) { limited=true;break; }
                }
                var slot=shift is int delta ? Equipment.GetValueOrDefault(i-delta) : work.Slot;
                if(shift==null && work.Panel=="Inventory" && path=="3" &&
                    XY.Distance(Value<XY>(list[i]+Ui.Size),new XY(936,390))<2) slot="Рюкзак";
                queue.Enqueue(new(work.Panel,list[i],work.Address,isRoot?i.ToString():path+"/"+i,
                    pos,size,visible,slot,work.Depth+1));
            }
        }
        ProjectGrids(nodes,scale);
        ResolveAtlasNames(nodes,atlasEntries);
        if (activeAtlas!=0 && !AtlasShape(activeAtlas)) return Empty("Переключение Atlas");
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
            lastBuffs,lastSkills,effectStatus,Elapsed(),expectedBag==seenBag);
    }
}
