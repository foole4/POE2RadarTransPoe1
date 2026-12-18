namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    // PoE1 Life.Vital carries a backlink to Life. Validate it before treating zero
    // as death. A failed read or a changed layout must leave HP unknown.
    Dot Monster(nint entity, Dot dot)
    {
        var table = Ptr(Ptr(entity + 8) + 0x28) + 0x28;
        var first = Ptr(table);
        long length = Ptr(table + 8) - first;
        if (first == 0 || length is <= 0 or > 4096 || length % 16 != 0) return dot;
        Span<byte> rows = stackalloc byte[(int)length];
        if (read(first, rows) != rows.Length) return dot;
        Span<byte> name = stackalloc byte[22];
        nint life = 0, magic = 0;
        for (int i = 0; i < rows.Length; i += 16)
        {
            var p = (nint)BitConverter.ToInt64(rows[i..]);
            if (p < 0x10000 || p >= 0x7FFFFFFFFFFF) continue;
            int n = read(p, name);
            int index = BitConverter.ToInt32(rows[(i+8)..]);
            if (n >= 5 && name.StartsWith("Life\0"u8)) life = Component(entity, index);
            if (n == name.Length && name.StartsWith("ObjectMagicProperties\0"u8)) magic = Component(entity, index);
            if (life != 0 && magic != 0) break;
        }
        if (magic != 0 && Ptr(magic + 8) == entity)
        {
            Span<byte> value = stackalloc byte[4];
            if (read(magic + 0x144, value) == 4 && BitConverter.ToInt32(value) is >= 0 and <= 3)
                dot = dot with { Rarity = ((Poe2Live.Rarity)BitConverter.ToInt32(value)).ToString() };
        }
        if (life == 0 || Ptr(life + 8) != entity) return dot;
        Span<byte> data = stackalloc byte[0x120];
        int size = read(life + 0x150, data);
        // First of the three consecutive vital records is health. Require the
        // second backlink at a known mana stride to reject arbitrary counters.
        for (int i = 0; i <= 0x80 && i + 0x60 <= size; i += 8)
        {
            if (BitConverter.ToInt64(data[(i+8)..]) != life ||
                (BitConverter.ToInt64(data[(i+0x58)..]) != life &&
                 (i+0x68 > size || BitConverter.ToInt64(data[(i+0x60)..]) != life))) continue;
            int max = BitConverter.ToInt32(data[(i+0x2c)..]), hp = BitConverter.ToInt32(data[(i+0x30)..]);
            if (max > 0 && hp >= 0 && hp <= max) return dot with { Hp = hp, MaxHp = max };
            break;
        }
        return dot;
    }
}
