using System.Runtime.InteropServices;
using System.Text.Json;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Web;

// Only the local dashboard thread uses this cache. Never serve the UI tree or chat.
internal sealed class Poe1DeepStore
{
    string? player, revision;
    object? payload;
    long next;
    static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", ExactSpelling=true)]
    static extern int SHGetKnownFolderPath(in Guid folder,uint flags,IntPtr token,out IntPtr path);

    static string DirectoryPath()
    {
        int hr=SHGetKnownFolderPath(in Downloads,0,IntPtr.Zero,out var ptr);
        try
        {
            Marshal.ThrowExceptionForHR(hr);
            return Marshal.PtrToStringUni(ptr) ?? throw new IOException();
        }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    public object Get(Poe1Live.PanelSnapshot? snapshot,string? known)
    {
        if (snapshot?.PlayerRef is not string current) return new { status="Ожидание персонажа" };
        if (player!=current)
        {
            player=current;
            revision=null;
            payload=null;
            next=0;
        }
        if (Environment.TickCount64>=next)
        {
            next=Environment.TickCount64+4000;
            try
            {
                var files=new DirectoryInfo(DirectoryPath()).EnumerateFiles("poe1-exileapi-deep-*.json")
                    .Where(f=>(f.Attributes & FileAttributes.ReparsePoint)==0 && f.Length is >0 and <=33554432)
                    .OrderByDescending(f=>f.LastWriteTimeUtc).Take(5);
                foreach (var file in files)
                {
                    var version=$"{file.Name}-{file.Length}-{file.LastWriteTimeUtc.Ticks}";
                    if (revision==version) break;
                    try
                    {
                        using var stream=file.OpenRead();
                        using var doc=JsonDocument.Parse(stream);
                        var root=doc.RootElement;
                        if (root.GetProperty("schema").GetString()!="poe1-deep/1") continue;
                        var p=root.GetProperty("panels");
                        if (p.GetProperty("hidden").GetBoolean() || p.GetProperty("player").GetString()!=current) continue;
                        payload=new {
                            revision=version, player=current, started=p.GetProperty("started").Clone(),
                            details=p.GetProperty("details").Clone(), tabs=p.GetProperty("tabs").Clone(),
                            guildTabs=p.GetProperty("guildTabs").Clone(), truncated=p.GetProperty("truncated").GetBoolean()
                        };
                        revision=version;
                        break;
                    }
                    catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
            { return new { status="Нет доступа к папке загрузок" }; }
        }
        if (payload==null) return new { status="В пяти последних дампах нет открытых адресов этого персонажа" };
        if (known==revision) return new { unchanged=true };
        return payload;
    }
}
