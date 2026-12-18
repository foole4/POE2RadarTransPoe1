#if POE1_OCR
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using NativeApi = POE2Radar.Overlay.Native.OverlayNative;
using POE2Radar.Core.Game;
using Label = POE2Radar.Core.Game.Poe1Live.ScreenLabel;

namespace POE2Radar.Overlay.Plugins;

// A separate local source of rectangles when the game's ground-label layout changes.
// Only recognized lines matching objects in the current area leave this class.
internal sealed class Poe1TextReader
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint dest,int x,int y,int w,int h,nint src,int sx,int sy,uint rasterOp);

    sealed record Scan(long Time, Label[] Labels, string Detail);
    sealed record Target(string Path, bool Loot, int Count);
    Task<Scan>? pending;
    long next, serial, lastTime;
    Label[] current = [];
    (nint Window, uint Zone, int Width, int Height) context;
    bool discard;
    public string Status { get; private set; } = "OCR · ожидание";

    public void Reset()
    {
        context = default;
        current = [];
        next = lastTime = 0;
        discard = pending != null;
        Status = "OCR · ожидание";
    }

    static string Key(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    static Dictionary<string,Target> Targets(Poe1Live.Frame frame)
    {
        var targets = new Dictionary<string,Target>();
        foreach (var dot in frame.Objects)
        {
            string? name = dot.Item?.BaseName ?? dot.Item?.ReferenceName;
            bool loot = dot.Item != null;
            if (!loot && dot.Path.EndsWith("/Waypoint",StringComparison.OrdinalIgnoreCase)) name = "Waypoint";
            if (!loot && dot.Path.StartsWith("Metadata/NPC",StringComparison.OrdinalIgnoreCase))
                name = Path.GetFileName(dot.Path);
            if (name == null) continue;
            var key = Key(name);
            if (key.Length < 3) continue;
            targets.TryGetValue(key,out var old);
            targets[key] = new(dot.Item?.Metadata ?? dot.Path,loot,(old?.Count ?? 0)+1);
        }
        return targets;
    }

    public Label[] Update(nint hwnd, Poe1Live.Frame frame, int width, int height)
    {
        var now = Environment.TickCount64;
        if (context != (hwnd,frame.Generation,width,height))
        {
            Reset();
            context = (hwnd,frame.Generation,width,height);
        }
        var targets = Targets(frame);
        if (pending is { IsCompleted:true })
        {
            var scan = pending.GetAwaiter().GetResult();
            pending = null;
            if (!discard && now-scan.Time <= 900)
            {
                var previous = current.ToList();
                var fresh = new List<Label>();
                foreach (var label in scan.Labels)
                {
                    if (!targets.TryGetValue(Key(label.Text!),out var target) || label.Loot != target.Loot) continue;
                    var same = previous.FirstOrDefault(l => l.Path==label.Path && l.Text==label.Text &&
                        Math.Abs(l.X-label.X)<=3 && Math.Abs(l.Y-label.Y)<=3 &&
                        Math.Abs(l.Width-label.Width)<=5 && Math.Abs(l.Height-label.Height)<=5);
                    if (same != null) previous.Remove(same);
                    long id = same?.Entity ?? --serial;
                    fresh.Add(label with { Entity=id, Element=id, Captured=scan.Time,
                        Confirmed=same!=null && scan.Time>lastTime && scan.Time-lastTime<=700 });
                }
                current=fresh.ToArray();
                lastTime=scan.Time;
                Status=scan.Detail+$" · рамок {current.Length} · устойчивых {current.Count(l=>l.Confirmed)}";
            }
            else if (!discard) Status="OCR · кадр устарел";
            discard=false;
        }
        if (now-lastTime>700) current=[];
        if (pending==null && now>=next)
        {
            next=now+180;
            if (targets.Count==0) Status="OCR · нет известных имён для сопоставления";
            else pending=Task.Run(()=>Recognize(hwnd,width,height,targets));
        }
        return current.Where(l=>targets.ContainsKey(Key(l.Text!))).ToArray();
    }

    static async Task<Scan> Recognize(nint hwnd,int width,int height,Dictionary<string,Target> targets)
    {
        long time=Environment.TickCount64;
        try
        {
            if (GetForegroundWindow()!=hwnd) return new(time,[],"OCR · окно неактивно");
            var english=OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(l=>l.LanguageTag.StartsWith("en-",StringComparison.OrdinalIgnoreCase));
            var engine=english==null ? OcrEngine.TryCreateFromUserProfileLanguages() : OcrEngine.TryCreateFromLanguage(english);
            if (engine==null) return new(time,[],"OCR · нет установленного языка распознавания Windows");
            if (width>OcrEngine.MaxImageDimension || height>OcrEngine.MaxImageDimension)
                return new(time,[],"OCR · слишком большое разрешение окна");
            var pixels=Capture(hwnd,width,height);
            if (pixels==null || GetForegroundWindow()!=hwnd) return new(time,[],"OCR · окно недоступно или чёрный кадр");
            using var writer=new DataWriter();
            writer.WriteBytes(pixels);
            using var bitmap=SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(),BitmapPixelFormat.Bgra8,
                width,height,BitmapAlphaMode.Ignore);
            var result=await engine.RecognizeAsync(bitmap);
            var labels=new List<Label>();
            foreach (var line in result.Lines)
            {
                var words=line.Words;
                if (words.Count==0 || !targets.TryGetValue(Key(line.Text),out var target)) continue;
                float x=(float)words.Min(w=>w.BoundingRect.X), y=(float)words.Min(w=>w.BoundingRect.Y);
                float right=(float)words.Max(w=>w.BoundingRect.X+w.BoundingRect.Width), bottom=(float)words.Max(w=>w.BoundingRect.Y+w.BoundingRect.Height);
                if (x<width*.05 || right>width*.95 || y<height*.06 || bottom>height*.91 || bottom-y<6 || bottom-y>height*.07) continue;
                labels.Add(new(target.Path,target.Loot,x,y,right-x,bottom-y){Text=line.Text,Source="OCR"});
            }
            // Suppress ambiguous matches (for example the same name in a menu).
            var valid=labels.GroupBy(l=>Key(l.Text!)).Where(g=>g.Count()<=targets[g.Key].Count).SelectMany(g=>g).ToArray();
            return new(time,valid,$"OCR {engine.RecognizerLanguage.LanguageTag} · строк {result.Lines.Count} · совпадений {labels.Count}");
        }
        catch (Exception ex) { return new(time,[],$"OCR · ошибка {ex.GetType().Name} 0x{ex.HResult:X8}"); }
    }

    static byte[]? Capture(nint hwnd,int width,int height)
    {
        if (width<64 || height<64) return null;
        var source=NativeApi.GetDC(hwnd);
        if (source==0) return null;
        nint dc=0,dib=0,old=0;
        try
        {
            dc=NativeApi.CreateCompatibleDC(source);
            if (dc==0) return null;
            var bmi=new NativeApi.BITMAPINFO { bmiHeader=new NativeApi.BITMAPINFOHEADER {
                biSize=(uint)Marshal.SizeOf<NativeApi.BITMAPINFOHEADER>(),biWidth=width,biHeight=-height,biPlanes=1,biBitCount=32 }};
            dib=NativeApi.CreateDIBSection(dc,ref bmi,NativeApi.DIB_RGB_COLORS,out var bits,0,0);
            if (dib==0 || bits==0) return null;
            old=NativeApi.SelectObject(dc,dib);
            if (old==0 || !BitBlt(dc,0,0,width,height,source,0,0,0x00CC0020)) return null;
            NativeApi.GdiFlush();
            var pixels=new byte[checked(width*height*4)];
            Marshal.Copy(bits,pixels,0,pixels.Length);
            for (int i=0;i<pixels.Length;i+=64)
                if (pixels[i]>30 || pixels[i+1]>30 || pixels[i+2]>30) return pixels;
            return null;
        }
        finally
        {
            if (old!=0) NativeApi.SelectObject(dc,old);
            if (dib!=0) NativeApi.DeleteObject(dib);
            if (dc!=0) NativeApi.DeleteDC(dc);
            NativeApi.ReleaseDC(hwnd,source);
        }
    }
}
#endif
