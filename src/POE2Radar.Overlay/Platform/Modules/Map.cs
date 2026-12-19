using System.Numerics;

using POE2Radar.Overlay.Plugins;
namespace POE2Radar.Overlay.Platform.Modules;

internal sealed class Map : IJob
{
    public string Status {get;private set;}="Map";
    readonly Dictionary<long,long> cooldown=[];
    readonly Approach approach=new();
    long approachStart,noAim;
    long pause,moved,aimSince,waiting;
    long? target,clicked;
    int retries;
    long clickedAt;
    Vector2 lastAim;
    Vector2 origin;
    int attempts;
    public bool Step(Context c)
    {
        if(c.Panels.Nodes.Any(n=>n.Kind=="panel" && n.Panel!="Skills" && n.IsVisible==true))
            throw new InvalidOperationException("Открыта панель игры");
        if(c.Now<pause) return false;
        var candidates=c.Labels.Where(l=>l.Loot && l.Entity!=0 && l.Width>0 && l.Height>0 &&
            l.X>=0 && l.Y>=0 && l.X+l.Width<=c.Panels.Width && l.Y+l.Height<=c.Panels.Height).ToArray();
        if(clicked is long id)
        {
            if(candidates.Any(l=>l.Entity==id))
            {
                if(c.Now-clickedAt<1800) return false;
                if(++retries>=3)
                {
                    cooldown[id]=c.Now+30000;
                    clicked=null;target=null;retries=0;
                    Status="Map · после трёх кликов подпись осталась";
                    return false;
                }
            }
            else {target=null;retries=0;}
            clicked=null;
        }
        var choice=candidates.Where(l=>!cooldown.TryGetValue(l.Entity,out var until)||until<=c.Now)
            .Select(l=>(Label:l,Grid:c.Game.Objects.FirstOrDefault(d=>d.MatchesEntity(l.Entity))?.Grid))
            .Where(t=>t.Grid.HasValue)
            .OrderByDescending(t=>t.Label.Entity==target)
            .ThenBy(t=>Vector2.DistanceSquared(c.Game.Grid,t.Grid.GetValueOrDefault())).FirstOrDefault();
        if(choice.Label is {} loot && choice.Grid is {} position)
        {
            moved=waiting=noAim=0;
            var point=new Vector2(loot.X+loot.Width/2,loot.Y+loot.Height/2);
            if(target!=loot.Entity){target=loot.Entity;retries=0;aimSince=0;approachStart=c.Now;}
            if(c.Now-approachStart>8000)
            {
                c.Input.Key(81,false);
                cooldown[loot.Entity]=c.Now+30000;target=null;
                Status="Map · пропуск недоступного лута";
                return false;
            }
            if(!approach.InRange(c,position,true))
            {
                aimSince=0;
                Status="Map · подход · "+loot.Path;
                return false;
            }
            if(aimSince==0){aimSince=c.Now;lastAim=point;}
            if(c.Now-aimSince>1800)
            {
                cooldown[loot.Entity]=c.Now+15000;target=null;
                Status="Map · наведение не подтверждено · "+loot.Path;
            }
            else if(c.Now-aimSince>=100 && Vector2.DistanceSquared(point,lastAim)<=9 && c.Hover(loot))
            {
                c.Input.Click(point.X,point.Y);
                aimSince=0;clicked=loot.Entity;clickedAt=c.Now;pause=c.Now+450;
                Status=$"Map · клик {retries+1} · {loot.Path}";
            }
            else
            {
                lastAim=point;
                c.Input.Move(point.X,point.Y);
                Status="Map · наведение · "+loot.Path;
            }
            return false;
        }
        target=null;
        var state=c.Game.Exploration?.Status;
        Status="Map · "+state;
        if(state!="ready")
        {
            c.Input.Key(81,false);moved=0;
            if(waiting==0) waiting=c.Now;
            if(c.Now-waiting>15000) throw new InvalidOperationException("Нет маршрута · "+state);
            return state is "complete" or "error";
        }
        waiting=0;
        if(moved==0 || Vector2.Distance(origin,c.Game.Grid)>6)
        {
            if(moved!=0) attempts=0;
            moved=c.Now;origin=c.Game.Grid;
        }
        var aim=Poe1ExploreInput.Aim(c.Game,c.Settings.LookAhead);
        if(aim==null)
        {
            c.Input.Key(81,false);
            Status="Map · возврат на маршрут";
            if(noAim==0) noAim=c.Now;
            if(c.Now-noAim<1800) return false;
        }
        else if(c.Now-moved<=3000)
        {
            noAim=0;
            Approach.Steer(c,aim.Value);
            return false;
        }
        c.Input.Key(81,false);
        if(++attempts>3) throw new InvalidOperationException("Map · нет продвижения");
        c.Recover();
        pause=c.Now+450;
        moved=noAim=0;
        return false;
    }
}
