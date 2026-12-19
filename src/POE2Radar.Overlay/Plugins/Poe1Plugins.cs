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

    public void Draw(Poe1PluginOptions options, Action<Poe1Live.ScreenLabel,string,int> outline)
    {
        foreach (var module in modules)
            if (module.Enabled(options))
                foreach (var label in Labels) module.Draw(label, options, outline);
    }
}
