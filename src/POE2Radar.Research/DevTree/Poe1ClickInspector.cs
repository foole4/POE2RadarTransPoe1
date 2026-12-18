using System.Runtime.InteropServices;

namespace POE2Radar.Research;

// Like the PoE2 inspector, keep all memory reads out of the Windows callback.
// ScreenToClient works directly on the game HWND, without a second overlay window.
internal sealed class Poe1ClickInspector : IDisposable
{
    private delegate nint Hook(int code, nint message, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int type, Hook callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint handle);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint handle, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(nint msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    internal sealed record Click(int Seq, int X, int Y, int Width, int Height, DateTimeOffset Utc);
    private readonly Thread thread;
    private readonly nint window;
    private readonly object gate = new();
    private volatile bool stopping;
    private long deadline;
    private bool down;
    private int sequence;
    private Click? pending;
    private Click? last;
    private object? snapshot;
    private volatile string fault = "";
    private volatile bool installed;
    private bool Armed => Environment.TickCount64 < Interlocked.Read(ref deadline);

    internal Poe1ClickInspector(nint hwnd)
    {
        window = hwnd;
        thread = new Thread(Pump) { IsBackground = true, Name = "PoE1 DevTree inspector" };
        thread.Start();
    }

    internal object State(string? command, int after)
    {
        if (command is "on" or "off")
        {
            fault = "";
            Interlocked.Exchange(ref deadline, command == "on" ? Environment.TickCount64 + 60000 : 0);
        }
        lock (gate)
            return new { armed = Armed, installed, fault, last, snapshot = last?.Seq > after ? snapshot : null };
    }

    internal void CapturePending(Func<object> capture)
    {
        Click? point;
        lock (gate) { point = pending; pending = null; }
        if (point == null) return;
        object? data = null;
        try { data = capture(); }
        catch (Exception ex) { fault = ex.Message; }
        lock (gate) { last = point; snapshot = data; }
    }

    private nint Mouse(int code, nint message, nint data)
    {
        if (code >= 0 && (message == 0x204 || message == 0x205) && (Marshal.ReadInt32(data,12) & 1) == 0)
        {
            if (message == 0x205 && down) { down = false; return 1; }
            if (message == 0x204 && Armed && window != 0 && GetForegroundWindow() == window)
            {
                var p = Marshal.PtrToStructure<Point>(data);
                if (ScreenToClient(window,ref p) && GetClientRect(window,out var r) &&
                    p.X >= 0 && p.Y >= 0 && p.X < r.Right && p.Y < r.Bottom)
                {
                    lock (gate) pending = new Click(++sequence,p.X,p.Y,r.Right,r.Bottom,DateTimeOffset.UtcNow);
                    down = true;
                    return 1;
                }
            }
        }
        return CallNextHookEx(0,code,message,data);
    }

    private void Pump()
    {
        var msg = Marshal.AllocHGlobal(64);
        Hook callback = Mouse;
        nint hook = 0;
        try
        {
            while (!stopping)
            {
                if (Armed && GetAsyncKeyState(0x1B) < 0) Interlocked.Exchange(ref deadline,0);
                if (Armed && hook == 0)
                {
                    hook = SetWindowsHookExW(14,callback,0,0);
                    installed = hook != 0;
                    if (!installed)
                    {
                        fault = "Не удалось включить инспектор, Win32 " + Marshal.GetLastWin32Error();
                        Interlocked.Exchange(ref deadline,0);
                    }
                }
                if (hook != 0)
                {
                    PeekMessageW(msg,0,0,0,1);
                    if (!Armed && !down)
                    {
                        UnhookWindowsHookEx(hook);
                        installed = false;
                        hook = 0;
                    }
                }
                Thread.Sleep(hook == 0 ? 40 : 5);
            }
        }
        finally
        {
            if (hook != 0) UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
            Marshal.FreeHGlobal(msg);
        }
    }

    public void Dispose() { stopping = true; thread.Join(1000); }
}
