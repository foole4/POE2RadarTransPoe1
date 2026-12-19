using PlatformInput = global::POE2Radar.Core.Platform.Input;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Web;
using POE2Radar.Core.Pathfinding;

namespace POE2Radar.Overlay.Platform;

public sealed record PlatformOptions
{
    public bool Inventory {get;init;}
    public bool Map {get;init;}
    public string Stash {get;init;}="Stash";
    public string Folder {get;init;}="";
    public string Tab {get;init;}="";
    public int[] Locked {get;init;}=[];
    public bool Valid()=>Stash is ("Stash" or "Guild Stash") && Folder is {Length:<=64} && Tab is {Length:<=64}
        && (!Inventory || !string.IsNullOrWhiteSpace(Tab)) && Locked is {Length:<=60} && Locked.All(i=>i>=0&&i<60);
}

internal sealed record Context(Poe1Live.Frame Game,Poe1Live.PanelSnapshot Panels,Poe1Live.ScreenLabel[] Labels,
    Func<Poe1Live.ScreenLabel,bool> Hover,Action Recover,PlatformInput Input,Poe1Settings Settings,long Now);
internal interface IJob
{
    string Status {get;}
    bool Step(Context context); // true when finished
}

internal sealed class Runtime : IDisposable
{
    readonly Queue<(int Key,IJob Job)> queue=new();
    public bool Busy => queue.Count != 0;
    readonly PlatformInput input=new();
    readonly HashSet<int> pressed=[];
    uint zone;
    PlatformOptions? options;
    long started;
    public string Status {get;private set;}="Ожидание";
    sealed record Binding(int Key,Func<PlatformOptions,bool> Enabled,Func<PlatformOptions,IJob> Create);
    static readonly Binding[] Bindings=[
        new(0x74,p=>p.Inventory,p=>new Plugins.InventoryHelper(p)),
        new(0x78,p=>p.Map,_=>new Modules.Map())
    ];
    void Stop(string message)
    {
        input.Reset(); queue.Clear(); Status=message;
    }
    public void Tick(nint hwnd,bool active,Poe1Live.Frame? frame,Poe1Live.PanelSnapshot? panels,
        Poe1Live.ScreenLabel[] labels,Poe1Live live,Poe1Exploration explorer,Poe1Settings settings,
        int x,int y,int width,int height,long now)
    {
        lock(input)
        try
        {
            var config=settings.Platform;
            bool Edge(int key)
            {
                if(PlatformInput.Down(key)) return pressed.Add(key);
                pressed.Remove(key);return false;
            }
            var requests=Bindings.Where(b=>Edge(b.Key)).ToArray();
            if(!active || frame==null || PlatformInput.Down(27) || input.Aborted ||
               queue.Count>0 && (zone!=frame.Generation || config!=options) ||
               PlatformInput.Down(1)||PlatformInput.Down(2)||PlatformInput.Down(18)||PlatformInput.Down(13)||PlatformInput.Down(16)||PlatformInput.Down(17))
            {
                if(queue.Count>0||input.Aborted) Stop("Стоп · ввод, смена зоны, настроек или фокуса");
                return;
            }
            if(queue.Any(j=>requests.Any(b=>b.Key==j.Key))){Stop("Отменено");return;}
            if(queue.Count==0){zone=frame.Generation;options=config;started=now;}
            foreach(var binding in requests)
            {
                if(binding.Enabled(config)) queue.Enqueue((binding.Key,binding.Create(config)));
                else Status="Сначала разрешите сценарий в настройках";
            }
            if(!queue.TryPeek(out var current)) return;
            if(panels==null || panels.FlagOffset==null || panels.Nodes.Length==0 || (DateTimeOffset.UtcNow-panels.Time).TotalMilliseconds>850)
            {
                input.Release();Status="Ожидание панелей";
                if(now-started>3000) Stop("Нет свежих данных панелей");
                return;
            }
            started=now;
            input.Begin(hwnd,x,y,width,height,now);
            bool done=current.Job.Step(new(frame,panels,labels,live.IsCurrentHover,explorer.Recover,input,settings,now));
            Status=current.Job.Status+(queue.Count>1?" · в очереди "+(queue.Count-1):"");
            if(done){input.Release();queue.Dequeue();started=now;}
        }
        catch(Exception e){Stop(e.Message);}
    }
    public void Dispose()=>input.Dispose();
}
