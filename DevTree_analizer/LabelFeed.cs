#nullable enable
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using System.Threading;

namespace Poe1LabelFeed;

// Both projects compile the same wire format. Single publisher, latest frame only.
// Stopwatch timestamps are machine-wide QPC ticks on Windows.
internal sealed record Entry(long Entity, long Element, uint Id, string Path, string? Text,
    float X, float Y, float Width, float Height);
internal sealed record Frame(long State, long Started, long Completed, int Width, int Height,
    long Hover, double Frequency, Entry[] Entries);

internal sealed class Channel : IDisposable
{
    private const int Capacity = 1024 * 1024;
    private readonly MemoryMappedFile file;
    private readonly MemoryMappedViewAccessor view;
    private readonly bool writer;
    internal long State { get; }

    internal Channel(long state, bool publish)
    {
        State = state;
        writer = publish;
        var name = $@"Local\PoE1Radar.Labels.v1.{state:X}";
        file = writer ? MemoryMappedFile.CreateOrOpen(name,Capacity)
            : MemoryMappedFile.OpenExisting(name,MemoryMappedFileRights.Read);
        try
        {
            view = file.CreateViewAccessor(0,Capacity,writer ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
        }
        catch { file.Dispose(); throw; }
    }

    internal void Publish(Frame frame)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > Capacity-16) throw new InvalidDataException("Label frame too large");
        view.Write(0,0L);
        Thread.MemoryBarrier();
        view.Write(8,bytes.Length);
        view.WriteArray(16,bytes,0,bytes.Length);
        Thread.MemoryBarrier();
        view.Write(0,frame.Completed);
    }

    internal Frame? Latest()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long stamp = view.ReadInt64(0);
            if (stamp == 0) continue;
            Thread.MemoryBarrier();
            int size = view.ReadInt32(8);
            if (size <= 0 || size > Capacity-16) continue;
            var bytes = new byte[size];
            if (view.ReadArray(16,bytes,0,size) != size) continue;
            Thread.MemoryBarrier();
            if (view.ReadInt64(0) != stamp) continue;
            var frame = JsonSerializer.Deserialize<Frame>(bytes);
            if (frame != null && frame.Completed == stamp && frame.State == State) return frame;
        }
        return null;
    }

    public void Dispose()
    {
        if (writer) view.Write(0,0L);
        view.Dispose();
        file.Dispose();
    }
}
