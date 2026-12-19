using Ui = POE2Radar.Core.Game.Poe1Offsets.Ui;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    static readonly int[] UiRoots = [Ui.InGameUi, Ui.AlternateUi];
    readonly record struct GroundTree(int Root, nint UiAddress, nint Container,
        int Vector, int Stride, int Parent, nint Normal, nint Hovered);
    GroundTree? groundTree;
    long nextGroundSearch;
    int sizeField = -1, positionField = -1;
    float unit;
    int clientHeight;
    public string GroundStatus { get; private set; } = "";

    void ResetGround()
    {
        OffscreenLabels = [];
        groundTree = null;
        nextGroundSearch = 0;
        sizeField = positionField = -1;
        unit = 0;
        GroundStatus = "";
    }

    // The two layers are siblings. Hovering moves an element between them.
    // Require an ordered vector and reciprocal links, without assuming a Self offset.
    nint[]? ChildrenOf(nint parent,int offset,int stride,int limit)
    {
        nint first = Ptr(parent+offset), end = Ptr(parent+offset+8);
        if (first == 0) return end == 0 ? [] : null;
        long bytes = end-first;
        if (bytes < 0 || bytes > limit*stride || bytes%stride != 0) return null;
        if (bytes == 0) return [];
        var data = new byte[(int)bytes];
        if (read(first,data) != data.Length || Ptr(parent+offset)!=first || Ptr(parent+offset+8)!=end) return null;
        var result = new nint[data.Length/stride];
        for (int i=0; i<result.Length; i++)
            result[i] = (nint)BitConverter.ToInt64(data,i*stride);
        return result;
    }

    GroundTree? ResolveGround(nint state)
    {
        Span<byte> header = stackalloc byte[0x300];
        var checkedUi = new HashSet<nint>();
        foreach (int root in UiRoots)
        {
            var ui = Ptr(state+root);
            if (ui==0 || !checkedUi.Add(ui)) continue;
            var ground = Ptr(ui+Ui.Ground);
            if (ground==0 || ground==ui) continue;
            GroundStatus = $"UI +{root:X} → +{Ui.Ground:X} · не подтверждены Children/Parent";
            int n = ReadPrefix(ground,header);
            for (int vector=0; vector+16<=n; vector+=8)
            {
                long first = BitConverter.ToInt64(header[vector..]);
                long bytes = BitConverter.ToInt64(header[(vector+8)..])-first;
                if (!AddressOk(first) || bytes is not (16 or 32 or 48 or 64)) continue;
                int stride = (int)bytes/Ui.GroupCount;
                var groups = ChildrenOf(ground,vector,stride,Ui.GroupCount);
                if (groups is not { Length: Ui.GroupCount } || groups[0]==groups[1] ||
                    !AddressOk(groups[0]) || !AddressOk(groups[1])) continue;
                var siblings = ChildrenOf(ui,vector,stride,4096);
                if (siblings == null || (siblings.ElementAtOrDefault(Ui.GroundChildIndex) != ground &&
                    !siblings.Contains(ground))) continue;
                for (int parent=8; parent+8<=n; parent+=8)
                {
                    if (BitConverter.ToInt64(header[parent..]) != ui ||
                        Ptr(groups[0]+parent)!=ground || Ptr(groups[1]+parent)!=ground) continue;
                    return new GroundTree(root,ui,ground,vector,stride,parent,groups[0],groups[1]);
                }
            }
        }
        if (GroundStatus.Length==0) GroundStatus="Не найден контейнер подписей PoE1";
        return null;
    }

    static XY Pair(byte[] data,int offset) => new(BitConverter.ToSingle(data,offset),BitConverter.ToSingle(data,offset+4));

    // In the reference captures both layers have the ground viewport height,
    // including while inventory changes its width. Derive scale from that height.
    void FindGeometry(GroundTree tree, int width, int height, byte[] sample, XY? cursor)
    {
        if (clientHeight != height)
        {
            sizeField = positionField = -1;
            clientHeight = height;
        }
        if (sizeField < 0)
        {
            var ground = new byte[0x400];
            var layer = new byte[ground.Length];
            if (read(tree.Container,ground)!=ground.Length || read(tree.Normal,layer)!=layer.Length) return;
            var sizes = new List<(int Offset,float Scale)>();
            for (int off=0x40; off+8<=ground.Length; off+=4)
            {
                var view = Pair(ground,off);
                if (!(view.Y>=400 && view.Y<=10000 && view.X>0 && view.X<=16000) ||
                    Pair(layer,off)!=view) continue;
                float scale = height/view.Y;
                if (!(view.X*scale>width*.25f && view.X*scale<=width+2)) continue;
                var size = Pair(sample,off)*scale;
                if (size.X>=12 && size.X<width*.75f && size.Y>=6 && size.Y<height*.2f)
                    sizes.Add((off,scale));
            }
            if (sizes.Count>1)
            {
                var normalized = sizes.Where(s=>Math.Abs(s.Scale*Ui.ReferenceHeight-height)<1).ToList();
                if (normalized.Count==1) sizes=normalized;
            }
            if (sizes.Count!=1) return;
            (sizeField,unit) = sizes[0];
        }
        if (positionField >= 0 || cursor is not XY mouse) return;
        var sz = Pair(sample,sizeField)*unit;
        var options = new List<int>();
        for (int i=0x40; i+8<=sample.Length; i+=4)
        {
            if (Math.Abs(i-sizeField)<8) continue;
            var pos = Pair(sample,i)*unit;
            if (pos.X>=0 && pos.Y>=0 && mouse.X>=pos.X && mouse.X<pos.X+sz.X &&
                mouse.Y>=pos.Y && mouse.Y<pos.Y+sz.Y) options.Add(i);
        }
        if (options.Count == 1) positionField = options[0];
    }

    string? GroundText(nint element,byte[] data)
    {
        for (int offset=0x100; offset+32<=data.Length; offset+=8)
        {
            long length = BitConverter.ToInt64(data,offset+16), cap = BitConverter.ToInt64(data,offset+24);
            if (length is < 2 or > 256 || cap<length || cap>4096) continue;
            nint address = cap==7 ? element+offset : (nint)BitConverter.ToInt64(data,offset);
            if (!AddressOk(address)) continue;
            var str = Text(address,(int)length);
            if (str.Length==length && str.Any(char.IsLetter) && !str.Contains('�') &&
                !str.Contains("Metadata/") && !str.Contains(".dds") &&
                !str.Any(c=>char.IsControl(c) && c!='\n' && c!='\r')) return str.Trim();
        }
        return null;
    }

    // Match both ends of a label record to independent, current collections.
    // Element.Entity is not necessarily the world object owning the label.
    Dictionary<nint,nint> GroundOwners(nint ground,HashSet<nint> elements)
    {
        var owners = new Dictionary<nint,nint>();
        void Link(nint el,nint owner)
        {
            if (!elements.Contains(el) || !entityPaths.ContainsKey(owner)) return;
            if (!owners.TryAdd(el,owner) && owners[el]!=owner) owners[el]=0;
        }
        void Record(ReadOnlySpan<byte> row)
        {
            nint el=0, owner=0;
            for (int j=0; j+8<=row.Length; j+=8)
            {
                var p=(nint)BitConverter.ToInt64(row[j..]);
                if (elements.Contains(p)) { if (el!=0 && el!=p) return; el=p; }
                if (entityPaths.ContainsKey(p)) { if (owner!=0 && owner!=p) return; owner=p; }
            }
            if (el!=0 && owner!=0) Link(el,owner);
        }
        int budget = 2048;
        void VisibleRows(nint first,long span)
        {
            if (!AddressOk(first) || span is < Ui.LabelStride or > 131072 || span%Ui.LabelStride!=0) return;
            for (int j=0; j<span && budget>0; j+=Ui.LabelStride)
            {
                budget--;
                var el=Ptr(first+j);
                if (!elements.Contains(el)) return;
                if (entityIds.TryGetValue(Value<uint>(first+j+Ui.EntityId),out var owner)) Link(el,owner);
            }
        }
        Span<byte> data = stackalloc byte[0x680];
        int bytes = ReadPrefix(ground+0x180,data);
        Span<byte> row = stackalloc byte[0x80];
        for (int off=0; off+16<=bytes && budget>0; off+=8)
        {
            var head=(nint)BitConverter.ToInt64(data[off..]);
            long count=BitConverter.ToInt64(data[(off+8)..]);
            if (!AddressOk(head)) continue;
            if (count is >0 and <=4096)
            {
                var node=Ptr(head);
                if (node==0 || node==head || Ptr(node+8)!=head) continue;
                for (int k=0; k<count && node!=head && node!=0 && budget>0; k++)
                {
                    budget--;
                    if (read(node,row)!=row.Length) break;
                    Record(row[16..64]);
                    var nested=(nint)BitConverter.ToInt64(row[16..]);
                    var next=(nint)BitConverter.ToInt64(row);
                    if (AddressOk(nested) && !elements.Contains(nested) && !entityPaths.ContainsKey(nested)
                        && read(nested,row)==row.Length) Record(row[..64]);
                    if (!AddressOk(next) || Ptr(next+8)!=node) break;
                    node=next;
                }
            }
            long span=count-head;
            if (span is < Ui.LabelStride or > 131072 || off+24>bytes ||
                BitConverter.ToInt64(data[(off+16)..])<count) continue;
            VisibleRows(head,span);
            if (span%Ui.GroupStride!=0) continue;
            for (int j=0; j<span && budget>0; j+=Ui.GroupStride)
            {
                budget--;
                var first=Ptr(head+j);
                var end=Ptr(head+j+8);
                if (first!=0 && end>first && Ptr(head+j+16)>=end)
                    VisibleRows(first,end-first);
            }
        }
        return owners;
    }

    ScreenLabel[]? GroundLabels(nint state,int width,int height,XY? cursor,long now)
    {
        if (groundTree is { } old && (Ptr(state+old.Root)!=old.UiAddress ||
            Ptr(old.UiAddress+Ui.Ground)!=old.Container || Ptr(old.Normal+old.Parent)!=old.Container ||
            Ptr(old.Hovered+old.Parent)!=old.Container)) ResetGround();
        if (groundTree==null && now>=nextGroundSearch)
        {
            nextGroundSearch=now+1000;
            GroundStatus="";
            groundTree=ResolveGround(state);
        }
        if (groundTree is not { } tree) return null;
        var normal=ChildrenOf(tree.Normal,tree.Vector,tree.Stride,4096);
        var raised=ChildrenOf(tree.Hovered,tree.Vector,tree.Stride,4096);
        if (normal==null || raised==null) { ResetGround(); return []; }
        var elements=normal.Concat(raised).Where(x=>AddressOk(x)).ToHashSet();
        var prefix=$"PoE1 UI +{tree.Root:X} → +{Ui.Ground:X} · Children +{tree.Vector:X} · Parent +{tree.Parent:X} · элементов {elements.Count}";
        GroundStatus=prefix;
        if (elements.Count==0) return [];
        var data=new byte[0x440];
        float right=width, bottom=height;
        if (tree.Vector==Ui.Children && tree.Parent==Ui.Parent)
        {
            // Both layers share the viewport. No sample, cursor or raised child is required.
            var view=Value<XY>(tree.Container+Ui.Size);
            if (!(view.Y>=400 && view.Y<=10000 && view.X>0 && view.X<=16000) ||
                Value<XY>(tree.Normal+Ui.Size)!=view ||
                !(view.X*height/view.Y>width*.25f && view.X*height/view.Y<=width+2))
            {
                GroundStatus=prefix+" · ожидание размеров области UI";
                return [];
            }
            sizeField=Ui.Size;
            positionField=Ui.Position;
            unit=height/view.Y;
            right=Math.Min(width,view.X*unit);
        }
        else
        {
            // Retain interactive discovery only for other layouts.
            if (positionField<0 || clientHeight!=height)
            {
                var hover=Ptr(tree.Container+Ui.HoveredLabel);
                bool pointing=hover!=0 && Ptr(state+Ui.Hover)==hover && raised.Contains(hover);
                if (read(pointing ? hover : elements.First(),data)!=data.Length) return [];
                FindGeometry(tree,width,height,data,pointing ? cursor : null);
            }
            if (sizeField>=0)
            {
                var view=Value<XY>(tree.Container+sizeField)*unit;
                if (!Valid(view)) return [];
                right=Math.Min(right,view.X);
                bottom=Math.Min(bottom,view.Y);
            }
        }
        var owners=GroundOwners(tree.Container,elements);
        var output=new List<ScreenLabel>();
        var outside=new List<ScreenLabel>();
        int texts=0;
        foreach (var el in elements)
        {
            if (read(el,data)!=data.Length) continue;
            var parent=(nint)BitConverter.ToInt64(data,tree.Parent);
            if (parent!=tree.Normal && parent!=tree.Hovered) continue;
            var text=GroundText(el,data);
            if (text!=null) texts++;
            if (!owners.TryGetValue(el,out var entity) || entity==0 ||
                !entityPaths.TryGetValue(entity,out var path)) continue;
            XY pos, size;
            if (positionField>=0 && sizeField>=0)
            {
                pos=Pair(data,positionField)*unit;
                size=Pair(data,sizeField)*unit;
            }
            else if (tree.Parent is not (0xB8 or 0x140 or 0x148) ||
                !TryBox(el,width,height,tree.Parent,out pos,out size)) continue;
            if (!(size.X>=6 && size.Y>=5 && size.X<width*.8f && size.Y<height*.3f) ||
                !float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || pos==XY.Zero ||
                Metadata(entity)!=path) continue;
            bool inside=pos.X>=0 && pos.Y>=0 && pos.X+size.X<=right && pos.Y+size.Y<=bottom;
            (inside ? output : outside).Add(new(path,path.Equals(Ui.WorldItem,StringComparison.OrdinalIgnoreCase),
                pos.X,pos.Y,size.X,size.Y){ Entity=entity,Element=el,Text=text,Source="PoE1 UI" });
        }
        GroundStatus=prefix+$" · текстов {texts} · связей {owners.Count(x=>x.Value!=0)} · рамок {output.Count} · вне области {outside.Count}"+
            (positionField>=0 ? $" · XY +{positionField:X} · размер +{sizeField:X}" :
             sizeField<0 ? " · размер не определён" : " · наведите курсор на игровую надпись");
        if (Ptr(state+tree.Root)!=tree.UiAddress || Ptr(tree.UiAddress+Ui.Ground)!=tree.Container) return [];
        OffscreenLabels=outside.ToArray();
        return output.Count==0 && outside.Count==0 && positionField<0 ? null : output.ToArray();
    }
}
