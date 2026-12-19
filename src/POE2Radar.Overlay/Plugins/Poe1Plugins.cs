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
        if (!options.Enabled || zone==null || panelZone!=zone || lastOptions!=options ||
            active && Panels is { } previous && (previous.Width!=width || previous.Height!=height))
        {
            Panels=null;
            nextPanels=0;
            panelZone=zone;
            lastOptions=options;
        }
        if (!active) { nextPanels=0; return; }
        if (!options.Enabled || zone==null || now<nextPanels) return;
        Panels=live.ReadPanels(width,height,options.Flags,options.Absolute);
        nextPanels=Environment.TickCount64+options.Interval;
    }

    public void DrawPanels(Poe1PanelOptions options,Action<Poe1Live.PanelNode,Poe1Style> outline)
    {
        if (!options.Enabled || Panels is not { } view) return;
        int drawn=0;
        var atlas=view.Nodes.FirstOrDefault(n=>n.Panel=="Atlas" && n.Path=="0");
        var boxes=new HashSet<(int,int,int,int)>();
        foreach (var source in view.Nodes.OrderByDescending(n=>n.Item!=null))
        {
            var node=source;
            if (source.Panel=="Atlas" && source.Kind=="map")
            {
                // Canvas coordinates use an independent zoom, centred horizontally.
                if (atlas==null || source.Path.LastIndexOf('/')!=1 || source.Width<view.Height*.022f ||
                    source.Width>view.Height*.055f || Math.Abs(source.Width-source.Height)>1) continue;
                float zoom=options.AtlasZoom/100f;
                node=source with {
                    X=view.Width/2f+(source.X-atlas.X-atlas.Width/2)*zoom,
                    Y=source.Y*zoom, Width=source.Width*zoom, Height=source.Height*zoom
                };
            }
            if (options.Muted.Contains(node.Panel) || node.IsVisible!=true || node.Width<3 || node.Height<3 ||
                node.X<0 || node.Y<0 || node.X+node.Width>view.Width+1 || node.Y+node.Height>view.Height+1 ||
                !options.Styles.TryGetValue(node.Kind,out var style) || !style.Visible) continue;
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
