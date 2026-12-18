using System.Runtime.InteropServices;
using POE2Radar.Overlay.Native;
using POE2Radar.Overlay.Web;
using Label = POE2Radar.Core.Game.Poe1Live.ScreenLabel;

namespace POE2Radar.Overlay.Plugins;

// Hotkeys operate on client-pixel labels only. A batch contains the identities
// visible at key-down, never saved positions or new items from subsequent frames.
internal sealed class Poe1LabelInput
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, MouseInput[] events, int size);
    // Win64 INPUT_MOUSE, two button events without movement.
    [StructLayout(LayoutKind.Explicit, Size=40)]
    struct MouseInput
    {
        [FieldOffset(20)] public uint Flags;
    }

    readonly Queue<(long Entity,long Element,bool Loot)> queue = new();
    Label[] last = [];
    uint? generation;
    bool lootDown, signDown;
    long next, expires, lastClick;
    public string Status { get; private set; } = "Ожидание";
    static bool Down(int key) => OverlayNative.GetAsyncKeyState(key) < 0;
    static int X(Label l) => (int)Math.Round(l.X+l.Width/2);
    static int Y(Label l) => (int)Math.Round(l.Y+l.Height/2);
    static bool Stable(Label a, Label b) => a.Entity==b.Entity && a.Element==b.Element &&
        a.Loot==b.Loot && a.Path==b.Path && a.Text==b.Text && Math.Abs(X(a)-X(b))<=3 && Math.Abs(Y(a)-Y(b))<=3;

    public void Tick(nint hwnd, bool active, uint? zone, long now, int left, int top, int width, int height,
        Label[] labels, Poe1PluginOptions settings)
    {
        bool loot = Down(0x75), sign = Down(0x76);
        bool startLoot = loot && !lootDown, startSign = sign && !signDown;
        lootDown = loot;
        signDown = sign;
        if (!active || zone==null || zone!=generation || !settings.Hotkeys || Down(27) ||
            Down(1) || Down(2) || Down(16) || Down(17) || Down(18) || GetForegroundWindow()!=hwnd)
        {
            if (queue.Count>0) Status="Остановлено";
            queue.Clear(); generation=zone; last=[];
            return;
        }
        bool Allowed(Label l) => (l.Source is "UI" or "UI-ID") || (settings.Ocr && settings.OcrClicks &&
            l.Confirmed && l.Captured>lastClick && now-l.Captured is >= 0 and <= 450);
        bool Inside(Label l) => l.X>=0 && l.Y>=0 && l.X+l.Width<=width && l.Y+l.Height<=height;
        if (startLoot || startSign)
        {
            bool cancel = queue.Count>0;
            queue.Clear();
            if (cancel || (startLoot && startSign)) Status="Остановлено";
            else if (!(startLoot ? settings.Loot : settings.Signs).Visible) Status="Включите рамки выбранной группы";
            else if (OverlayNative.GetCursorPos(out var cursor))
            {
                var batch = labels.Where(l=>l.Loot==startLoot && Allowed(l) && Inside(l) && last.Any(p=>Stable(l,p)))
                    .DistinctBy(l=>l.Entity).OrderBy(l=>Math.Pow(left+X(l)-cursor.X,2)+Math.Pow(top+Y(l)-cursor.Y,2));
                foreach (var l in batch.Take(startLoot ? labels.Length : 1)) queue.Enqueue((l.Entity,l.Element,l.Loot));
                Status=queue.Count>0 ? $"В очереди {queue.Count}" :
                    !settings.OcrClicks && labels.Any(l=>l.Source=="OCR" && l.Loot==startLoot)
                    ? "Клики OCR выключены" : "Нет устойчивых видимых рамок";
                next=now; expires=now+2000+queue.Count*600L;
            }
        }
        var previous=last;
        last=labels;
        if (queue.Count==0 || now<next) return;
        if (now>expires) { queue.Clear(); Status="Время ожидания истекло"; return; }
        while (queue.TryPeek(out var id))
        {
            var live = labels.FirstOrDefault(l=>l.Entity==id.Entity && l.Element==id.Element && l.Loot==id.Loot);
            if (live==null || !Inside(live) || !(id.Loot ? settings.Loot : settings.Signs).Visible)
            {
                queue.Dequeue(); Status="Надпись исчезла или скрыта"; continue;
            }
            if (live.Source=="OCR" && !settings.OcrClicks) { queue.Clear(); Status="Клики OCR выключены"; return; }
            if (!Allowed(live) || !previous.Any(p=>Stable(live,p))) return;
            int x=left+X(live), y=top+Y(live);
            queue.Dequeue();
            if (GetForegroundWindow()!=hwnd || !SetCursorPos(x,y) || !OverlayNative.GetCursorPos(out var at) ||
                at.X!=x || at.Y!=y || GetForegroundWindow()!=hwnd ||
                SendInput(2,[new MouseInput{Flags=2},new MouseInput{Flags=4}],Marshal.SizeOf<MouseInput>())!=2)
            {
                queue.Clear(); Status="Ввод прерван"; return;
            }
            lastClick=now; next=now+450;
            Status=$"Клик {X(live)} / {Y(live)} · осталось {queue.Count}";
            break;
        }
    }
}
