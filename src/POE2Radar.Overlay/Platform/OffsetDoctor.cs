using System.Text.Json;
using POE2Radar.Core.Game;
namespace POE2Radar.Overlay.Platform;

internal static class OffsetDoctor
{
    static readonly string Root=Path.GetFullPath("tools/OffsetDoctor");
    static string Profile(string build)=>Path.Combine(Root,"profiles",build+".bin");
    public static void Load(Poe1Live reader,string build)
    {
        if(!File.Exists(Profile(build))) return;
        try
        {
            using var stream=new BinaryReader(File.OpenRead(Profile(build)));
            if(stream.ReadInt32()==1) reader.Preferred=new(stream.ReadInt32(),stream.ReadInt32(),stream.ReadInt32());
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Console.WriteLine("Profile: "+ex.Message); }
    }

    public static void Failure(string reason)
    {
        var dir=Directory.CreateDirectory(Path.Combine(Root,"log"));
        File.WriteAllText(Path.Combine(dir.FullName,$"failure-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json"),
            JsonSerializer.Serialize(new { installed=false, error=reason, instruction="Запустите один Steam-клиент, войдите в локацию и проверьте доступ к процессу." }));
    }

    public static int Run(Poe1Live reader,string build,int width,int height)
    {
        var folder=Directory.CreateDirectory(Path.Combine(Root,"log"));
        string file=Path.Combine(folder.FullName,$"offsets-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json");
        var checks=new List<object>();
        bool installed=false;
        string? error=null;
        var before=reader.Preferred;
        int samples=0;
        try
        {
            var until=Environment.TickCount64+15000;
            Poe1Live.Frame? frame=null;
            Poe1Live.AreaOffsets previous=default;
            string? previousZone=null;
            Poe1Live? last=null;
            while(Environment.TickCount64<until && samples<3)
            {
                // Independent discovery, including a new tree and terrain walk each time.
                var probe=reader.NewProbe();
                last=probe;
                frame=probe.Sample(Environment.TickCount64);
                if(frame is { Map:not null, TreeOffset:>0, GridOffset:>0 } && frame.Objects.Count>0)
                {
                    string zone=$"{frame.Code}/{frame.InstanceId}/{frame.AreaHash}/{frame.Map.Width}/{frame.Map.Height}";
                    samples=previous==probe.Detected && previousZone==zone ? samples+1 : 1;
                    previous=probe.Detected;
                    previousZone=zone;
                }
                else samples=0;
                checks.Add(new { attempt=checks.Count+1,probe.Status,probe.Diagnostics,probe.Detected,
                    area=frame?.Code,objects=frame?.Objects.Count,frame?.InstanceId,frame?.AreaHash,
                    x=frame?.Grid.X,y=frame?.Grid.Y, consecutive=samples });
                if(samples<3) Thread.Sleep(450);
            }
            void Field(string name,int offset,bool ok,string help) =>
                checks.Add(new {name,offset=$"0x{offset:X}",status=ok?"observed":"unresolved",instruction=ok?"":help});
            const string enter="Войдите в открытую область, стойте на месте. Если повтор не помог, проверьте цепочку State → Area в DevTree.";
            Field("Module.Game",Poe1Live.Slot,frame!=null,enter);
            Field("Area.Player",Poe1Offsets.Character,frame!=null,enter);
            Field("Area.Entities",previous.Tree,samples>=3,enter);
            Field("Area.Dimensions",previous.Dimensions,samples>=3,enter);
            Field("Area.Grid",previous.Grid,samples>=3,enter);
            checks.Add(new {name="Identity",status=frame?.InstanceId!=null?"observed":"unresolved",
                instruction="При отсутствии ID сравните два Deep в разных экземплярах одной зоны."});
            Field("Game.Current",Poe1Offsets.Current,frame!=null,enter);
            Field("State.Area",Poe1Offsets.Area,frame!=null,enter);
            Field("Area.Info",Poe1Offsets.Info,frame!=null,enter);
            Field("Player.Component0.World",0x2B8,frame!=null,enter);
            Field("Player.Component10.World",0x120,frame!=null,enter);
            if(last!=null && frame!=null && width>0 && height>0)
            {
                var ui=last.ReadPanels(width,height,0,false);
                var labels=last.ReadLabels(Environment.TickCount64,width,height);
                checks.Add(new {name="UI",ui.Status,ui.FlagOffset,ui.FlagCandidates,ui.Failed,ui.Limited,
                    ui.PlayerStatus,skills=ui.Skills.Length,buffs=ui.Buffs.Length,labels=labels.Length,last.LabelStatus});
                Field("State.InGameUi",Poe1Offsets.Ui.InGameUi,ui.Nodes.Length>0,"Сверьте корень интерфейса через FullDump.");
                Field("Ui.Ground",Poe1Offsets.Ui.Ground,labels.Length>0,"Покажите надписи у предмета, повторите проверку.");
                foreach(var (name,offset) in new (string,int)[]{
                    ("Inventory",Poe1Offsets.Ui.Inventory),("Stash",Poe1Offsets.Ui.Stash),
                    ("Guild Stash",Poe1Offsets.Ui.GuildStash),("Skills",Poe1Offsets.Ui.SkillBar),
                    ("NPC",Poe1Offsets.Ui.NpcDialog),("Rewards",Poe1Offsets.Ui.Rewards),
                    ("League",Poe1Offsets.Ui.League),("Waypoint",Poe1Offsets.Ui.World)})
                {
                    var root=ui.Nodes.FirstOrDefault(n=>n.Kind=="panel" && n.Panel==name);
                    checks.Add(new {name,offset=$"0x{offset:X}",status=root==null?"unresolved":root.IsVisible==true?"visible":"notConfirmed",
                        items=ui.Nodes.Count(n=>n.Panel==name && n.Item!=null),
                        instruction=root?.IsVisible==true?"":"Откройте "+name+" и повторите. При расхождении сохраните VisibleDump."});
                }
            }
            else checks.Add(new {name="UI",status="unavailable",instruction="Восстановите окно игры и войдите в зону."});
            checks.Add(new {name="Mods / skill fields / item internals",status="notChecked",
                instruction="Сравните FullDump и /panels с предметами в открытом рюкзаке. У автоматической проверки этих полей пока нет эталона."});
            if(samples==3)
            {
                string target=Profile(build);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string tmp=target+"."+Guid.NewGuid()+".tmp";
                using(var writer=new BinaryWriter(File.Create(tmp)))
                {
                    writer.Write(1); writer.Write(previous.Tree); writer.Write(previous.Dimensions); writer.Write(previous.Grid);
                }
                if(File.Exists(target)) File.Replace(tmp,target,target+".bak");
                else File.Move(tmp,target);
                installed=true;
            }
        }
        catch(Exception ex) { error=ex.ToString(); }
        File.WriteAllText(file,JsonSerializer.Serialize(new {build,before,installed,error,checks},new JsonSerializerOptions {WriteIndented=true}));
        Console.WriteLine($"Профиль карты обновлён: {installed} | {file}");
        foreach(var check in checks)
        {
            var row=JsonSerializer.SerializeToElement(check);
            if(row.TryGetProperty("instruction",out var message) && !string.IsNullOrEmpty(message.GetString()))
                Console.WriteLine($"{row.GetProperty("name")} · {message.GetString()}");
        }
        if(!installed) Console.WriteLine(error??"Войдите в локацию и повторите проверку. См. instruction в отчёте.");
        return installed?0:1;
    }
}
