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
#if POE1_OCR
    readonly Poe1TextReader reader = new();
#endif
    uint? generation;
    string previousStatus = "";
    public string Status { get; private set; } = "";
    public void Update(Poe1Live live, long now, Poe1Live.Frame? frame, nint hwnd, bool active, int width, int height, Poe1PluginOptions options)
    {
        var zone = frame?.Generation;
#if POE1_OCR
        if (!options.Ocr || !active || !modules.Any(m=>m.Enabled(options))) reader.Reset();
#endif
        if (generation != zone || zone == null || !modules.Any(m => m.Enabled(options)))
        {
            generation = zone;
            Labels = [];
            previousStatus = "";
        }
        if (!modules.Any(m => m.Enabled(options))) { Status = "Рамки отключены"; return; }
        if (!active)
        {
            Status = previousStatus.Length == 0 ? "Ожидание активного окна игры" : "Последний снимок · " + previousStatus;
            return;
        }
        Labels = live.ReadLabels(now, width, height);
        var detail = live.LabelStatus;
        if (options.Ocr && frame != null)
        {
#if POE1_OCR
            var optical = reader.Update(hwnd, frame, width, height);
            // Prefer native rectangles. Never click a second copy of the same group.
            bool haveLoot = Labels.Any(l=>l.Loot), haveSigns = Labels.Any(l=>!l.Loot);
            Labels = [..Labels, ..optical.Where(l=>l.Loot ? !haveLoot : !haveSigns)];
            detail += " · " + reader.Status;
#else
            detail += " · Сборка без Windows OCR. Запустите run-poe1.bat и проверьте вывод сборки.";
#endif
        }
        Status = previousStatus = detail;
    }

    public void Draw(Poe1PluginOptions options, Action<Poe1Live.ScreenLabel,string,int> outline)
    {
        foreach (var module in modules)
            if (module.Enabled(options))
                foreach (var label in Labels) module.Draw(label, options, outline);
    }
}
