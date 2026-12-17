namespace POE2Radar.Overlay.Web;

public sealed record Poe1Style(string Color, int Size, bool Visible = true);

public sealed record Poe1Settings
{
    public bool Panel { get; init; } = true;
    public bool Tab { get; init; } = true;
    public bool Terrain { get; init; } = true;
    public bool HideDoodads { get; init; } = true;
    public bool ExitRoute { get; init; } = true;
    public bool AllExits { get; init; } = true;
    public bool Bosses { get; init; } = true;
    public POE2Radar.Core.Pathfinding.GoalRule[] Goals { get; init; } = [];
    public bool Labels { get; init; }
    public float Scale { get; init; } = 1;
    public int OffsetX { get; init; }
    public int OffsetY { get; init; } = -20;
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

    public bool Valid() => Scale is >= .1f and <= 5 && PanelScale is >= .5f and <= 6 &&
        OffsetX is >= -1500 and <= 1500 && OffsetY is >= -1500 and <= 1500 &&
        Goals is { Length: <= 500 } && Goals.All(r => r is { Zone.Length: >= 1 and <= 64,
            Pattern.Length: >= 2 and <= 256, Label.Length: >= 1 and <= 48 } &&
            !string.IsNullOrWhiteSpace(r.Pattern) && !string.IsNullOrWhiteSpace(r.Label) &&
            !r.Label.Any(char.IsControl)) &&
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
