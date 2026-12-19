using System.Numerics;
using POE2Radar.Core.Pathfinding;
using POE2Radar.Overlay.Plugins;
namespace POE2Radar.Overlay.Platform.Modules;

internal sealed class Map : IJob
{
    public string Status {get;private set;}="Map";
    readonly Dictionary<long,long> cooldown=[];
    long pause,moved,aimSince,waiting;
    long? target;
    Vector2 origin;
    int attempts;
    public bool Step(Context c)
    {
        if(c.Panels.Nodes.Any(n=>n.Kind=="panel" && n.Panel!="Skills" && n.IsVisible==true))
            throw new InvalidOperationException("Открыта панель игры");
        if(c.Now<pause) return false;
        var center=new Vector2(c.Panels.Width/2f,c.Panels.Height/2f);
        var loot=c.Labels.Where(l=>l.Loot && l.Entity!=0 && cooldown.GetValueOrDefault(l.Entity)<=c.Now &&
            l.X>=0 && l.Y>=0 && l.X+l.Width<c.Panels.Width && l.Y+l.Height<c.Panels.Height)
            .OrderByDescending(l=>l.Entity==target).ThenBy(l=>Vector2.DistanceSquared(center,new(l.X,l.Y))).FirstOrDefault();
        if(loot!=null)
        {
            c.Input.Key(81,false);moved=0;
            Status="Map · "+loot.Path;
            if(target!=loot.Entity){target=loot.Entity;aimSince=c.Now;}
            float x=loot.X+loot.Width/2,y=loot.Y+loot.Height/2;
            if(c.Hover(loot))
            {
                c.Input.Click(x,y);pause=c.Now+850;
                cooldown[loot.Entity]=c.Now+15000;target=null;
            }
            else if(c.Now-aimSince>700){cooldown[loot.Entity]=c.Now+10000;target=null;}
            else c.Input.Move(x,y);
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
        if(c.Now-moved>2300 || Poe1ExploreInput.Aim(c.Game,c.Settings.LookAhead) is not {} aim)
        {
            c.Input.Key(81,false);
            if(++attempts>2) throw new InvalidOperationException("Map · нет продвижения");
            c.Recover();pause=c.Now+250;moved=0;return false;
        }
        var matrix=MapProjection.PanelTransform(Vector2.Zero,Vector2.Zero,c.Settings.MoveScale*c.Panels.Height/1080f);
        var d=Vector2.TransformNormal(aim,matrix);
        var p=center+d/Math.Max(1,Math.Max(Math.Abs(d.X)/(center.X*.8f),Math.Abs(d.Y)/(center.Y*.64f)));
        c.Input.Move(p.X,p.Y);c.Input.Key(81,true);
        return false;
    }
}
