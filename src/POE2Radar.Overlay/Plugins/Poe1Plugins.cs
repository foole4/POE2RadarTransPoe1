using POE2Radar.Core.Game;
using POE2Radar.Overlay.Web;

namespace POE2Radar.Overlay.Plugins;

internal interface IPoe1Plugin
{
    string Id { get; }
    bool Enabled(Poe1PluginOptions options);
    void Draw(Poe1Live.ScreenLabel label, Poe1PluginOptions options, Action<Poe1Live.ScreenLabel,string,int> outline);
}

internal sealed class LabelPlugin(string id, bool loot) : IPoe1Plugin
{
    public string Id => id;
    Poe1Style Style(Poe1PluginOptions options) => loot ? options.Loot : options.Signs;
    public bool Enabled(Poe1PluginOptions options) => Style(options).Visible;
    public void Draw(Poe1Live.ScreenLabel label, Poe1PluginOptions options, Action<Poe1Live.ScreenLabel,string,int> outline)
    {
        if (label.Loot != loot) return;
        var style = Style(options);
        outline(label, style.Color, style.Size);
    }
}

internal sealed class Poe1Plugins
{
    readonly IPoe1Plugin[] modules = [new LabelPlugin("signs",false),new LabelPlugin("loot",true)];
    public Poe1Live.ScreenLabel[] Labels { get; private set; } = [];
    public Poe1Live.ScreenLabel[] OffscreenLabels { get; private set; } = [];
    public long FrameStart { get; private set; }
    uint? generation;
    string previousStatus = "";
    public string Status { get; private set; } = "";
    public void Update(Poe1Live live, long now, uint? zone, bool active, int width, int height, Poe1PluginOptions options, int left, int top)
    {
        FrameStart = 0;
        if (generation != zone || zone == null || !modules.Any(m => m.Enabled(options)))
        {
            generation = zone;
            Labels = [];
            OffscreenLabels = [];
            previousStatus = "";
        }
        if (!modules.Any(m => m.Enabled(options))) { Status = "Рамки отключены"; return; }
        if (!active)
        {
            Status = previousStatus.Length == 0 ? "Ожидание активного окна игры" : "Последний снимок · " + previousStatus;
            return;
        }
        FrameStart = System.Diagnostics.Stopwatch.GetTimestamp();
        Labels = live.ReadLabels(now, width, height, Native.OverlayNative.GetCursorPos(out var mouse)
            ? new System.Numerics.Vector2(mouse.X-left,mouse.Y-top) : null);
        OffscreenLabels = live.OffscreenLabels;
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(FrameStart).TotalMilliseconds;
        Status = previousStatus = $"{live.LabelStatus} · чтение подписей {ms:F2} мс";
    }

    public Poe1Live.PanelSnapshot? Panels { get; private set; }
    uint? panelZone;
    Poe1PanelOptions? lastOptions;
    long nextPanels;
    public void UpdatePanels(Poe1Live live,long now,uint? zone,bool active,int width,int height,Poe1PanelOptions options)
    {
        if (!options.Enabled || zone==null || panelZone!=zone || active && lastOptions!=options ||
            active && Panels is { } previous && (previous.Width!=width || previous.Height!=height))
        {
            Panels=null;
            nextPanels=0;
            panelZone=zone;
            lastOptions=options;
        }
        if (!active) { nextPanels=0; return; }
        if (!options.Enabled || zone==null || now<nextPanels) return;
        var frame=live.ReadPanels(width,height,options.Flags,options.Absolute);
        Panels=ProjectAtlas(frame,options);
        nextPanels=Environment.TickCount64+options.Interval;
    }

    static Poe1Live.PanelSnapshot ProjectAtlas(Poe1Live.PanelSnapshot frame,Poe1PanelOptions options)
    {
        var atlas=frame.Nodes.FirstOrDefault(n=>n.Panel=="Atlas" && n.Path=="0" && n.IsVisible==true);
        if (atlas==null) return frame;
        var nodes=frame.Nodes;
        int found=0,inside=0;
        float zoom=options.AtlasZoom/100f;
        for (int i=0;i<nodes.Length;i++)
        {
            var n=nodes[i];
            if (n.Panel!="Atlas" || n.Kind!="map" || n.IsVisible!=true) continue;
            if (n.Path.LastIndexOf('/')!=1 || Math.Abs(n.Width-n.Height)>1 ||
                n.Width<frame.Height*.022f || n.Width>frame.Height*.055f)
            {
                nodes[i]=n with { Kind="node" };
                continue;
            }
            found++;
            var projected=n with {
                X=frame.Width/2f+(n.X-atlas.X-atlas.Width/2)*zoom,
                Y=n.Y*zoom, Width=n.Width*zoom, Height=n.Height*zoom
            };
            nodes[i]=projected;
            if (projected.X>=0 && projected.Y>=0 && projected.X+projected.Width<=frame.Width+1 &&
                projected.Y+projected.Height<=frame.Height+1) inside++;
        }
        string status=!options.AtlasNodes || options.Muted.Contains("Atlas") ? "рамки выключены" : "рамки включены";
        return frame with { Status=frame.Status+$" · Atlas {inside}/{found} на экране · {status}" };
    }

    public void DrawPanels(Poe1PanelOptions options,Action<Poe1Live.PanelNode,Poe1Style> outline)
    {
        if (!options.Enabled || Panels is not { } view) return;
        int drawn=0;

        var boxes=new HashSet<(int,int,int,int)>();
        foreach (var node in view.Nodes.OrderByDescending(n=>n.Panel=="Atlas" && n.Kind=="map").ThenByDescending(n=>n.Item!=null))
        {
            bool atlasNode=node.Panel=="Atlas" && node.Kind=="map";
            if (options.Muted.Contains(node.Panel) || node.IsVisible!=true || node.Width<3 || node.Height<3 ||
                node.X<0 || node.Y<0 || node.X+node.Width>view.Width+1 || node.Y+node.Height>view.Height+1 ||
                !options.Styles.TryGetValue(node.Kind,out var style) || (atlasNode ? !options.AtlasNodes : !style.Visible)) continue;
            if (!boxes.Add(((int)Math.Round(node.X),(int)Math.Round(node.Y),
                (int)Math.Round(node.Width),(int)Math.Round(node.Height)))) continue;
            outline(node,style);
            if (++drawn==1200) break;
        }
    }

    public void Draw(Poe1PluginOptions options, Action<Poe1Live.ScreenLabel,string,int> outline)
    {
        foreach (var module in modules)
            if (module.Enabled(options))
                foreach (var label in Labels) module.Draw(label, options, outline);
    }
}
