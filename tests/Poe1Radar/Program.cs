using POE2Radar.Overlay.Web;
using System.Net.Http.Json;
using System.Net;
using System.Net.Sockets;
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
Put(area + 0xB10, 0x70000);
Put(area + 0xB18, 0x70000 + 2*56);
for (int i=0; i<2; i++)
{
    var path = $"Metadata/Terrain/BossArena.tdtx:0-y:{i}";
    Put(0x70008 + 56*i, 0x71000 + 256*i);
    Put(0x71008 + 256*i, 0x72000 + 256*i);
    Put(0x71018 + 256*i, path.Length);
    Encoding.Unicode.GetBytes(path).CopyTo(mem, 0x72000 + 256*i);
}
var f = live.Sample(1)!;
Check(f.Tiles.Count == 1 && f.Tiles[0].Path == "Metadata/Terrain/BossArena.tdt", "tile table and cluster normalization");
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

Check(f.Name == "The Forest Encampment", "area name fallback");
Put(0x14008, 0x16000);
Encoding.Unicode.GetBytes("The Den").CopyTo(mem, 0x16000);
Encoding.Unicode.GetBytes("1_2_2a\0").CopyTo(mem, 0x15000);
Check(live.Sample(900)!.Name == "The Den", "client area name");
var settings = new Poe1Settings();
Check(settings.Valid() && !settings.Show("Metadata/Misc/DoodadNoBlocking") &&
    (settings with { HideDoodads = false }).Show("Metadata/Misc/DoodadNoBlocking"), "decoration toggle");
Check(Poe1Settings.Category("Metadata/Monsters/Spider") == "monster" &&
    Poe1Settings.Category("Metadata/NPC/Yeena") == "npc" &&
    Poe1Settings.Category("Metadata/Chests/StrongBox") == "chest" &&
    Poe1Settings.Category("Metadata/MiscellaneousObjects/AreaTransition") == "transition", "entity categories");

Poe1Live.Dot Exit(int x, int y) => new("Metadata/MiscellaneousObjects/AreaTransition", new XY(x+.5f,y+.5f));
var router = new POE2Radar.Core.Pathfinding.Poe1ExitRouter();
var ground = Enumerable.Repeat((byte)1, 9 * 7).ToArray();
for (int y = 0; y < 6; y++) ground[y * 9 + 3] = 0;
var maze = f with
{
    Map = new Poe2Live.TerrainData(ground, 9, 7), Grid = new XY(2.5f, 1.5f),
    Objects = [new("Metadata/Waypoints/Waypoint", new XY(2,1)),
        new("Metadata/Portals/Portal",new XY(2,1))]
};
Check(router.Update(maze).Status == "searching", "ignore waypoints and portals");
maze = maze with { Objects = [Exit(4,1)] };
Check(router.Update(maze, 1).Status == "planning", "bounded incremental routing");
var detour = router.Update(maze);
Check(detour.Status == "ready" && detour.Distance == 12 && detour.Points.Any(p => p.Y == 6),
    "follow the passage around a wall");
maze = maze with { Objects = [Exit(2,5), Exit(2,5)] };
var shortest = router.Update(maze);
Check(shortest.Exits == 2 && shortest.Distance == 4 && shortest.Points[^1] == new POE2Radar.Core.Pathfinding.PathCell(2,5),
    "select shortest reachable route and deduplicate exits");
Check(router.Update(maze with { Objects = [], Grid = new XY(4.5f, 2.5f) }).Distance == 1,
    "remember unloaded exits and reroute after movement");
Check(router.Update(maze with { Grid = new XY(2.5f, 5.5f) }).Status == "arrived", "arrival");
Check(router.Update(maze with { Generation = maze.Generation+1, Objects = [] }).Status == "searching",
    "forget exits on zone change");
var corner = maze with { Grid = new XY(.5f,.5f), Objects = [Exit(1,1)],
    Map = new Poe2Live.TerrainData([1,0,0,1], 2, 2) };
Check(router.Update(corner).Status == "unreachable", "cannot cross a diagonal corner");
Check(router.Update(corner with { Map = new Poe2Live.TerrainData([1,1,1,0],2,2) }).Distance == 1,
    "stop beside blocked door");
Check(router.Update(corner with { Map = null }).Status == "noMap", "no stale path without terrain");

var nav = new POE2Radar.Core.Pathfinding.Poe1Goals();
var world = f with
{
    Grid = new XY(20,20),
    Map = new Poe2Live.TerrainData(Enumerable.Repeat((byte)1,10000).ToArray(),100,100),
    Objects = [],
    Tiles = [new("Metadata/Terrain/AreaTransitions/Door.tdt", new XY(80,20)),
        new("Metadata/Terrain/AreaTransitions/Door.tdt", new XY(10,60)),
        new("Metadata/Terrain/BossArena.tdt", new XY(70,70)),
        new("Metadata/Terrain/Bridge.tdt", new XY(40,50))]
};
var defaults = new Poe1Catalog(1, [new("tile","name","boss","Босс","boss")], new()).Compile();
var automatic = nav.Update(world, true, true, defaults);
Check(automatic.Count == 3 && automatic.Count(r => r.Kind == "exit") == 2 &&
    automatic.All(r=>r.Status=="ready" && r.Points[0].X==20 && r.Points[^1].X==r.X),
    "two exits and boss at entry with no entities");
var local = new POE2Radar.Core.Pathfinding.GoalRule(f.Code,true,"Bridge","Мост",false);
var matched = nav.Update(world, false, false, [local]);
Check(matched.Single().Label=="Мост" && matched[0].X==40, "custom tile pattern");
Check(nav.Update(world with { Code="next",Generation=2 },false,false,[local]).Count==0,
    "rules scoped to zone");
Check(nav.Update(world with { Generation=3,Tiles=[new("Metadata/Terrain/Bridge.tdt",new XY(75,30))] },
    false,false,[local]).Single().X==75,"resolve new instance coordinates");
var shared = local with {Zone="*",Tile=false,Pattern="Metadata/Chests/Box", Exact=true};
Check(nav.Update(world with { Objects = [new(shared.Pattern,new XY(18,20))] },
    false,false,[shared]).Single().Source=="object","global exact entity rule");
Check(nav.Update(corner, true, false, []).Single().Status=="unreachable","no diagonal corner cut for multiple routes");

const string togglePath = "Metadata/MiscellaneousObjects/AreaTransitionToggleable";
var loaded = world with { Objects = [new(togglePath, new XY(81.5f,21.5f))] };
var activeExit = nav.Update(loaded,true,false,[]).Single(r => r.Source == "object");
Check(activeExit.Path == togglePath && activeExit.NearbyTile == world.Tiles[0].Path,
    "preserve tile source when a live transition supersedes it");
Check(automatic.Single(r=>r.X==80).Path == world.Tiles[0].Path,
    "identify automatic exit before objects load");

var split = new byte[40*5];
for (int x = 0; x <= 8; x++) split[80+x] = 1;
split[90] = 1; // isolated pocket at the centre of the selected wall
const string wall = "Metadata/Terrain/Prison/Features/prison_wall_straight_hole_v01_01.tdt";
var prison = world with
{
    Grid = new XY(1.5f, 2.5f), Map = new Poe2Live.TerrainData(split,40,5),
    Tiles = [new(wall,new XY(10.5f,2.5f))]
};
var wallRule = local with { Pattern = wall, Exact = true };
Check(nav.Update(prison,false,false,[wallRule],1).Single().Status == "planning",
    "continue through alternative tile approaches on the next tick");
var approach = nav.Update(prison,false,false,[wallRule]).Single();
Check(approach.Status == "ready" && approach.Points[^1].X==8 && approach.Points[^1].Y==2,
    "approach wall from accessible side without crossing blocked cell");
Check(nav.Update(prison with { Tiles = [new(wall,new XY(32.5f,2.5f))] },
    false,false,[wallRule]).Single().Points[^1].X==8, "nearest reachable approach beyond 16 cells");
Check(nav.Update(prison with {Tiles=[]}, false,false,[wallRule]).Count==0,
    "absent tile does not report unreachable");

var directory = Directory.CreateTempSubdirectory("poe1-site-");
try
{
    using var portProbe = new TcpListener(IPAddress.Loopback, 0);
    portProbe.Start();
    var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
    portProbe.Stop();
    string settingsPath = Path.Combine(directory.FullName,"poe1.json");
    string bookPath = Path.Combine(directory.FullName,"Poe1Landmarks.json");
    File.WriteAllText(settingsPath, System.Text.Json.JsonSerializer.Serialize(new { goals = new[]{local,shared} },
        System.Text.Json.JsonSerializerOptions.Web));
    using (var server = new Poe1Server(directory.FullName, port))
    {
        server.Publish(f with { Route = shortest, Routes = automatic }, "Tracking", true);
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri(server.Url) };
        Check((await http.GetStringAsync("/")).Contains("Маркеры"), "embedded dashboard");
        var state = await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/state");
        Check(state.GetProperty("objects")[0].GetProperty("category").GetString() == "monster" &&
            state.GetProperty("mapOpen").GetBoolean(), "live dashboard state");
        Check(state.GetProperty("route").GetProperty("points")[1].GetProperty("y").GetInt32() == 5,
            "dashboard route geometry");
        string session = state.GetProperty("session").GetString()!;
        var tiles = await http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/tiles?id={session}-{f.Generation}");
        Check(tiles[0].GetProperty("path").GetString()==f.Tiles[0].Path &&
            state.GetProperty("routes").GetArrayLength()==3, "dashboard landmarks and multiple routes");
        var bits = await http.GetByteArrayAsync($"/api/terrain?id={session}-{f.Generation}");
        Check((bits[286 / 8] & (1 << (286 % 8))) != 0, "packed dashboard geometry");
        Task<HttpResponseMessage> Post(Poe1Settings value) => http.PostAsync("/api/settings",
            new StringContent(System.Text.Json.JsonSerializer.Serialize(value, System.Text.Json.JsonSerializerOptions.Web),
                Encoding.UTF8, "application/json"));
        Check((await Post(settings)).StatusCode == HttpStatusCode.Forbidden, "reject missing origin");
        http.DefaultRequestHeaders.Add("Origin", server.Url.TrimEnd('/'));
        Check((await Post(settings with { Scale = 50 })).StatusCode == HttpStatusCode.BadRequest,
            "reject extreme scale");
        Check(File.Exists(bookPath) && File.Exists(settingsPath+".before-catalog") &&
            server.Goals.Contains(local) && server.Goals.Contains(shared), "migrate and back up legacy goals");
        var waypoint = server.Goals.Single(r => r.Pattern == "waypoint");
        Check(waypoint.Matches("Metadata/Terrain/Forest/WayPoint_01.tdt") &&
            !waypoint.Matches("Metadata/Terrain/Waypoint/Stone.tdt"), "case-insensitive filename only");
        var personal = local with {Pattern="boss",Label="Арена",FileNameOnly=true};
        Check(nav.Update(world,false,true,[..server.Goals,personal]).Any(g=>g.Label=="Арена"),
            "local rule overrides global tile");
        var response = await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/landmarks");
        var book = System.Text.Json.JsonSerializer.Deserialize<Poe1Catalog>(response.GetProperty("data"),
            System.Text.Json.JsonSerializerOptions.Web)!;
        var revision = response.GetProperty("revision").GetString()!;
        Task<HttpResponseMessage> SaveBook(Poe1Catalog value, string rev)
        {
            var request = new HttpRequestMessage(HttpMethod.Post,"/api/landmarks");
            request.Headers.Add("X-Catalog-Revision",rev);
            request.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(value,
                System.Text.Json.JsonSerializerOptions.Web),Encoding.UTF8,"application/json");
            return http.SendAsync(request);
        }
        var invalid = book with { Global = [..book.Global, book.Global[0]] };
        Check((await SaveBook(invalid,revision)).StatusCode == HttpStatusCode.BadRequest,
            "reject duplicate in same scope");
        var changed = book with { Global = book.Global.Where(r=>r.Pattern!="boss")
            .Select(r=>r.Pattern=="waypoint"?r with { Label="Маяк" }:r).ToArray() };
        changed.Zones.Add("1_1_7_1",[new("tile","name","hole","Дыра")]);
        Check((await SaveBook(changed,revision)).IsSuccessStatusCode && server.Goals.Any(r=>r.Label=="Маяк")
            && server.Goals.Any(r=>r.Zone=="1_1_7_1"),"rename global and add zone");
        Check(!nav.Update(world,true,true,server.Goals).Any(g=>g.Kind=="boss"),
            "deleted boss rule no longer produces tile routes");
        Check((await SaveBook(book,revision)).StatusCode == HttpStatusCode.Conflict,
            "reject stale catalog write");
        settings.Styles["monster"] = new("#445566", 7, false);
        Check((await Post(settings)).IsSuccessStatusCode &&
            !server.Settings.Show("Metadata/Monsters/Test"), "apply settings");
    }
    using var restored = new Poe1Server(directory.FullName, port);
    Check(restored.Goals.Contains(shared) && restored.Goals.Contains(local) &&
        restored.Goals.All(r=>r.Pattern!="boss") && restored.Goals.Any(r=>r.Label=="Маяк") &&
        File.Exists(bookPath+".bak"),"persist separate catalog without restoring deleted defaults");
    Check(restored.Settings.Styles["monster"] == settings.Styles["monster"], "restore settings");
}
finally { directory.Delete(true); }

var toggle = new POE2Radar.Overlay.Poe1MapToggle();
toggle.Update(true, false, false, false);
Check(toggle.Update(true, true, false, false) && !toggle.Update(true, true, false, false) && toggle.Open,
    "single Tab edge while held");
toggle.Update(true, false, false, false);
toggle.Update(true, true, false, true);
toggle.Update(false, false, false, false);
toggle.Update(true, true, false, false);
Check(toggle.Open, "Alt+Tab and focus change ignored");
toggle.Update(true, false, false, false);
Check(toggle.Update(true, false, true, false) && !toggle.Open, "manual F8 sync");
