namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record GroundItem(string? Metadata, string? BaseName, string? Icon, string Status)
    {
        public string? ArtKey => Icon == null ? null : Path.GetFileNameWithoutExtension(Icon);
        public string Display => (BaseName, ArtKey) switch
        {
            (string name, string key) when !name.Equals(key, StringComparison.OrdinalIgnoreCase) => $"{name} · {key}",
            _ => BaseName ?? ArtKey ?? Path.GetFileName(Metadata) ?? "WorldItem"
        };
    }

    // Resolve component names on the item itself, not in the WorldItem wrapper.
    nint NamedComponent(nint entity, ReadOnlySpan<byte> expected)
    {
        var table = Ptr(Ptr(entity + 8) + 0x28) + 0x28;
        var first = Ptr(table);
        long size = Ptr(table + 8) - first;
        if (first == 0 || size is <= 0 or > 4096 || size % 16 != 0) return 0;
        Span<byte> rows = stackalloc byte[(int)size];
        if (read(first,rows) != size) return 0;
        Span<byte> name = stackalloc byte[expected.Length];
        for (int i = 0; i < rows.Length; i += 16)
        {
            var p = (nint)BitConverter.ToInt64(rows[i..]);
            if (p < 0x10000 || p >= 0x7FFFFFFFFFFF || read(p,name) != name.Length || !name.SequenceEqual(expected)) continue;
            return Component(entity,BitConverter.ToInt32(rows[(i+8)..]));
        }
        return 0;
    }

    GroundItem ReadGroundItem(nint entity)
    {
        var world = NamedComponent(entity,"WorldItem\0"u8);
        if (world == 0) return new(null,null,null,"Нет компонента WorldItem");
        foreach (int offset in new[] { 0x20, 0x28 })
        {
            var item = Ptr(world + offset);
            if (item == 0 || item == entity) continue;
            var path = Metadata(item);
            if (!path.StartsWith("Metadata/Items/",StringComparison.OrdinalIgnoreCase) ||
                path.Any(char.IsControl) || path.Contains('�')) continue;

            var render = NamedComponent(item,"RenderItem\0"u8);
            var baseComponent = NamedComponent(item,"Base\0"u8);
            var row = Ptr(baseComponent + 0x10);
            string? name = Text(Ptr(row + 0x30),96).Trim();
            if (name.Length is < 1 or >= 96 || !name.Any(char.IsLetter) ||
                name.Any(char.IsControl) || name.IndexOfAny(['/','\\','�']) >= 0) name = null;

            string? art = Text(Ptr(render + 0x28),256).Replace('\\','/').Trim();
            if (!art.StartsWith("Art/2DItems/",StringComparison.OrdinalIgnoreCase) ||
                art.Length >= 256 || art.EndsWith('/') || art.Contains('�') || art.Any(char.IsControl)) art = null;
            if (Ptr(world + offset) != item) break;
            return new(path,name,art,$"Item +{offset:X} · Base {(baseComponent==0?"—":"✓")} · RenderItem {(render==0?"—":"✓")}");
        }
        return new(null,null,null,"Не прочитан вложенный предмет");
    }
}
