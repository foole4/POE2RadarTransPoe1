using System.Net;
using System.Text.Json;
using POE2Radar.Core.Game;
using XY = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Web;

// Only the render loop reads the game. HTTP requests get a complete, immutable frame.
public sealed class Poe1Server : IDisposable
{
    sealed record Snapshot(Poe1Live.Frame? Frame, string Status, bool MapOpen, string PluginStatus, Poe1Live.ScreenLabel[] Labels, Poe1Live.ScreenLabel[] OffscreenLabels);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    static readonly string Page = ReadPage("Poe1.html"), PluginPage = ReadPage("Poe1Plugins.html"), PanelsPage = ReadPage("Poe1Panels.html");
    static readonly Lazy<string> AffixData=new(()=>ReadPage("Poe1Affixes.json"));
    static string ReadPage(string name)
    {
        using var reader = new StreamReader(typeof(Poe1Server).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    readonly HttpListener listener = new();
    readonly string file;
    readonly Poe1CatalogStore catalog;
    public IReadOnlyList<POE2Radar.Core.Pathfinding.GoalRule> Goals => catalog.Rules;
    readonly string origin;
    readonly string session = Guid.NewGuid().ToString("N");
    public volatile Poe1Live.PanelSnapshot? Panels;
    volatile Snapshot snapshot = new(null, "Waiting", false, "", [], []);
    volatile Poe1Settings settings = new();
    public volatile string MoveStatus = "Ожидание F9";
    public Poe1Settings Settings => settings;
    public string Url => origin + "/";

    public Poe1Server(string directory, int port = 7777, string? catalogDirectory = null)
    {
        file = Path.Combine(directory, "poe1.json");
        try { catalog = new(catalogDirectory ?? directory, file); }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Invalid legacy settings in {directory}. " +
                "Check poe1.json. Files were not overwritten.", e);
        }
        origin = $"http://localhost:{port}";
        listener.Prefixes.Add(Url);
        if (!File.Exists(file)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Poe1Settings>(File.ReadAllText(file), Json);
            if (loaded?.Valid() == true) settings = loaded with { ExploreInput = false };
            else Console.Error.WriteLine($"Invalid settings: {file}");
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
        }
    }

    public void Publish(Poe1Live.Frame? frame, string status, bool mapOpen, string pluginStatus = "", Poe1Live.ScreenLabel[]? labels = null, Poe1Live.ScreenLabel[]? offscreenLabels = null)
        => snapshot = new(frame, status, mapOpen, pluginStatus, labels ?? [], offscreenLabels ?? []);

    public void Start()
    {
        listener.Start();
        new Thread(Loop) { IsBackground = true, Name = "PoE1.Dashboard" }.Start();
    }

    void Loop()
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = listener.GetContext(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { break; }
            try { Handle(ctx); }
            catch (JsonException) { ApiServer.TryWrite(ctx, 400, "{}"); }
            catch (Exception e)
            {
                Console.Error.WriteLine(e.Message);
                ApiServer.TryWrite(ctx, 500, "{}");
            }
        }
    }

    void Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        string? path = req.Url?.AbsolutePath;
        void Send(object data) => ApiServer.Write(ctx, 200, JsonSerializer.Serialize(data, Json));
        if (req.RemoteEndPoint == null || !IPAddress.IsLoopback(req.RemoteEndPoint.Address) ||
            !string.Equals("http://" + req.UserHostName, origin, StringComparison.OrdinalIgnoreCase))
        {
            ApiServer.Write(ctx, 403, "{}");
            return;
        }
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (req.HttpMethod == "POST" && path is "/api/settings" or "/api/landmarks" or "/api/plugins" or "/api/panels" or "/api/platform")
        {
            if (req.Headers["Origin"] != origin || req.ContentType?.Split(';')[0] != "application/json" ||
                req.ContentLength64 < 1 || req.ContentLength64 > (path == "/api/landmarks" ? 8388608 : 1048576))
            {
                ApiServer.Write(ctx, 403, "{}");
                return;
            }
            if (path == "/api/landmarks")
            {
                var data = JsonSerializer.Deserialize<Poe1Catalog>(req.InputStream, Json) ?? throw new JsonException();
                if (!catalog.Replace(req.Headers["X-Catalog-Revision"], data))
                {
                    ApiServer.Write(ctx, 409, "{}");
                    return;
                }
                Send(new { catalog.Revision, catalog.Data });
                return;
            }
            // Each page owns its settings, so an older map tab cannot undo plug-in changes.
            Poe1Settings next;
            if (path == "/api/platform")
            {
                var options = JsonSerializer.Deserialize<Platform.PlatformOptions>(req.InputStream,Json) ?? throw new JsonException();
                next = settings with { Platform=options };
            }
            else if (path == "/api/panels")
            {
                var options = JsonSerializer.Deserialize<Poe1PanelOptions>(req.InputStream, Json) ?? throw new JsonException();
                next = settings with { Panels = options };
            }
            else if (path == "/api/plugins")
            {
                var options = JsonSerializer.Deserialize<Poe1PluginOptions>(req.InputStream, Json) ?? throw new JsonException();
                next = settings with { Plugins = options };
            }
            else
            {
                var submitted = JsonSerializer.Deserialize<Poe1Settings>(req.InputStream, Json) ?? throw new JsonException();
                next = submitted with { Platform=settings.Platform, Plugins = settings.Plugins, Panels = settings.Panels };
            }
            if (!next.Valid()) { ApiServer.Write(ctx, 400, "{}"); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(next, Json));
            File.Move(file + ".tmp", file, true);
            settings = next;
            Send(next);
            return;
        }
        if (req.HttpMethod != "GET") { ApiServer.Write(ctx, 405, "{}"); return; }
        var view = snapshot;
        var frame = view.Frame;
        var prefs = settings;
        switch (path)
        {
            case "/platform": ApiServer.WriteHtml(ctx, ReadPage("Platform.html")); break;
            case "/api/platform": Send(new { options=prefs.Platform, status=MoveStatus,
                frame?.Name,frame?.InstanceId,frame?.AreaHash, frame?.TreeOffset,frame?.GridOffset,
                x=frame?.Grid.X,y=frame?.Grid.Y,objects=frame?.Objects.Count,labels=view.Labels.Length,
                panels=Panels?.Status,visited=frame?.Exploration?.Visited,total=frame?.Exploration?.Total });break;
            case "/api/affixes": ApiServer.Write(ctx,200,AffixData.Value); break;
            case "/panels": ApiServer.WriteHtml(ctx, PanelsPage); break;
            case "/api/panels": Send(new { options = prefs.Panels, snapshot = Panels }); break;
            case "/plugins": ApiServer.WriteHtml(ctx, PluginPage); break;
            case "/api/plugins":
                Send(new
                {
                    prefs.Plugins, view.PluginStatus, view.Labels, view.OffscreenLabels,
                    nearby = frame?.Objects.Where(o => o.Item != null || Poe1Settings.Category(o.Path) is "transition" or "npc" or "chest")
                        .Select(o => new { o.Path, o.DisplayName, o.Item, gridX = o.Grid?.X, gridY = o.Grid?.Y,
                            distance = o.Grid is { } p ? XY.Distance(frame.Grid,p) : (float?)null })
                        .OrderBy(o => o.distance ?? float.MaxValue)
                });
                break;
            case "/": ApiServer.WriteHtml(ctx, Page); break;
            case "/api/landmarks": Send(new { catalog.Revision, catalog.Data }); break;
            case "/api/settings": Send(prefs); break;
            case "/api/defaults": Send(new Poe1Settings()); break;
            case "/state":
                Send(new
                {
                    session, view.Status, view.MapOpen, frame?.Code, frame?.Name, frame?.Generation, frame?.Route,
                    frame?.Routes, frame?.Exploration, moveStatus = MoveStatus, rooms = frame?.Rooms, frame?.TileStatus, tileCount = frame?.Tiles.Count,
                    frame?.InstanceId, frame?.AreaHash, worldX=frame?.World.X, worldY=frame?.World.Y,
                    x = frame?.Grid.X, y = frame?.Grid.Y, width = frame?.Map?.Width, height = frame?.Map?.Height,
                    tree = frame?.TreeOffset, gridVector = frame?.GridOffset,
                    exits = frame?.KnownExits.Select(d => new { d.Path, x = d.Grid?.X, y = d.Grid?.Y }),
                    objects = frame?.Objects.Select(d => new
                    {
                        d.Path, d.Item, d.DisplayName, d.Rarity, d.Hp, d.MaxHp, category = Poe1Settings.Category(d.Path), visible = prefs.Show(d),
                        worldX=d.World?.X, worldY=d.World?.Y, x = d.Grid?.X, y = d.Grid?.Y,
                        distance = d.Grid is { } p ? XY.Distance(p, frame.Grid) : (float?)null
                    })
                });
                break;
            case "/api/map-dump":
                if (frame?.Map is not { } terrain || req.QueryString["id"] != $"{session}-{frame.Generation}")
                {
                    ApiServer.Write(ctx,409,"{}");
                    break;
                }
                static object Location(Poe1Live.Dot d) => new { d.Path, x = d.Grid?.X, y = d.Grid?.Y };
                var paths = frame.RawTiles.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                var indexes = paths.Select((p,i) => (p,i)).ToDictionary(pair => pair.p, pair => pair.i);
                Send(new
                {
                    schema = "poe1-map-v1", exportedUtc = DateTimeOffset.UtcNow,
                    instance = $"{session}-{frame.Generation}", frame.Code, frame.Name,
                    player = new { x = frame.Grid.X, y = frame.Grid.Y, nearBoss = req.QueryString["boss"] == "1" },
                    terrain = new { terrain.Width, terrain.Height, bytesPerRow = (terrain.Width+1)/2,
                        encoding = "base64, row-major, low nibble even x, nonzero walkable", data = frame.PackedTerrain },
                    tiles = new { columns = terrain.Width/23, rows = terrain.Height/23, size = 23,
                        frame.TileStatus, paths, missing = terrain.Width/23*(terrain.Height/23) - frame.RawTiles.Count(p => p != null),
                        rowMajor = frame.RawTiles.Select(p => p == null ? -1 : indexes[p]),
                        clusters = frame.Tiles.Select(d => new { d.Path, x = d.Grid?.X, y = d.Grid?.Y,
                            parts = d.Parts?.Select(p => new { x = p.X, y = p.Y }) }) },
                    experimentalRoomsInTiles = frame.Rooms,
                    frame.Exploration,
                    knownExits = frame.KnownExits.Select(Location), frame.Route, frame.Routes,
                    observedObjects = frame.Objects.Select(d => new { d.Path, x = d.Grid?.X, y = d.Grid?.Y,
                        d.Rarity, d.Hp, d.MaxHp })
                });
                break;
            case "/api/tiles" when frame != null && req.QueryString["id"] == $"{session}-{frame.Generation}":
                Send(frame.Tiles.Select(d => new { d.Path, x = d.Grid?.X, y = d.Grid?.Y,
                    parts = d.Parts?.Select(p => new { x = p.X, y = p.Y }) }));
                break;
            case "/api/terrain" when frame?.Map is { } map && req.QueryString["id"] == $"{session}-{frame.Generation}":
                var packed = new byte[(map.Walkable.Length + 7) / 8];
                for (int i = 0; i < map.Walkable.Length; i++)
                    packed[i >> 3] |= (byte)(map.Walkable[i] << (i & 7));
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.ContentLength64 = packed.Length;
                ctx.Response.OutputStream.Write(packed);
                ctx.Response.Close();
                break;
            default: ApiServer.Write(ctx, 404, "{}"); break;
        }
    }

    public void Dispose() => listener.Close();
}
