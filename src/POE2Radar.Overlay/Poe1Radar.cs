using System.Diagnostics;
using System.Runtime.InteropServices;
using POE2Radar.Core;
using POE2Radar.Overlay.Native;
using POE2Radar.Overlay.Web;
using POE2Radar.Overlay.Plugins;
using POE2Radar.Core.Game;
using MapProjection = POE2Radar.Core.Pathfinding.MapProjection;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

internal static class Poe1Radar
{
    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")] static extern bool GetClientRect(nint window,out ClientBounds rect);
    [StructLayout(LayoutKind.Sequential)]
    struct ClientBounds { public int Left,Top,Right,Bottom; }

    public static int Run(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("Windows x64 required.");
            return 1;
        }
        Directory.CreateDirectory("tmp");
        string file = Path.GetFullPath($"tmp/poe1-radar-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
        Console.WriteLine($"PoE1 Steam | Experimental radar | Ctrl+C to stop\nLog: {file}");
        using var log = new StreamWriter(file) { AutoFlush = true };
        void Report(string message)
        {
            Console.WriteLine(message);
            log.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");
        }
        try
        {
            int requested = 0, index = Array.IndexOf(args, "--pid");
            if (index >= 0 && (index + 1 >= args.Length || !int.TryParse(args[index + 1], out requested) || requested <= 0))
                throw new ArgumentException("Usage: run-poe1.bat --pid 1234");
            var ids = new List<int>();
            foreach (var candidate in Process.GetProcessesByName("PathOfExileSteam"))
            using (candidate)
            {
                if (requested != 0 && requested != candidate.Id) continue;
                Report($"PID {candidate.Id} [{candidate.MainWindowTitle}]");
                if (candidate.MainWindowTitle.Trim().Equals("Path of Exile", StringComparison.OrdinalIgnoreCase))
                    ids.Add(candidate.Id);
            }
            if (ids.Count != 1)
            {
                if(args.Contains("--doctor")) Platform.OffsetDoctor.Failure($"Matching clients: {ids.Count}");
                Report(ids.Count == 0 ? "Open Path of Exile (Steam) and enter a zone first."
                    : "Multiple clients. Use run-poe1.bat --pid <number>.");
                return 1;
            }

            using var client = Process.GetProcessById(ids[0]);
            using var game = ProcessHandle.AttachToProcess(client.Id, "PathOfExileSteam");
            Report($"PID {client.Id} started {client.StartTime:O} module 0x{game.MainModuleBase:X} size 0x{game.MainModuleSize:X}");
            if (game.MainModuleSize < Poe1Live.Slot + 8) throw new InvalidOperationException("Unsupported Steam build.");
            var live = new Poe1Live(new MemoryReader(game).TryReadBytes, game.MainModuleBase);
            using var runtime=args.Contains("--platform") ? new Platform.Runtime() : null;
            if(runtime!=null)
            {
                using var exe=File.OpenRead(client.MainModule!.FileName);
                string build=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    exe));
                Platform.OffsetDoctor.Load(live,build);
                if(args.Contains("--doctor"))
                {
                    GetClientRect(client.MainWindowHandle,out var bounds);
                    return Platform.OffsetDoctor.Run(live,build,bounds.Right,bounds.Bottom);
                }
            }
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "run-poe1.bat")))
                root = root.Parent;
            string catalogDirectory = root?.FullName ?? Environment.CurrentDirectory;
            Report($"Catalog: {Path.Combine(catalogDirectory, "Poe1Landmarks.json")}");
            using var site = new Poe1Server(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoE1Radar"), catalogDirectory: catalogDirectory);
            site.Start();
            string home=site.Url+(runtime==null?"":"platform");
            Report($"Dashboard: {home} | Tab: map | F8: resync");
            if (!args.Contains("--no-browser"))
            {
                try { Process.Start(new ProcessStartInfo(home) { UseShellExecute = true }); }
                catch (Exception e) { Report(e.Message); }
            }
            using var window = OverlayWindow.Create();
            var plugins = new Poe1Plugins();
            var input = new Poe1LabelInput();
            using var panel = new Panel(window, args.Contains("--top-down"), plugins);
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                long nextReport = 0;
                long sampleWindow = Stopwatch.GetTimestamp();
                int sampleCount = 0;
                double sampleSum = 0, sampleMax = 0;
                string sampleInfo = "", lastInput = "";
                string lastGoals = "", lastMove = "";
                bool visible = false;
                using var explorer = new POE2Radar.Core.Pathfinding.Poe1Exploration(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PoE1Radar","Exploration"));
                panel.Explorer = explorer;
                bool previousF10 = false;
                using var movement = new Poe1ExploreInput();
                IReadOnlyList<POE2Radar.Core.Pathfinding.GoalRule>? previousRules = null;
                POE2Radar.Core.Pathfinding.GoalRule[] localRules = [];
                var goals = new POE2Radar.Core.Pathfinding.Poe1Goals();
                var toggle = new Poe1MapToggle();
                long nextFrame = 0;
                static bool Down(int key) => OverlayNative.GetAsyncKeyState(key) < 0;
                while (!stop.IsCancellationRequested && !client.HasExited && window.PumpMessages())
                {
                    long now = Environment.TickCount64;
                    if (now >= nextFrame) client.Refresh();
                    var hwnd = client.MainWindowHandle;
                    bool active = hwnd != 0 && hwnd == GetForegroundWindow();
                    bool f10 = Down(0x79);
                    if (active && f10 && !previousF10)
                    {
                        panel.ShowFog = !panel.ShowFog;
                        nextFrame = 0;
                    }
                    previousF10 = f10;
                    if (toggle.Update(active, Down(9), Down(0x77), Down(0x12) || Down(0x11) || Down(0x10)))
                        nextFrame = 0;
                    if (now < nextFrame && visible == active) { Thread.Sleep(2); continue; }
                    var prefs=site.Settings;
                    bool fast=runtime!=null
                        ? runtime.Busy || prefs.Platform.Inventory || prefs.Platform.Map
                        : prefs.Plugins.Hotkeys || prefs.ExploreInput;
                    nextFrame = now + (active ? (fast ? 16 : 55) : 400);
                    var sampleStart = Stopwatch.GetTimestamp();
                    var frame = live.Sample(now);
                    if (active)
                    {
                        double elapsed = Stopwatch.GetElapsedTime(sampleStart).TotalMilliseconds;
                        sampleCount++;
                        sampleSum += elapsed;
                        sampleMax = Math.Max(sampleMax,elapsed);
                        double span = Stopwatch.GetElapsedTime(sampleWindow).TotalSeconds;
                        if (span >= 1)
                        {
                            sampleInfo = $" · радар {sampleCount/span:F0} Гц · Sample среднее {sampleSum/sampleCount:F2} мс, макс. {sampleMax:F2} мс";
                            sampleWindow = Stopwatch.GetTimestamp();
                            sampleSum = sampleMax = sampleCount = 0;
                        }
                    }
                    else
                    {
                        sampleWindow = Stopwatch.GetTimestamp();
                        sampleSum = sampleMax = sampleCount = 0;
                    }
                    var settings = site.Settings;
                    if(runtime!=null)
                    {
                        var p=settings.Plugins;
                        bool busy=runtime.Busy;
                        settings=settings with {
                            Explore=settings.Explore || settings.Platform.Map,
                            Panels=busy ? settings.Panels with { Enabled=true,Interval=200,Absolute=false } : settings.Panels,
                            Plugins=busy ? p with { Hotkeys=false, Signs=p.Signs with {Visible=true}, Loot=p.Loot with {Visible=true} } : p with { Hotkeys=false }
                        };
                    }
                    if (frame != null)
                    {
                        var rules = site.Goals;
                        if (!ReferenceEquals(rules, previousRules))
                        {
                            previousRules = rules;
                            localRules = rules.Where(r => r.Zone != "*").ToArray();
                        }
                        frame = frame with
                        {
                            Exploration = explorer.Update(frame, settings.Explore, settings.ExplorePercent,
                                settings.VisionRadius, settings.WallClearance, settings.EdgeInset),
                            Routes = goals.Update(frame, false, settings.Bosses,
                                settings.IncludeGlobal ? rules : localRules, wallClearance: settings.WallClearance),
                            KnownExits = goals.Exits
                        };
                    }
                    bool tracked = active && window.TrackGameWindow(hwnd);
                    plugins.UpdatePanels(live,now,frame?.Generation,tracked,window.Width,window.Height,settings.Panels);
                    site.Panels = plugins.Panels;
                    plugins.Update(live, now, frame?.Generation, tracked && frame != null, window.Width, window.Height, settings.Plugins, window.OriginX, window.OriginY);
                    if(runtime!=null)
                    {
                        runtime.Tick(hwnd,tracked && Environment.TickCount64-now<500,frame,plugins.Panels,
                            plugins.Labels,live,explorer,settings,window.OriginX,window.OriginY,window.Width,window.Height,now);
                        site.MoveStatus=runtime.Status;
                        if(lastMove!=runtime.Status) { lastMove=runtime.Status; Report("Platform · "+lastMove); }
                    }
                    else
                    {
                        movement.Tick(explorer,hwnd,tracked && Environment.TickCount64-now < 500,
                            frame,plugins.Panels,settings,window.OriginX,window.OriginY,window.Width,window.Height);
                        site.MoveStatus = movement.Status;
                        if (lastMove != movement.Status)
                        {
                            lastMove = movement.Status;
                            Report($"F9 {lastMove} grid={frame?.Grid} explore={frame?.Exploration?.Status} visited={frame?.Exploration?.Visited}/{frame?.Exploration?.Total}");
                        }
                        input.Tick(hwnd,tracked && !toggle.Open && !movement.Held,frame?.Generation,Environment.TickCount64,
                            window.OriginX,window.OriginY,window.Width,window.Height,plugins.Labels,settings.Plugins,plugins.FrameStart,live);
                        if (settings.Plugins.Hotkeys && lastInput != input.Status)
                        {
                            lastInput = input.Status;
                            log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {lastInput} · {plugins.Status}{sampleInfo}");
                        }
                    }
                    site.Publish(frame, live.Status, toggle.Open, plugins.Status + sampleInfo +
                        (settings.Plugins.Hotkeys ? " · " + input.Status : ""), plugins.Labels, plugins.OffscreenLabels);
                    if (!tracked)
                    {
                        if (visible) panel.Draw(null, null, site.Settings, false);
                        visible = false;
                        Thread.Sleep(60);
                        continue;
                    }
                    visible = true;
                    if (now >= nextReport)
                    {
                        nextReport = now + 2000;
                        if (plugins.Panels is { } ui)
                            Report($"Panels {ui.Status} flags={ui.FlagOffset:X} nodes={ui.Nodes.Length} " +
                                $"visible={ui.Nodes.Count(n=>n.IsVisible==true)} items={ui.Nodes.Count(n=>n.Item!=null)} " +
                                $"failed={ui.Failed} limited={ui.Limited} read={ui.ReadMs:F1}ms {ui.PlayerStatus}");
                        Report(frame == null ? live.Status :
                            $"{frame.Code} grid={frame.Grid} tree=+0x{frame.TreeOffset:X} objects={frame.Objects.Count} " +
                            $"located={frame.Objects.Count(o => o.Grid != null)} gridVector=+0x{frame.GridOffset:X} " +
                            $"terrain={frame.Map?.Width ?? 0}x{frame.Map?.Height ?? 0} {live.Diagnostics} " +
                            $"explore={frame.Exploration?.Status ?? "off"} exits={frame.KnownExits.Length} " +
                            $"visited={frame.Exploration?.Visited}/{frame.Exploration?.Total} radius={frame.Exploration?.Radius} fog={panel.ShowFog} edge={settings.EdgeInset} move=[{site.MoveStatus}] next={frame.Exploration?.Points.Skip(1).FirstOrDefault()} " +
                            (explorer.Failure is { } failure ? $"exploreError=[{failure}] " : "") +
                            $"lootLabels={plugins.Labels.Count(l=>l.Loot)} visiblePaths=[{string.Join(",",plugins.Labels.Select(l=>l.Path).Distinct().Take(8))}] " +
                            $"items={frame.Objects.Count(o=>o.Item!=null)} bases={frame.Objects.Count(o=>o.Item?.BaseName!=null)} icons={frame.Objects.Count(o=>o.Item?.Icon!=null)} labels={plugins.Status}{sampleInfo} hp={frame.Objects.Count(o=>o.Hp!=null)} rarity={frame.Objects.Count(o=>o.Rarity!=null)} dead={frame.Objects.Count(o=>o.Hp==0)} tiles={frame.TileStatus} goals={frame.Routes.Count} ready={frame.Routes.Count(r => r.Points.Length > 0)}");
                        if (frame == null)
                        {
                            lastGoals = "";
                        }
                        else
                        {
                            var details = string.Join(" | ", frame.Routes.Select(r =>
                                $"{r.Source}@{r.X},{r.Y} {r.Status} {r.Path}" +
                                (r.NearbyTile == null ? "" : $" nearby={r.NearbyTile}")));
                            if (details != lastGoals)
                            {
                                log.WriteLine($"{DateTime.Now:HH:mm:ss} {frame.Code} goals: {details}");
                                lastGoals = details;
                            }
                        }
                    }
                    panel.Draw(frame, live.Status, settings, toggle.Open);
                }
            }
            finally { Console.CancelKeyPress -= cancel; }
            return 0;
        }
        catch (Exception ex)
        {
            if(args.Contains("--doctor")) Platform.OffsetDoctor.Failure(ex.Message);
            Report(ex.ToString());
            return 1;
        }
    }

    sealed class Panel(OverlayWindow window, bool topDown, Poe1Plugins plugins) : IDisposable
    {
        public POE2Radar.Core.Pathfinding.Poe1Exploration? Explorer { get; set; }
        public bool ShowFog { get; set; }
        readonly TerrainBitmap terrain = new(window.RenderTarget);
        readonly ID2D1SolidColorBrush brush = window.RenderTarget.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
        readonly IDWriteTextFormat font = window.DWriteFactory.CreateTextFormat("Consolas", null,
            FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 13f, "en-us");
        static readonly Color4 White = new(.9f, .95f, 1f, 1f), Mint = new(.25f, 1f, .81f, 1f),
            Gold = new(1f, .75f, .3f, 1f);

        public void Draw(Poe1Live.Frame? f, string? status, Poe1Settings settings, bool mapOpen)
        {
            var rt = window.RenderTarget;
            rt.BeginDraw();
            try
            {
                rt.Clear(OverlayWindow.ChromaKey);
                if (status != null && mapOpen && settings.Tab && f != null)
                    DrawMap(f, settings, full: true);
                else if (status != null && settings.Panel)
                {
                    brush.Color = new Color4(.025f, .045f, .08f, .89f);
                    rt.FillRectangle(new Vortice.RawRectF(20, 48, 364, f == null ? 102 : 526), brush);
                    Label(f?.Name ?? "PoE 1   /   Steam", 55, Mint);
                    if (f == null) Label(status, 77, Gold);
                    else DrawMap(f, settings, full: false);
                }
                if (status != null && settings.Plugins.TestFrame)
                {
                    float x = window.Width/2f - 100;
                    brush.Color = Mint;
                    rt.DrawRectangle(new Vortice.RawRectF(x,60,x+200,96),brush,3);
                    rt.DrawText("TEST  /  PoE 1 Overlay",font,new Rect(x+12,70,180,20),brush,DrawTextOptions.Clip);
                }
                if (status != null && f != null)
                {
                    plugins.DrawPanels(settings.Panels,(node,style) =>
                    {
                        brush.Color=Color(style.Color);
                        rt.DrawRectangle(new Vortice.RawRectF(node.X,node.Y,node.X+node.Width,node.Y+node.Height),brush,style.Size);
                    });
                    plugins.Draw(settings.Plugins, (label, color, thickness) =>
                    {
                        brush.Color = Color(color);
                        rt.DrawRectangle(new Vortice.RawRectF(label.X-2,label.Y-2,
                            label.X+label.Width+2,label.Y+label.Height+2),brush,thickness);
                    });
                }
            }
            finally { rt.EndDraw(); }
            window.Present();
        }

        void Label(string text, float y, Color4 color)
        {
            brush.Color = color;
            window.RenderTarget.DrawText(text, font, new Rect(32, y, 320, 19), brush, DrawTextOptions.Clip);
        }

        static Color4 Color(Poe1Style style) => Color(style.Color);
        static Color4 Color(string hex)
        {
            int rgb = Convert.ToInt32(hex[1..], 16);
            return new((rgb >> 16) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1f);
        }

        void DrawMap(Poe1Live.Frame f, Poe1Settings settings, bool full)
        {
            var rt = window.RenderTarget;
            var center = full ? new XY(window.Width * .5f + settings.OffsetX, window.Height * .5f + settings.OffsetY)
                              : new XY(192, 260);
            float scale = full ? window.Height / 677f * settings.Scale : settings.PanelScale;
            var transform = MapProjection.PanelTransform(f.Grid, center, scale, !full && topDown);
            var bounds = full ? new Vortice.RawRectF(0, 0, window.Width, window.Height)
                              : new Vortice.RawRectF(32, 100, 352, 420);
            if (!full)
            {
                Label($"X {f.Grid.X:F1}   Y {f.Grid.Y:F1}", 76, White);
                brush.Color = new Color4(.015f, .025f, .04f, .95f);
                rt.FillRectangle(bounds, brush);
            }
            if (settings.Terrain && f.Map is { } map)
            {
                terrain.EnsureBuiltRaw(map.Walkable, map.Width, map.Height, f.Generation, false,
                    new(118, 94, 59, 190, 245, 207, 141, 245));
                if (terrain.Bitmap is { } bmp)
                {
                    var previous = rt.Transform;
                    rt.PushAxisAlignedClip(bounds, AntialiasMode.Aliased);
                    try
                    {
                        rt.Transform = transform;
                        rt.DrawBitmap(bmp, full ? settings.Opacity : 1f, BitmapInterpolationMode.Linear, new Rect(0, 0, map.Width, map.Height));
                    }
                    finally
                    {
                        rt.Transform = previous;
                        rt.PopAxisAlignedClip();
                    }
                }
            }
            if (full && ShowFog)
            {
                if (f.Exploration is { Total: > 0 } coverage && Explorer is { } explorer &&
                    System.Numerics.Matrix3x2.Invert(transform,out var inverse))
                {
                    var half = new XY(window.Width*.5f,window.Height*.5f);
                    var mid = XY.Transform(half,inverse);
                    float extent = Math.Abs(inverse.M12)*half.X + Math.Abs(inverse.M22)*half.Y + 2;
                    var previous = rt.Transform;
                    var aa = rt.AntialiasMode;
                    try
                    {
                        rt.Transform = transform;
                        rt.AntialiasMode = AntialiasMode.Aliased;
                        brush.Color = new Color4(.14f,.085f,.32f,.84f);
                        foreach (var run in explorer.Fog((int)(mid.Y-extent),(int)(mid.Y+extent)))
                            rt.FillRectangle(new Vortice.RawRectF(run.X,run.Y,run.End,run.Y+1),brush);
                    }
                    finally { rt.Transform = previous; rt.AntialiasMode = aa; }
                    Label($"F10 Fog | R {coverage.Radius} | {100d*coverage.Visited/coverage.Total:F1}% / {coverage.Goal}%",30,Gold);
                }
                else Label("F10 Fog | "+(f.Exploration?.Status ?? "Enable exploration"),30,Gold);
            }
            void DrawRoute(POE2Radar.Core.Pathfinding.PathCell[] points, Color4 color, string label)
            {
                if (points.Length == 0) return;
                var previousPoint = center;
                rt.PushAxisAlignedClip(bounds, AntialiasMode.Aliased);
                try
                {
                    foreach (var cell in points.AsSpan(1))
                    {
                        var pixel = XY.Transform(new XY(cell.X + .5f, cell.Y + .5f), transform);
                        brush.Color = new Color4(.04f, .025f, .01f, .85f);
                        rt.DrawLine(previousPoint, pixel, brush, 5f);
                        brush.Color = color;
                        rt.DrawLine(previousPoint, pixel, brush, 2.5f);
                        previousPoint = pixel;
                    }
                    brush.Color = color;
                    rt.DrawEllipse(new Ellipse(previousPoint, 10, 10), brush, 2);
                    rt.DrawText(label, font, new Rect(previousPoint.X + 11, previousPoint.Y - 18, 250, 18),
                        brush, DrawTextOptions.Clip);
                }
                finally { rt.PopAxisAlignedClip(); }
            }
            if (f.Exploration is { } survey)
            {
                if (settings.ShowVision || (full && ShowFog))
                {
                    rt.PushAxisAlignedClip(bounds, AntialiasMode.Aliased);
                    try
                    {
                        brush.Color = new Color4(1f,.76f,.25f,.8f);
                        var edge = XY.Transform(f.Grid + new XY(survey.Radius,0),transform);
                        for (int i = 1; i <= 80; i++)
                        {
                            float angle = MathF.Tau*i/80;
                            var next = XY.Transform(f.Grid + new XY(MathF.Cos(angle),MathF.Sin(angle))*survey.Radius,transform);
                            rt.DrawLine(edge,next,brush,1.5f);
                            edge = next;
                        }
                    }
                    finally { rt.PopAxisAlignedClip(); }
                }
                DrawRoute(survey.Points,Gold,$"Обход {survey.Goal}%");
            }
            foreach (var goal in f.Routes)
            {
                if (goal.OtherSection && settings.LocalRoutesOnly) continue;
                DrawRoute(goal.Points, Color(goal.Color), goal.OtherSection ? $"Подход · {goal.Label}" : goal.Label);
                if (!goal.OtherSection) continue;
                var target = XY.Transform(new XY(goal.X + .5f, goal.Y + .5f), transform);
                rt.PushAxisAlignedClip(bounds, AntialiasMode.Aliased);
                try
                {
                    brush.Color = Color(goal.Color);
                    rt.DrawEllipse(new Ellipse(target, 7, 7), brush, 2);
                    rt.DrawText(goal.Label, font, new Rect(target.X + 10, target.Y - 18, 250, 18), brush, DrawTextOptions.Clip);
                }
                finally { rt.PopAxisAlignedClip(); }
            }
            var shown = f.Objects.Where(o => settings.Show(o)).ToList();
            foreach (var dot in shown)
            {
                if (dot.Grid is not { } point) continue;
                var pixel = XY.Transform(point, transform);
                var style = settings.Style(dot);
                int r = style.Size;
                if (pixel.X < bounds.Left + r || pixel.X > bounds.Right - r ||
                    pixel.Y < bounds.Top + r || pixel.Y > bounds.Bottom - r) continue;
                brush.Color = Color(style);
                rt.FillEllipse(new Ellipse(pixel, r, r), brush);
                if (full && settings.Labels)
                    rt.DrawText(dot.DisplayName, font, new Rect(pixel.X + r + 2, pixel.Y - 8, 180, 17),
                        brush, DrawTextOptions.Clip);
            }
            var player = settings.Styles["player"];
            if (player.Visible)
            {
                brush.Color = Color(player);
                rt.FillEllipse(new Ellipse(center, player.Size, player.Size), brush);
            }
            if (full) return;
            string geometry = f.Map == null ? "searching" : $"{f.Map.Width}x{f.Map.Height}";
            string count = f.TreeOffset == 0 ? "searching" : $"{shown.Count(o => o.Grid != null)}/{shown.Count}";
            Label($"Grid {geometry}  |  Plotted/total {count}", 428, Mint);
            int y = 450;
            if (f.Exploration is { } progress)
            {
                var pct = progress.Total == 0 ? 0 : 100d*progress.Visited/progress.Total;
                Label($"Explore {pct:F1}% / {progress.Goal}%  |  {progress.Status}", y, Gold);
                y += 18;
            }
            else if (f.Routes.Count > 0)
            {
                Label($"Routes: {f.Routes.Count(r => r.Points.Length > 0 && (!settings.LocalRoutesOnly || !r.OtherSection))} / {f.Routes.Count}", y, Gold);
                y += 18;
            }
            foreach (var dot in shown.OrderBy(o => o.Grid is { } p ? XY.DistanceSquared(p, f.Grid) : float.MaxValue).Take(y == 450 ? 4 : 3))
            {
                var dist = dot.Grid is { } p ? $"{XY.Distance(p, f.Grid),4:F0}" : "   ?";
                Label($"{dist}  {dot.DisplayName}", y, White);
                y += 18;
            }
        }

        public void Dispose() { terrain.Dispose(); brush.Dispose(); font.Dispose(); }
    }
}
