using System.Numerics;
using POE2Radar.Core.Pathfinding;
using POE2Radar.Overlay.Plugins;

namespace POE2Radar.Overlay.Platform;

internal sealed class Approach
{
    Poe1Goals.Connector? connector;
    PathCell goal;

    public static void Steer(Context c,Vector2 aim)
    {
        var center=new Vector2(c.Panels.Width/2f,c.Panels.Height/2f);
        var matrix=MapProjection.PanelTransform(Vector2.Zero,Vector2.Zero,c.Settings.MoveScale*c.Panels.Height/1080f);
        var d=Vector2.TransformNormal(aim,matrix);
        var p=center+d/Math.Max(1,Math.Max(Math.Abs(d.X)/(center.X*.8f),Math.Abs(d.Y)/(center.Y*.64f)));
        c.Input.Move(p.X,p.Y);
        c.Input.Key(81,true);
    }

    public bool InRange(Context c,Vector2 position,bool labelled)
    {
        var distance=Vector2.Distance(c.Game.Grid,position);
        if(distance<=(labelled?c.Settings.LookAhead:3))
        {
            c.Input.Key(81,false);
            connector=null;
            return labelled;
        }
        if(c.Game.Map is {} map && position.X>=0 && position.Y>=0 && position.X<map.Width && position.Y<map.Height)
        {
            var cell=new PathCell((int)position.X,(int)position.Y);
            if(connector==null || goal!=cell)
            {
                goal=cell;
                connector=new(map,cell,c.Settings.WallClearance);
            }
            var player=new PathCell((int)c.Game.Grid.X,(int)c.Game.Grid.Y);
            if(connector.Trace(player,out var path)=="ready" &&
               Poe1ExploreInput.Aim(c.Game,c.Settings.LookAhead,path) is {} aim)
            {
                Steer(c,aim);
                return false;
            }
        }
        c.Input.Key(81,false);
        return false;
    }
}
