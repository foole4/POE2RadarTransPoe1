using System.Runtime.InteropServices;
using POE2Radar.Core.Game;
using POE2Radar.Core.Pathfinding;
using POE2Radar.Overlay.Native;
using POE2Radar.Overlay.Web;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Plugins;

// Explicit F9 activation only. The watchdog can release our key even while
// the render thread is busy loading a new area or doing I/O.
internal sealed class Poe1ExploreInput : IDisposable
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern uint SendInput(uint count,KeyInput[] inputs,int size);
    [StructLayout(LayoutKind.Explicit, Size=40)]
    struct KeyInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint Flags;
    }
    static bool Q(bool up) => SendInput(1,[new KeyInput { Type=1, Key=0x51, Flags=up?2u:0u }],40)==1;
    static bool Down(int key) => OverlayNative.GetAsyncKeyState(key)<0;
    static bool Interrupt() => Down(27)||Down(13)||Down(1)||Down(2)||Down(16)||Down(17)||
        Down(18)||Down(0x75)||Down(0x76)||Down(0x49)||Down(0x43)||Down(0x50);

    readonly object gate = new();
    readonly System.Threading.Timer watchdog;
    nint game;
    bool held, previousF9, releasing, waiting;
    int retries, lastVisited;
    long progressAt;
    long heartbeat, movedAt, offGridSince;
    uint zone;
    XY previous, progressOrigin;
    public string Status { get; private set; } = "Ожидание F9";
    public bool Held { get { lock (gate) return held || waiting; } }

    public Poe1ExploreInput()
    {
        watchdog = new(_ => {
            lock (gate)
                if ((held || waiting) && (releasing || Interrupt() || GetForegroundWindow()!=game ||
                    Environment.TickCount64-heartbeat>750))
                    Release(Interrupt() ? "Остановлено · ручной ввод" :
                        GetForegroundWindow()!=game ? "Остановлено · потеря фокуса" : "Остановлено · нет обновлений 750 мс");
        }, null, 40,40);
    }

    void Release(string reason)
    {
        waiting=false;
        if (held) held = !Q(true);
        releasing = held;
        Status = held ? "Не удалось отпустить Q" : reason;
    }

    internal static XY? Aim(Poe1Live.Frame frame,int distance,PathCell[]? route=null)
    {
        route ??= frame.Exploration is { Status:"ready" } plan ? plan.Points : null;
        if (frame.Map is not { } map || route is not {Length:>=2}) return null;
        var origin = frame.Grid;
        var previous = origin;
        XY? best = null;
        float length = 0;
        bool Open(int x,int y) => (uint)x < map.Width && (uint)y < map.Height && map.Walkable[y*map.Width+x]!=0;
        bool Visible(XY delta)
        {
            int steps = (int)MathF.Ceiling(delta.Length()*2);
            int x = (int)origin.X, y = (int)origin.Y;
            for (int i=1;i<=steps;i++)
            {
                var p = origin + delta*(i/(float)steps);
                int nx=(int)p.X, ny=(int)p.Y;
                if (!Open(nx,ny)||!Open(x,ny)||!Open(nx,y)) return false;
                x=nx; y=ny;
            }
            return true;
        }
        foreach (var cell in route.AsSpan(1))
        {
            var next = new XY(cell.X+.5f,cell.Y+.5f);
            float segment = XY.Distance(previous,next);
            if (segment<.001f) continue;
            // Never aim through a turnaround onto the return leg.
            if (best is { } forward && XY.Dot(forward,next-previous) < 0 && forward.LengthSquared()>9) break;
            int samples = (int)MathF.Ceiling(Math.Min(segment,distance-length));
            for (int i=1;i<=samples;i++)
            {
                var delta = XY.Lerp(previous,next,Math.Min(i,distance-length)/segment)-origin;
                if (!Visible(delta)) return best;
                if (delta.LengthSquared()>.04f) best=delta;
            }
            length+=segment;
            if (length>=distance) break;
            previous=next;
        }
        return best;
    }

    public void Tick(Poe1Exploration explorer,nint hwnd,bool active,Poe1Live.Frame? frame,Poe1Live.PanelSnapshot? panels,
        Poe1Settings settings,int left,int top,int width,int height)
    {
        lock (gate)
        {
            bool f9 = Down(0x78), start = f9 && !previousF9;
            previousF9 = f9;
            if (!held && !waiting && !start) return;
            long now = Environment.TickCount64;
            var panel = panels?.Nodes.FirstOrDefault(n=>n.Path=="0" && n.Panel!="Skills" && n.IsVisible==true)?.Panel;
            if (releasing || (held || waiting) && (start || hwnd!=game || frame?.Generation!=zone) ||
                !settings.Explore || !settings.ExploreInput || !active || hwnd==0 ||
                GetForegroundWindow()!=hwnd || Interrupt() || frame == null || frame.Exploration is not { } survey ||
                width<400 || height<300 ||
                panel != null)
            {
                Release("Остановлено · " + (start && (held || waiting) ? "F9" :
                    Interrupt() ? "ручной ввод" : GetForegroundWindow()!=hwnd ? "потеря фокуса" :
                    !active ? "окно недоступно или кадр старше 500 мс" :
                    panel != null ? "открыто окно " + panel :
                    frame == null ? "нет кадра" : frame.Generation!=zone ? "смена зоны" :
                    "проверьте настройки и окно игры"));
                return;
            }
            if (start) { retries=0; offGridSince=0; }
            if (survey.Status!="offGrid") offGridSince=0;
            if (survey.Status=="offGrid" && (held || waiting))
            {
                if (offGridSince==0) offGridSince=now;
                Release(now-offGridSince<450 ? "Пауза · вне сетки" : "Остановлено · вне сетки 450 мс");
                waiting=!held && now-offGridSince<450;
                heartbeat=now;
                return;
            }
            if ((survey.Status is "joining" or "planning") && (held || waiting))
            {
                Release("Ожидание пути");
                waiting=!held;
                heartbeat=now;
                return;
            }
            if (survey.Status!="ready") { Release("Обход остановлен · "+survey.Status); return; }
            if (!held && Down(0x51)) { Status="Сначала отпустите Q"; return; }
            if (!held || survey.Visited > lastVisited)
            {
                if (held && survey.Visited-lastVisited >= 10) retries=0;
                progressAt=now;
                lastVisited=survey.Visited;
                progressOrigin=frame.Grid;
            }
            if (!held || XY.DistanceSquared(previous,frame.Grid)>36f)
            {
                movedAt=now;
                previous=frame.Grid;
            }
            void Recover(string reason)
            {
                Release(reason+" · новый обход");
                if (held) return;
                if (++retries>2) { Status=reason+" · исчерпаны две попытки"; return; }
                explorer.Recover();
                waiting=true;
                heartbeat=now;
            }
            if (held && (now-movedAt>2000 || now-progressAt>5500 && XY.DistanceSquared(progressOrigin,frame.Grid)<144))
            {
                Recover("Застревание");
                return;
            }
            if (now-progressAt>5500) { progressAt=now; progressOrigin=frame.Grid; }
            if (Aim(frame,settings.LookAhead) is not { } aim)
            {
                if (held || waiting) Recover("Нет прямого подхода");
                else Release("Остановлено · нет прямого подхода");
                return;
            }
            // A short turn can put the cursor inside the player dead zone.
            // Extend along the same ray only over walkable cells.
            if (aim.LengthSquared()<36 && frame.Map is { } terrain)
            {
                var unit = XY.Normalize(aim);
                for (float length=aim.Length()+.5f;length<=8;length+=.5f)
                {
                    var target=frame.Grid+unit*length;
                    int tx=(int)target.X, ty=(int)target.Y;
                    if ((uint)tx>=terrain.Width || (uint)ty>=terrain.Height || terrain.Walkable[ty*terrain.Width+tx]==0) break;
                    aim=unit*length;
                }
            }
            // Flat-ground estimate, independent of the user's Tab map zoom.
            var matrix = MapProjection.PanelTransform(XY.Zero,XY.Zero,settings.MoveScale*height/1080f);
            var pixel = XY.TransformNormal(aim,matrix);
            float clamp = Math.Max(1,Math.Max(Math.Abs(pixel.X)/(width*.40f),Math.Abs(pixel.Y)/(height*.32f)));
            pixel/=clamp;
            int x=left+width/2+(int)MathF.Round(pixel.X), y=top+height/2+(int)MathF.Round(pixel.Y);
            if (GetForegroundWindow()!=hwnd || !SetCursorPos(x,y) || GetForegroundWindow()!=hwnd ||
                (!held && !Q(false)))
            {
                Release("Ошибка управления");
                return;
            }
            game=hwnd;
            zone=frame.Generation;
            waiting=false;
            held=true;
            heartbeat=now;
            Status="Q зажата · F9 / Esc — стоп";
        }
    }

    public void Dispose()
    {
        watchdog.Dispose();
        lock (gate)
            for (int i=0;i<3 && held;i++) Release("Остановлено");
    }
}
