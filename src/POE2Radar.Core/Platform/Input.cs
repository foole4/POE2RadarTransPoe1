using System.Runtime.InteropServices;

namespace POE2Radar.Core.Platform;

// One lease spans a whole job, including waits for fresh game frames.
public sealed class Input : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X,Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern uint SendInput(uint count,Packet[] packets,int size);
    [StructLayout(LayoutKind.Explicit,Size=40)]
    struct Packet
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public int KeyFlags;
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public int MouseFlags;
    }
    readonly HashSet<int> keys=[];
    readonly HashSet<int> buttons=[];
    readonly System.Threading.Timer timer;
    nint target;
    int left,top,width,height;
    long tick;
    public bool Aborted {get;private set;}
    public static bool Down(int key)=>GetAsyncKeyState(key)<0;
    public Input()
    {
        timer=new(_=>{
            lock(this) if(target!=0 && !Safe()) Cancel();
        },null,40,40);
    }
    bool Safe()=>target!=0 && target==GetForegroundWindow() && !Down(27) && Environment.TickCount64-tick<650;
    public void Begin(nint hwnd,int x,int y,int w,int h,long now)
    {
        target=hwnd; left=x;top=y;width=w;height=h;tick=now;
        Guard();
    }
    void Guard()
    {
        if(Aborted || !Safe()) throw new InvalidOperationException("Потеря фокуса или устаревший кадр");
    }
    static void Emit(Packet packet)
    {
        if(SendInput(1,[packet],40)!=1) throw new InvalidOperationException("Windows отклонила ввод");
    }
    public void Key(int vk,bool down)
    {
        if(down)
        {
            Guard();
            if(keys.Contains(vk)) return;
            if(Down(vk)) throw new InvalidOperationException("Клавиша уже нажата");
            Emit(new(){Type=1,Key=checked((ushort)vk)});
            keys.Add(vk);
        }
        else if(keys.Contains(vk))
        {
            Emit(new(){Type=1,Key=(ushort)vk,KeyFlags=2});keys.Remove(vk);
        }
    }
    public void Tap(int vk) { Key(vk,true); Key(vk,false); }
    public void Move(float x,float y)
    {
        Guard();
        if(!(x>=1 && y>=1 && x<width-1 && y<height-1) || !SetCursorPos(left+(int)x,top+(int)y))
            throw new InvalidOperationException("Курсор вне окна");
    }
    public void Button(int button,bool down)
    {
        if(down) Guard();
        if(buttons.Contains(button)==down) return;
        int flag=button switch {0=>2,1=>8,2=>32,3 or 4=>128,_=>throw new ArgumentOutOfRangeException(nameof(button))};
        Emit(new(){MouseFlags=down?flag:flag*2,Data=button>=3?button-2:0});
        if(down) buttons.Add(button);else buttons.Remove(button);
    }
    public void Wheel(int steps,bool horizontal=false)
    {
        Guard();Emit(new(){MouseFlags=horizontal?4096:2048,Data=checked(steps*120)});
    }
    public void Click(float x,float y,bool ctrl=false)
    {
        Move(x,y);
        if(!GetCursorPos(out var pos)||pos.X!=left+(int)x||pos.Y!=top+(int)y)
            throw new InvalidOperationException("Позиция курсора не подтверждена");
        if(ctrl) Key(17,true);
        try { Button(0,true);Button(0,false); }
        finally { if(ctrl) Key(17,false); }
    }
    void Cancel(){Aborted=true;Release();}
    public void Release()
    {
        foreach(int b in buttons.ToArray()) try {Button(b,false);} catch(InvalidOperationException){}
        foreach(int k in keys.ToArray()) try {Key(k,false);} catch(InvalidOperationException){}
        if(keys.Count+buttons.Count==0) target=0;
        else Aborted=true;
    }
    public void Reset(){Release();Aborted=target!=0;}
    public void Dispose(){timer.Dispose();lock(this)Release();}
}
