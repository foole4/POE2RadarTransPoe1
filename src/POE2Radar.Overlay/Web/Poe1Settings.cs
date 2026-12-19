using POE2Radar.Core.Game;
namespace POE2Radar.Overlay.Web;

public sealed record Poe1Style(string Color, int Size, bool Visible = true);

public sealed record Poe1PluginOptions
{
    public bool TestFrame { get; init; }
    public bool Hotkeys { get; init; }
    public int LootIntervalMs { get; init; } = 100;
    public Poe1Style Signs { get; init; } = new("#50E6C0",2,false);
    public Poe1Style Loot { get; init; } = new("#FFBF4C",2,false);
    public bool Valid() => LootIntervalMs is >= 50 and <= 500 && Poe1Settings.StyleValid(Signs,6) && Poe1Settings.StyleValid(Loot,6);
}

public sealed record Poe1PanelOptions
{
    public bool Enabled { get; init; }
    public bool AtlasNodes { get; init; } = true;
    public int AtlasZoom { get; init; } = 50;
    public bool Absolute { get; init; }
    public string[] Muted { get; init; } = [];
    public int Flags { get; init; }
    public int Interval { get; init; } = 350;
    public Dictionary<string,Poe1Style> Styles { get; init; } = new()
    {
        ["panel"]=new("#849bbd",1,false), ["item"]=new("#5ee8bf",2),
        ["slot"]=new("#92bafa",1,false), ["text"]=new("#ffcd78",1),
        ["tab"]=new("#79beff",2), ["subtab"]=new("#d3a3ff",2),
        ["switch"]=new("#ef94bb",2), ["map"]=new("#ffd07c",1),
        ["page"]=new("#b5e08c",1,false), ["node"]=new("#8d969e",1,false)
    };
    public bool Valid() => AtlasZoom is >=25 and <=150 && Muted is { Length: <=16 } && Muted.All(n=>n is { Length: >0 and <=32 }) && Interval is >=150 and <=3000 &&
        (Flags==0 || Flags is >=0x100 and <=0x260 && Flags%4==0) &&
        Styles is { Count:10 } && new Poe1PanelOptions().Styles.Keys.All(k=>
            Styles.TryGetValue(k,out var style) && Poe1Settings.StyleValid(style,5));
}

public sealed record Poe1Settings
{
    public bool Panel { get; init; } = true;
    public bool Tab { get; init; } = true;
    public bool Terrain { get; init; } = true;
    public bool HideDoodads { get; init; } = true;
    public bool Explore { get; init; }
    public bool ExploreInput { get; init; }
    public int LookAhead { get; init; } = 25;
    public float MoveScale { get; init; } = 10;
    public bool ShowVision { get; init; } = true;
    public int ExplorePercent { get; init; } = 90;
    public int EdgeInset { get; init; } = 5;
    public int VisionRadius { get; init; } = 45;
    public bool IncludeGlobal { get; init; }
    public bool Bosses { get; init; } = true;
    public bool LocalRoutesOnly { get; init; }
    public bool Labels { get; init; }
    public float Scale { get; init; } = 1;
    public int OffsetX { get; init; }
    public int OffsetY { get; init; } = -20;
    public int WallClearance { get; init; }
    public float PanelScale { get; init; } = 2;
    public float Opacity { get; init; } = .6f;
    public Dictionary<string, Poe1Style> Styles { get; init; } = new()
    {
        ["player"] = new("#56FAD5", 5),
        ["monster"] = new("#FF6059", 3),
        ["npc"] = new("#86CEFF", 4),
        ["chest"] = new("#FFC85E", 4),
        ["transition"] = new("#C5A2FF", 5),
        ["other"] = new("#D7D3C7", 2)
    };

    public Poe1PanelOptions Panels { get; init; } = new();
    public Platform.PlatformOptions Platform { get; init; } = new();
    public Poe1PluginOptions Plugins { get; init; } = new();
    public bool DetailedMonsters { get; init; } = true;
    public Dictionary<string,Poe1Style> Monsters { get; init; } = new()
    {
        ["Normal"] = new("#FF6059",3), ["Magic"] = new("#729CFF",4),
        ["Rare"] = new("#FFE34D",5), ["Unique"] = new("#FF883D",6),
        ["Unknown"] = new("#DAA3AA",3), ["Corpse"] = new("#948F88",2,false)
    };

    public static bool StyleValid(Poe1Style? s, int max) => s is { Size: >= 1, Color.Length: 7 } &&
        s.Size <= max && s.Color[0] == '#' && s.Color.Skip(1).All(char.IsAsciiHexDigit);

    public Poe1Style Style(Poe1Live.Dot dot)
    {
        var category = Category(dot.Path);
        if (category != "monster") return Styles[category];
        if (dot.Hp == 0) return Monsters["Corpse"];
        return DetailedMonsters ? Monsters[dot.Rarity ?? "Unknown"] : Styles[category];
    }

    public bool Show(Poe1Live.Dot dot) => Show(dot.Path) && Style(dot).Visible;

    public bool Valid() => Platform?.Valid()==true && Panels?.Valid() == true && Plugins?.Valid() == true && Monsters is {Count:6} &&
        new Poe1Settings().Monsters.Keys.All(k => Monsters.TryGetValue(k,out var m) && StyleValid(m,14)) &&
        LookAhead is >= 20 and <= 30 && MoveScale is >= 3 and <= 18 &&
        EdgeInset is >= 0 and <= 30 && VisionRadius is >= 10 and <= 150 && ExplorePercent is >= 80 and <= 100 &&
        WallClearance is >= 0 and <= POE2Radar.Core.Pathfinding.Poe1Clearance.Limit &&
        Scale is >= .1f and <= 5 && PanelScale is >= .5f and <= 6 &&
        OffsetX is >= -1500 and <= 1500 && OffsetY is >= -1500 and <= 1500 &&
        Opacity is >= 0 and <= 1 && Styles is { Count: 6 } &&
        new Poe1Settings().Styles.Keys.All(k => Styles.TryGetValue(k, out var style) &&
            style is { Size: >= 1 and <= 14, Color.Length: 7 } && style.Color[0] == '#' &&
            style.Color.Skip(1).All(char.IsAsciiHexDigit));

    public static string Category(string path)
    {
        const StringComparison ic = StringComparison.OrdinalIgnoreCase;
        if (path.Contains("AreaTransition", ic) || path.Contains("/Transitions/", ic) ||
            path.Contains("/Portals/", ic) || path.Contains("/Waypoint", ic)) return "transition";
        if (path.StartsWith("Metadata/NPC", ic)) return "npc";
        if (path.StartsWith("Metadata/Chests/", ic) || path.Contains("/Strongbox", ic)) return "chest";
        return path.StartsWith("Metadata/Monsters/", ic) ? "monster" : "other";
    }

    public bool Show(string path) => Styles[Category(path)].Visible &&
        !(HideDoodads && path.Contains("DoodadNoBlocking", StringComparison.OrdinalIgnoreCase));
}
