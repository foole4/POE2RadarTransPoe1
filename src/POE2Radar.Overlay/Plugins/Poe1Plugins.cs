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

internal sealed class Poe1Plugins : IDisposable
{
    Poe1LabelFeed.Channel? feed;
    long retry;
    public long FrameStart { get; private set; }
    public long Hover { get; private set; }
    public void Dispose() { feed?.Dispose(); feed = null; }

    string ReadFeed(Poe1Live live, int width, int height)
    {
        Labels = [];
        Hover = FrameStart = 0;
        const string waiting = "Нет потока ExileApi · включите Live labels to PoE1 Radar в DevTree";
        try
        {
            var state = live.LabelState;
            if (feed != null && feed.State != state) Dispose();
            if (state == 0 || Environment.TickCount64 < retry) return waiting;
            feed ??= new Poe1LabelFeed.Channel(state,false);
            var f = feed.Latest();
            if (f == null) return waiting;
            var age = System.Diagnostics.Stopwatch.GetElapsedTime(f.Started).TotalMilliseconds;
            if (age is < 0 or > 150 || f.Completed < f.Started || f.Completed > System.Diagnostics.Stopwatch.GetTimestamp())
                return "ExileApi · устаревший кадр, ввод остановлен";
            if (width != f.Width || height != f.Height)
                return $"Размер окна не совпадает · радар {width}×{height}, ExileApi {f.Width}×{f.Height}";
            var labels = new List<Poe1Live.ScreenLabel>();
            foreach (var e in f.Entries.Take(1024))
            {
                if (e.Element == 0 || !live.IsLabelOwner(e.Entity,e.Path) ||
                    !(e.X >= 0 && e.Y >= 0 && e.Width > 1 && e.Height > 1 &&
                      e.X+e.Width <= width && e.Y+e.Height <= height)) continue;
                labels.Add(new(e.Path,e.Path.Equals("Metadata/MiscellaneousObjects/WorldItem",StringComparison.OrdinalIgnoreCase),
                    e.X,e.Y,e.Width,e.Height) { Entity=e.Entity,Element=e.Element,Text=e.Text,Source="ExileApi" });
            }
            Labels = labels.ToArray();
            FrameStart = f.Started;
            Hover = f.Hover;
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(f.Started,f.Completed).TotalMilliseconds;
            return $"ExileApi · {Labels.Length}/{f.Entries.Length} рамок · {f.Frequency:F0} Гц · сбор {ms:F2} мс · возраст {age:F1} мс";
        }
        catch (Exception e)
        {
            Dispose();
            retry = Environment.TickCount64 + 500;
            return e is FileNotFoundException ? waiting : "ExileApi · " + e.Message;
        }
    }

    readonly IPoe1Plugin[] modules = [new LabelPlugin("signs",false),new LabelPlugin("loot",true)];
    public Poe1Live.ScreenLabel[] Labels { get; private set; } = [];
    uint? generation;
    string previousStatus = "";
    public string Status { get; private set; } = "";
    public void Update(Poe1Live live, long now, uint? zone, bool active, int width, int height, Poe1PluginOptions options)
    {
        if (!options.ExileApi && feed != null) Dispose();
        FrameStart = Hover = 0;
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
        if (options.ExileApi)
        {
            Status = previousStatus = ReadFeed(live,width,height);
            return;
        }
        Labels = live.ReadLabels(now, width, height);
        Status = previousStatus = live.LabelStatus;
    }

    public void Draw(Poe1PluginOptions options, Action<Poe1Live.ScreenLabel,string,int> outline)
    {
        foreach (var module in modules)
            if (module.Enabled(options))
                foreach (var label in Labels) module.Draw(label, options, outline);
    }
}
