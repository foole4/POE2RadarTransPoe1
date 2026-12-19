using POE2Radar.Core.Game;
namespace POE2Radar.Overlay.Platform.Plugins;

internal sealed class InventoryHelper(PlatformOptions config) : IJob
{
    public string Status {get;private set;}="InventoryHelper";
    long since,next;
    int count;
    string? itemPath,prepared;
    long destinationBefore;
    bool opened,requested;
    string? pressed,pending;
    DateTimeOffset stamp;
    public bool Step(Context c)
    {
        if(since==0) since=c.Now;
        if(c.Now-since>6500) throw new InvalidOperationException("Таймаут · "+Status);
        if(c.Now<next || stamp==c.Panels.Time) return false;
        stamp=c.Panels.Time;
        var visible=c.Panels.Nodes.Where(n=>n.IsVisible==true).ToArray();
        if(visible.Any(n=>n.Kind=="panel" && n.Panel!=config.Stash && n.Panel is not ("Inventory" or "Skills")))
            throw new InvalidOperationException("Закройте другие окна");
        if(!visible.Any(n=>n.Kind=="panel" && n.Panel==config.Stash))
        {
            if(opened) throw new InvalidOperationException("Сундук закрыт");
            Status="Ожидание "+config.Stash;
            if(requested) return false;
            var label=c.Labels.FirstOrDefault(l=>!l.Loot && (string.Equals(l.Text?.Trim(),config.Stash,StringComparison.OrdinalIgnoreCase) ||
                l.Path.EndsWith(config.Stash=="Stash"?"/Stash":"/GuildStash",StringComparison.OrdinalIgnoreCase)));
            if(label==null) return false;
            float x=label.X+label.Width/2,y=label.Y+label.Height/2;
            if(!c.Hover(label)) c.Input.Move(x,y);
            else { c.Input.Click(x,y);requested=true; }
            return false;
        }
        opened=true;
        var target=Poe1Live.Storage(c.Panels,config.Stash,config.Folder.Trim(),config.Tab.Trim());
        if(!target.Ready)
        {
            if(count>0 || pending!=null) throw new InvalidOperationException("Вкладка сменилась");
            Status=target.Reason;
            if(target.Button is {} b && b.Path!=pressed)
            {
                c.Input.Click(b.X+b.Width/2,b.Y+b.Height/2);
                pressed=b.Path;since=c.Now;next=c.Now+400;
            }
            return false;
        }
        if(!visible.Any(n=>n.Panel=="Inventory" && n.Kind=="slot" && n.Slot=="Рюкзак"))
        { Status="Не найден рюкзак";return false; }
        if(c.Panels.Limited) throw new InvalidOperationException("Неполное дерево интерфейса");
        long Destination()=>visible.Where(n=>n.Panel==config.Stash && n.Item!=null && n.Item.Path==itemPath)
            .Sum(n=>(long)(n.Item?.Stack??1));
        var items=visible.Where(n=>n.Panel=="Inventory" && n.Slot=="Рюкзак" && n.Item!=null).ToArray();
        static string Id(Poe1Live.PanelNode item)=>$"{item.Column}/{item.Row}/{item.Item?.Path}";
        if(pending!=null)
        {
            if(items.Any(n=>Id(n)==pending)) return false;
            if(Destination()<=destinationBefore)
            {
                Status="Предмет исчез из рюкзака, ожидаю подтверждения в сундуке";
                return false;
            }
            count++;pending=null;since=c.Now;
        }
        var item=items.FirstOrDefault(n=>!Poe1Live.Protected(n,config.Locked));
        if(item==null)
        {
            if(items.Any(n=>Poe1Live.Protected(n,[])))
                throw new InvalidOperationException("Неполный снимок или неизвестные ячейки");
            c.Input.Tap(27);Status="Из рюкзака убрано · "+count;return true;
        }
        string proof=$"{Id(item)}/{item.X}/{item.Y}/{item.Width}/{item.Height}";
        if(prepared!=proof){prepared=proof;Status="Подтверждаю ячейку";return false;}
        prepared=null;
        itemPath=item.Item!.Path;
        destinationBefore=Destination();
        pending=Id(item);
        Status="Ожидание переноса · "+item.Item!.Name;
        c.Input.Click(item.X+item.Width/2,item.Y+item.Height/2,true);
        next=c.Now+350;
        return false;
    }
}
