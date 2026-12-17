using Vector2 = System.Numerics.Vector2;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

// Candidates from three zones in a single Steam session. Never patch the overlay's offsets.
internal sealed class Poe1Probe(MemoryReader reader)
{
    const int SlotRva = 0x46421C0, Current = 0x10, Area = 0x218, Info = 0xC0, Character = 0x980;
    readonly record struct Zone(nint State, nint Instance, nint Entity, string Code, string Metadata);
    readonly record struct Field(int Index, nint Component, int Offset);

    nint Ptr(nint address) => address >= 0x10000 && reader.TryReadStruct<nint>(address, out var p)
        && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;

    Zone? Resolve()
    {
        var game = reader.Process;
        var root = game.MainModuleSize >= SlotRva + 8 ? Ptr(game.MainModuleBase + SlotRva) : 0;
        var state = Ptr(Ptr(root + Current));
        var area = Ptr(state + Area);
        var info = Ptr(Ptr(area + Info));
        var code = info == 0 ? "" : reader.ReadStringUtf16(info, 64);
        var entity = Ptr(area + Character);
        var details = Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        var meta = details == 0 ? "" : Recovery.ReadStdWString(reader, details + Poe2.EntityDetails.Name);
        Console.WriteLine($"GameState=0x{root:X} State=0x{state:X} Area=0x{area:X} CodePtr=0x{info:X} Entity=0x{entity:X}");
        if (code.Length is < 3 or >= 64 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            Console.WriteLine("Invalid area code or broken state chain.");
            return null;
        }
        Console.WriteLine($"Area code: {code}");
        if (!meta.StartsWith("Metadata/Characters/", StringComparison.Ordinal))
        {
            Console.WriteLine("No character metadata at the candidate offset.");
            return null;
        }
        Console.WriteLine($"Character candidate: {meta}");
        return new(state, area, entity, code, meta);
    }

    // Compare the same component addresses across samples. Only log matching pairs.
    Dictionary<Field, Vector2> Capture(nint entity)
    {
        var fields = new Dictionary<Field, Vector2>();
        var list = entity + Poe2.Entity.ComponentList;
        var start = Ptr(list);
        var size = Ptr(list + 8) - start;
        if (start == 0 || size <= 0 || size > 128 * 8 || size % 8 != 0)
        {
            Console.WriteLine("Unrecognized component vector.");
            return fields;
        }
        var bytes = new byte[0x300];
        for (int i = 0; i < size / 8; i++)
        {
            var component = Ptr(start + i * 8);
            if (component == 0) continue;
            int count = reader.TryReadBytes(component, bytes);
            for (int off = 0; off + 8 <= count; off += 4)
            {
                float x = BitConverter.ToSingle(bytes, off), y = BitConverter.ToSingle(bytes, off + 4);
                if (x is > 1 and < 100000 && y is > 1 and < 100000)
                    fields[new(i, component, off)] = new(x, y);
            }
        }
        Console.WriteLine($"Components: {size / 8}, possible float pairs: {fields.Count}");
        return fields;
    }

    public static int Run(MemoryReader reader, TextWriter terminal)
    {
        var probe = new Poe1Probe(reader);
        Console.WriteLine($"PoE1 v2: module+0x{SlotRva:X}, state+0x{Area:X}, info+0x{Info:X}, character+0x{Character:X}");
        if (probe.Resolve() is not { } zone)
        {
            terminal.WriteLine("Profile mismatch. Searching for replacement offsets; inspect the log.");
            var status = Recovery.Run(reader.Process, reader, deep: false, rootOnly: false);
            Console.WriteLine($"Recovery exit: {status}. New candidates require verification.");
            return 1;
        }
        terminal.WriteLine($"Area: {zone.Code} | {zone.Metadata}");
        var first = probe.Capture(zone.Entity);
        if (first.Count == 0)
        {
            terminal.WriteLine("No coordinate candidates. See component diagnostics in the log.");
            return 1;
        }
        Thread.Sleep(1000);
        var idle = probe.Capture(zone.Entity);
        if (probe.Resolve() != zone) return Changed();

        var samples = new List<Dictionary<Field, Vector2>> { first, idle };
        foreach (var direction in new[] { "one direction", "a different direction" })
        {
            terminal.WriteLine($"Walk several steps in {direction} without changing zones. Stop, then press Enter here.");
            if (Console.ReadLine() is null) return 2;
            if (probe.Resolve() != zone) return Changed();
            samples.Add(probe.Capture(zone.Entity));
            if (probe.Resolve() != zone) return Changed();
        }

        int matches = 0;
        foreach (var (field, a) in first)
        {
            if (!idle.TryGetValue(field, out var b) || !samples[2].TryGetValue(field, out var c) ||
                !samples[3].TryGetValue(field, out var d) || !TracksMovement(a, b, c, d)) continue;
            var line = $"Candidate component[{field.Index}]+0x{field.Offset:X}: {b} -> {c} -> {d}";
            Console.WriteLine(line);
            if (++matches <= 5) terminal.WriteLine(line);
        }
        var summary = $"Movement candidates: {matches}. Positions and local player identity are unverified.";
        Console.WriteLine(summary);
        terminal.WriteLine(summary);
        return matches > 0 ? 0 : 1;

        int Changed()
        {
            const string message = "Zone or character changed. Discarding samples; retry in one zone.";
            Console.WriteLine(message);
            terminal.WriteLine(message);
            return 1;
        }
    }

    internal static bool TracksMovement(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
        => Vector2.Distance(a, b) < 0.1f && Vector2.Distance(b, c) > 2 && Vector2.Distance(c, d) > 2
            && Math.Abs(b.X - c.X) + Math.Abs(c.X - d.X) > 1
            && Math.Abs(b.Y - c.Y) + Math.Abs(c.Y - d.Y) > 1;
}
