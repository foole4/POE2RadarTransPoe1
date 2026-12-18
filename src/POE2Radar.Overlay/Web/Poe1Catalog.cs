using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using GoalRule = POE2Radar.Core.Pathfinding.GoalRule;

namespace POE2Radar.Overlay.Web;

public sealed record LandmarkEntry(string Source, string Match, string Pattern, string Label, string Kind = "custom");

public sealed record Poe1Catalog(int Version, LandmarkEntry[] Global, Dictionary<string, LandmarkEntry[]> Zones)
{
    public GoalRule[] Compile()
    {
        if (Version != 1 || Global == null || Zones == null) throw new JsonException("Invalid catalog");
        var result = new List<GoalRule>();
        var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string zone, LandmarkEntry[] entries)
        {
            if (entries == null || !scopes.Add(zone)) throw new JsonException("Invalid zone");
            var seen = new HashSet<(string, string, string)>();
            foreach (var e in entries)
            {
                if (e is not { Source: "tile" or "object", Match: "name" or "contains" or "exact",
                    Kind: "boss" or "custom", Label.Length: >= 1 and <= 48, Pattern.Length: >= 2 and <= 256 }
                    || string.IsNullOrWhiteSpace(e.Label) || e.Label.Any(char.IsControl)
                    || string.IsNullOrWhiteSpace(e.Pattern) || e.Pattern.Any(char.IsControl)
                    || e.Match == "name" && e.Pattern.IndexOfAny(['/', '\\']) >= 0
                    || !seen.Add((e.Source, e.Match, e.Pattern.ToUpperInvariant())))
                    throw new JsonException("Invalid or duplicate landmark");
                result.Add(new(zone, e.Source == "tile", e.Pattern, e.Label, e.Match == "exact", e.Match == "name", e.Kind));
            }
        }
        Add("*", Global);
        foreach (var (code, entries) in Zones)
        {
            if (code.Length is < 1 or > 64 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                throw new JsonException("Invalid zone code");
            Add(code, entries);
        }
        return result.ToArray();
    }
}

internal sealed class Poe1CatalogStore
{
    static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic),
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    readonly string file;
    public Poe1Catalog Data { get; private set; } = null!;
    public string Revision { get; private set; } = "";
    public volatile GoalRule[] Rules = [];

    public Poe1CatalogStore(string directory, string settingsFile)
    {
        file = Path.Combine(directory, "Poe1Landmarks.json");
        if (File.Exists(file))
        {
            var bytes = File.ReadAllBytes(file);
            Data = JsonSerializer.Deserialize<Poe1Catalog>(File.ReadAllText(file), Format) ?? throw new JsonException(file);
            Rules = Data.Compile();
            Revision = Hash(bytes);
            return;
        }
        using var stream = typeof(Poe1CatalogStore).Assembly.GetManifestResourceStream("Poe1Landmarks.json")!;
        var seed = JsonSerializer.Deserialize<Poe1Catalog>(stream, Format)!;
        if (File.Exists(settingsFile))
        {
            using var old = JsonDocument.Parse(File.ReadAllText(settingsFile));
            if (old.RootElement.TryGetProperty("goals", out var goals))
            {
                var legacy = goals.Deserialize<GoalRule[]>(JsonSerializerOptions.Web) ?? [];
                static LandmarkEntry ConvertRule(GoalRule r) => new(r.Tile ? "tile" : "object",
                    r.Exact ? "exact" : "contains", r.Pattern, r.Label);
                var global = legacy.Where(r => r.Zone == "*").Select(ConvertRule).ToArray();
                foreach (var group in legacy.Where(r => r.Zone != "*").GroupBy(r => r.Zone))
                    seed.Zones.Add(group.Key, group.Select(ConvertRule).ToArray());
                seed = seed with { Global = [..global, ..seed.Global] };
                if (legacy.Length > 0 && !File.Exists(settingsFile + ".before-catalog"))
                    File.Copy(settingsFile, settingsFile + ".before-catalog");
            }
        }
        Directory.CreateDirectory(directory);
        Save(seed, false);
    }

    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public bool Replace(string? revision, Poe1Catalog next)
    {
        if (revision != Revision || !File.Exists(file) || Hash(File.ReadAllBytes(file)) != Revision) return false;
        Save(next, true);
        return true;
    }

    void Save(Poe1Catalog next, bool replace)
    {
        var compiled = next.Compile();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Format);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (replace) File.Replace(temp, file, file + ".bak");
            else File.Move(temp, file);
        }
        finally { File.Delete(temp); }
        Data = next;
        Revision = Hash(bytes);
        Rules = compiled;
    }
}
