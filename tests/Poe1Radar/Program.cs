using POE2Radar.Core.Game;
using System.Text;
using XY = System.Numerics.Vector2;

// Synthetic address space; no game or Windows APIs needed.
var mem = new byte[0xA0000];
const int area = 0x20000, player = 0x30000, monster = 0x40000;
int Read(nint address, Span<byte> bytes)
{
    if (address < 0 || address > mem.Length - bytes.Length) return 0;
    mem.AsSpan((int)address, bytes.Length).CopyTo(bytes);
    return bytes.Length;
}
void Put(int address, long value) => BitConverter.TryWriteBytes(mem.AsSpan(address), value);
void Position(int address, float x, float y)
{
    BitConverter.TryWriteBytes(mem.AsSpan(address), x * Poe2.WorldToGridRatio);
    BitConverter.TryWriteBytes(mem.AsSpan(address + 4), y * Poe2.WorldToGridRatio);
}
void Entity(int p, string path)
{
    Put(p + 8, p + 0x100);
    Put(p + 0x108, p + 0x200);
    Put(p + 0x118, path.Length);
    Encoding.Unicode.GetBytes(path).CopyTo(mem, p + 0x200);
    Put(p + 16, p + 0x400);
    Put(p + 24, p + 0x460);
    Put(p + 0x400, p + 0x1000);
    Put(p + 0x450, p + 0x2000);
}
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}
var live = new Poe1Live(Read, 0x10000 - Poe1Live.Slot);
Check(live.Sample(0) == null, "missing root");
Put(0x10000, 0x11000);
Put(0x11010, 0x12000);
Put(0x12000, 0x13000);
Put(0x13218, area);
Put(area + 0x980, player);
Put(area + 0xC0, 0x14000);
Put(0x14000, 0x15000);
Encoding.Unicode.GetBytes("1_2_town").CopyTo(mem, 0x15000);
Entity(player, "Metadata/Characters/Dex/Dex");
Entity(monster, "Metadata/Monsters/Test");
Position(player + 0x12B8, 10.5f, 12.5f);
Position(player + 0x2120, 10.5f, 12.5f);
Position(monster + 0x12B8, 15.5f, 19.5f);

Put(area + 0xA00, 0x50000);
Put(area + 0xA08, 2);
mem[0x50019] = 1;
Put(0x50008, 0x51000);
Put(0x51000, 0x50000);
Put(0x51010, 0x52000);
Put(0x51028, player);
Put(0x52000, 0x50000);
Put(0x52010, 0x50000);
Put(0x52028, monster);

Put(area + 0xB00, 1);
Put(area + 0xB08, 2);
Put(area + 0xB80, 0x60000);
Put(area + 0xB88, 0x60000 + 12 * 46);
Put(area + 0xB90, 0x60000 + 12 * 46);
mem[0x60000 + 12 * 12 + 5] = 0x01;
mem[0x60000 + 12 * 19 + 7] = 0xF0;
var f = live.Sample(1)!;
Check(f.Code == "1_2_town" && XY.Distance(f.Grid, new(10.5f,12.5f)) < .01f, "player and area");
Check(f.Objects.Count == 1 && f.Objects[0].Grid is { } p && XY.Distance(p, new(15.5f,19.5f)) < .01f, "tree and marker");
Check(f.Map is { Width: 23, Height: 46 } grid && grid.Walkable[12*23+10] == 1 &&
    grid.Walkable[19*23+15] == 1 && grid.Walkable[19*23+14] == 0, "packed odd-width terrain");
Put(0x52010, 0x51000);
Check(live.Sample(501)!.TreeOffset == 0, "reject cyclic tree");
Position(player + 0x2120, 30, 30);
Check(live.Sample(600) == null, "reject conflicting coordinates");
Position(player + 0x2120, 10.5f, 12.5f);
Encoding.Unicode.GetBytes("1_2_2\0").CopyTo(mem, 0x15000);
Put(area + 0xB88, 0);
Check(live.Sample(700) is { Map: null, Objects.Count: 0, Code: "1_2_2" }, "discard stale zone data");

var playerGrid = new XY(286.5f, 580.5f);
var center = new XY(192, 260);
var iso = POE2Radar.Core.Pathfinding.MapProjection.PanelTransform(playerGrid, center, 2);
Check(XY.Distance(XY.Transform(playerGrid, iso), center) < .001f, "isometric player centered");
var right = XY.Transform(playerGrid + new XY(10, -10), iso);
var up = XY.Transform(playerGrid + new XY(10, 10), iso);
Check(right.X > center.X && Math.Abs(right.Y - center.Y) < .001f &&
    up.Y < center.Y && Math.Abs(up.X - center.X) < .001f, "isometric map axes");
var flat = POE2Radar.Core.Pathfinding.MapProjection.PanelTransform(playerGrid, center, 2, topDown: true);
Check(XY.Transform(playerGrid + new XY(3, 4), flat) == center + new XY(6, 8), "legacy top-down axes");
