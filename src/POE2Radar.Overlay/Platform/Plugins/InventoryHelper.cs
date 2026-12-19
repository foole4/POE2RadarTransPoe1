using Vector2 = System.Numerics.Vector2;
using POE2Radar.Core.Game;
namespace POE2Radar.Overlay.Platform.Plugins;

internal sealed class InventoryHelper(PlatformOptions config) : IJob
{
    public string Status {get;private set;}="InventoryHelper";
    long since,next;
    int count;
    string? prepared;
    readonly Approach approach=new();
    int missing;
    bool opened,requested;
    string? pressed,pending;
    DateTimeOffset stamp;
    public bool Step(Context c)
    {
        if(since==0) since=c.Now;
        if(c.Now-since>(opened || requested?6500:25000)) throw new InvalidOperationException("Таймаут · "+Status);
        if(c.Now<next) return false;

        var visible=c.Panels.Nodes.Where(n=>n.IsVisible==true).ToArray();
        if(visible.Any(n=>n.Kind=="panel" && n.Panel!=config.Stash && n.Panel is not ("Inventory" or "Skills")))
            throw new InvalidOperationException("Закройте другие окна");
        if(!visible.Any(n=>n.Kind=="panel" && n.Panel==config.Stash))
        {
            if(opened) throw new InvalidOperationException("Сундук закрыт");
            Status="Ожидание "+config.Stash;
            if(requested) return false;
            var suffix=config.Stash=="Stash"?"/Stash":"/GuildStash";
            bool Match(string path)=>path.EndsWith(suffix,StringComparison.OrdinalIgnoreCase);
            var label=c.Labels.FirstOrDefault(l=>!l.Loot && (Match(l.Path) ||
                string.Equals(l.Text?.Trim(),config.Stash,StringComparison.OrdinalIgnoreCase)));
            var stash=c.Game.Objects.Where(d=>d.Grid.HasValue &&
                    (label!=null?d.MatchesEntity(label.Entity):Match(d.Path)))
                .OrderBy(d=>Vector2.DistanceSquared(c.Game.Grid,d.Grid.GetValueOrDefault())).FirstOrDefault();
            if(stash?.Grid is not {} pos)
            {
                c.Input.Key(81,false);
                Status="Нет координат · "+config.Stash;
                return false;
            }
            Status="Подход · "+config.Stash;
            if(!approach.InRange(c,pos,label!=null) || label==null) return false;
            float x=label.X+label.Width/2,y=label.Y+label.Height/2;
            if(!c.Hover(label)) c.Input.Move(x,y);
            else { c.Input.Click(x,y);requested=true;since=c.Now; }
            return false;
        }
        c.Input.Key(81,false);
        if(!opened){opened=true;since=c.Now;}
        if(stamp==c.Panels.Time) return false;
        stamp=c.Panels.Time;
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
        if(!c.Panels.BackpackRead)
        { missing=0;prepared=null;Status="Ожидание полного снимка рюкзака";return false; }
        var items=visible.Where(n=>n.Panel=="Inventory" && n.Slot=="Рюкзак" && n.Item!=null).ToArray();
        static string Id(Poe1Live.PanelNode item)=>$"{item.Column}/{item.Row}/{item.Item?.Path}";
        if(pending!=null)
        {
            if(items.Any(n=>Id(n)==pending)){missing=0;return false;}
            if(++missing<2) return false;
            missing=0;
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
        if(prepared!=proof){prepared=proof;c.Input.Move(item.X+item.Width/2,item.Y+item.Height/2);next=c.Now+120;Status=$"Вкладка {config.Tab} открыта · предметов в рюкзаке {items.Length} · наведение {item.Column},{item.Row}";return false;}
        prepared=null;
        pending=Id(item);
        Status="Ожидание переноса · "+item.Item!.Name;
        c.Input.Click(item.X+item.Width/2,item.Y+item.Height/2,true);
        next=c.Now+350;
        return false;
    }
}
