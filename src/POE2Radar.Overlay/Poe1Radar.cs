using System.Diagnostics;
using System.Runtime.InteropServices;
using POE2Radar.Core;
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
                Report(ids.Count == 0 ? "Open Path of Exile (Steam) and enter a zone first."
                    : "Multiple clients. Use run-poe1.bat --pid <number>.");
                return 1;
            }

            using var client = Process.GetProcessById(ids[0]);
            using var game = ProcessHandle.AttachToProcess(client.Id, "PathOfExileSteam");
            Report($"PID {client.Id} started {client.StartTime:O} module 0x{game.MainModuleBase:X} size 0x{game.MainModuleSize:X}");
            if (game.MainModuleSize < Poe1Live.Slot + 8) throw new InvalidOperationException("Unsupported Steam build.");
            var live = new Poe1Live(new MemoryReader(game).TryReadBytes, game.MainModuleBase);
            using var window = OverlayWindow.Create();
            using var panel = new Panel(window, args.Contains("--top-down"));
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                long nextReport = 0;
                bool visible = false;
                while (!stop.IsCancellationRequested && !client.HasExited && window.PumpMessages())
                {
                    client.Refresh();
                    var hwnd = client.MainWindowHandle;
                    if (hwnd == 0 || hwnd != GetForegroundWindow() || !window.TrackGameWindow(hwnd))
                    {
                        if (visible) panel.Draw(null, null);
                        visible = false;
                        Thread.Sleep(150);
                        continue;
                    }
                    visible = true;
                    long now = Environment.TickCount64;
                    var frame = live.Sample(now);
                    if (now >= nextReport)
                    {
                        nextReport = now + 2000;
                        Report(frame == null ? live.Status :
                            $"{frame.Code} grid={frame.Grid} tree=+0x{frame.TreeOffset:X} objects={frame.Objects.Count} " +
                            $"located={frame.Objects.Count(o => o.Grid != null)} gridVector=+0x{frame.GridOffset:X} " +
                            $"terrain={frame.Map?.Width ?? 0}x{frame.Map?.Height ?? 0} {live.Diagnostics}");
                    }
                    panel.Draw(frame, live.Status);
                    Thread.Sleep(80);
                }
            }
            finally { Console.CancelKeyPress -= cancel; }
            return 0;
        }
        catch (Exception ex)
        {
            Report(ex.ToString());
            return 1;
        }
    }

    sealed class Panel(OverlayWindow window, bool topDown) : IDisposable
    {
        readonly TerrainBitmap terrain = new(window.RenderTarget);
        readonly ID2D1SolidColorBrush brush = window.RenderTarget.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
        readonly IDWriteTextFormat font = window.DWriteFactory.CreateTextFormat("Consolas", null,
            FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 13f, "en-us");
        static readonly Color4 White = new(.9f, .95f, 1f, 1f), Mint = new(.25f, 1f, .81f, 1f),
            Gold = new(1f, .75f, .3f, 1f), Red = new(1f, .38f, .34f, 1f);

        public void Draw(Poe1Live.Frame? f, string? status)
        {
            var rt = window.RenderTarget;
            rt.BeginDraw();
            try
            {
                rt.Clear(OverlayWindow.ChromaKey);
                if (status != null)
                {
                    brush.Color = new Color4(.025f, .045f, .08f, .89f);
                    rt.FillRectangle(new Vortice.RawRectF(20, 48, 364, f == null ? 102 : 526), brush);
                    Label("POE 1   /   STEAM                 PREVIEW", 55, Mint);
                    if (f == null) Label(status, 77, Gold);
                    else DrawMap(f);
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

        void DrawMap(Poe1Live.Frame f)
        {
            var rt = window.RenderTarget;
            Label($"{f.Code}   X {f.Grid.X:F1}   Y {f.Grid.Y:F1}", 76, White);
            const float scale = 2;
            XY center = new(192, 260);
            var transform = MapProjection.PanelTransform(f.Grid, center, scale, topDown);
            brush.Color = new Color4(.015f, .025f, .04f, .95f);
            rt.FillRectangle(new Vortice.RawRectF(32, 100, 352, 420), brush);
            if (f.Map is { } map)
            {
                terrain.EnsureBuiltRaw(map.Walkable, map.Width, map.Height, f.Generation, false,
                    new(118, 94, 59, 190, 245, 207, 141, 245));
                if (terrain.Bitmap is { } bmp)
                {
                    var previous = rt.Transform;
                    rt.PushAxisAlignedClip(new Vortice.RawRectF(32, 100, 352, 420), AntialiasMode.Aliased);
                    try
                    {
                        rt.Transform = transform;
                        rt.DrawBitmap(bmp, 1f, BitmapInterpolationMode.Linear, new Rect(0, 0, map.Width, map.Height));
                    }
                    finally
                    {
                        rt.Transform = previous;
                        rt.PopAxisAlignedClip();
                    }
                }
            }
            foreach (var dot in f.Objects)
            {
                if (dot.Grid is not { } point) continue;
                var pixel = XY.Transform(point, transform);
                if (pixel.X is < 35 or > 349 || pixel.Y is < 103 or > 417) continue;
                brush.Color = dot.Path.StartsWith("Metadata/Monsters/", StringComparison.Ordinal) ? Red : Gold;
                rt.FillEllipse(new Ellipse(pixel, 2.5f, 2.5f), brush);
            }
            brush.Color = Mint;
            rt.FillEllipse(new Ellipse(center, 4, 4), brush);
            string geometry = f.Map == null ? "searching" : $"{f.Map.Width}x{f.Map.Height}";
            string count = f.TreeOffset == 0 ? "searching" : $"{f.Objects.Count(o => o.Grid != null)}/{f.Objects.Count}";
            Label($"Grid {geometry}  |  Plotted/total {count}", 428, Mint);
            int y = 450;
            foreach (var dot in f.Objects.OrderBy(o => o.Grid is { } p ? XY.DistanceSquared(p, f.Grid) : float.MaxValue).Take(4))
            {
                var dist = dot.Grid is { } p ? $"{XY.Distance(p, f.Grid),4:F0}" : "   ?";
                Label($"{dist}  {dot.Path.Split('/').Last()}", y, White);
                y += 18;
            }
        }

        public void Dispose() { terrain.Dispose(); brush.Dispose(); font.Dispose(); }
    }
}
