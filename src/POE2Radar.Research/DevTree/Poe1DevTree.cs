using System.Diagnostics;
using System.Runtime.InteropServices;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

internal static class Poe1DevTree
{
    internal static readonly string Page = ReadPage();
    static string ReadPage()
    {
        using var reader = new StreamReader(typeof(Poe1DevTree).Assembly.GetManifestResourceStream("Poe1DevTree.html")!);
        return reader.ReadToEnd();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ClientRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetClientRect(nint window, out ClientRect rect);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    public static int Run(int? pid, int port)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || port is < 1 or > 65535) return 1;
        SetProcessDPIAware();
        try
        {
            var ids = new List<int>();
            foreach (var candidate in Process.GetProcessesByName("PathOfExileSteam"))
            using (candidate)
                if ((!pid.HasValue || candidate.Id == pid) &&
                    candidate.MainWindowTitle.Trim().Equals("Path of Exile",StringComparison.OrdinalIgnoreCase))
                    ids.Add(candidate.Id);
            if (ids.Count != 1)
            {
                Console.Error.WriteLine(ids.Count == 0 ? "Open PoE1 Steam and load a character." :
                    $"Choose a PoE1 PID with --pid ({string.Join(", ",ids)}).");
                return 1;
            }
            using var client = Process.GetProcessById(ids[0]);
            using var process = ProcessHandle.AttachToProcess(ids[0],"PathOfExileSteam");
            if (process.MainModuleSize < Poe1Live.Slot+8) throw new InvalidOperationException("Unsupported Steam build.");
            var reader = new MemoryReader(process);
            var live = new Poe1Live(reader.TryReadBytes,process.MainModuleBase);
            using var inspector = new Poe1ClickInspector(client.MainWindowHandle);
            var captureGate = new object();
            object Capture()
            {
                lock (captureGate) return ReadSnapshot(false);
            }
            object ReadSnapshot(bool inspecting)
            {
                client.Refresh();
                var hwnd = client.MainWindowHandle;
                if (hwnd==0 || !GetClientRect(hwnd,out var r)) throw new InvalidOperationException("Game window unavailable");
                return live.CaptureDevTree(process.ProcessId,r.Right-r.Left,r.Bottom-r.Top,inspecting);
            }
            using var server = new DevTreeServer(reader,0,port,Capture) { Inspector = inspector };
            server.Start();
            var url = $"http://localhost:{port}/";
            Console.WriteLine($"PoE1 Steam PID {ids[0]} | DevTree {url} | Ctrl+C to stop");
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception e) { Console.Error.WriteLine(e.Message); }
            while (!client.HasExited)
            {
                inspector.CapturePending(() => { lock (captureGate) return ReadSnapshot(true); });
                Thread.Sleep(15);
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }
}
