using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using ExileCore.Shared.Attributes;
using ExileCore.Shared.Interfaces;
using ExileCore.Shared.Nodes;
using Hexa.NET.ImGui;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SharpDX;
using Vector4 = System.Numerics.Vector4;

namespace DevTree;

public class DevSetting : ISettings
{
    [JsonIgnore]
    [Menu("Show/hide window")]
    public ButtonNode ShowHideWindowButton { get; set; }
    public HotkeyNodeV2 ToggleWindowKey { get; set; } = Keys.NumPad9;

    public HotkeyNodeV2 DebugUIHoverItemKey { get; set; } = Keys.NumPad5;

    public HotkeyNodeV2 SaveHoveredDevTreeNodeKey { get; set; } = Keys.NumPad8;

    public RangeNode<int> NearestEntitiesRange { get; set; } = new(300, 1, 2000);

    [Menu(null, "Size of displayed collection slice")]
    public RangeNode<int> LimitForCollections { get; set; } = new(500, 2, 5000);

    public ColorNode FrameColor { get; set; } = new ColorNode(Color.Yellow);
    public ColorNode ErrorColor { get; set; } = new ColorNode(Color.Red);

    public ToggleNode HideAddresses { get; set; } = new ToggleNode(false);
    public ToggleNode RegisterInspector { get; set; } = new ToggleNode(true);
    public ToggleNode ShowOldEntityControls { get; set; } = new ToggleNode(false);
    public ToggleNode ShowObsoleteIndicator { get; set; } = new ToggleNode(true);
    public PinDisplay PinDisplay { get; set; } = new();
    public ToggleNode Enable { get; set; } = new(false);

    public ExclusionSettings ExclusionSettings { get; set; } = new();

    public ContentNode<CustomExpressionSettings> CustomExpressions { get; set; } = new ContentNode<CustomExpressionSettings> { ItemFactory = () => new CustomExpressionSettings() };
    public ContentNode<CustomObjectRepresentationSettings> CustomObjectRepresentations { get; set; } = new ContentNode<CustomObjectRepresentationSettings> { ItemFactory = () => new CustomObjectRepresentationSettings() };

    public bool ToggleWindowState; //Just save the state

    public DevSetting()
    {
        ShowHideWindowButton = new ButtonNode(){OnPressed = ()=>ToggleWindowState = !ToggleWindowState};
    }
}

[Submenu]
public class PinDisplay
{
    public ToggleNode ShowOnMap { get; set; } = new ToggleNode(false);
    public PinColors Colors { get; set; } = new();
    public PinSizes PinSizes { get; set; } = new();
}

[Submenu]
public class PinColors
{
    public ColorNode PinBottom { get; set; } = new ColorNode(Color.White);
    public ColorNode PinStalk { get; set; } = new ColorNode(Color.White);
    public ColorNode PinHovered { get; set; } = new ColorNode(Color.Green);
    public ColorNode PinEntityInvalid { get; set; } = new ColorNode(Color.Red);
}

[Submenu]
public class PinSizes
{
    public RangeNode<float> PinHoveredExpansionFactor { get; set; } = new(2, 1, 100);
    public RangeNode<float> PinBottom { get; set; } = new(4, 0, 100);
    public RangeNode<float> PinStalk { get; set; } = new(100, 0, 500);
    public RangeNode<float> PinTopScale { get; set; } = new(1, 1, 100);
}

[Submenu]
public class CustomExpressionSettings
{
    public TextNode Expression { get; set; } = new TextNode("");
    public ToggleNode EvaluateEveryFrame { get; set; } = new ToggleNode(false);

    [IgnoreMenu]
    internal object EvaluatedObject { get; set; }
}

[Submenu]
public class CustomObjectRepresentationSettings
{
    public TextNode Type { get; set; } = new TextNode("");
    public TextNode Code { get; set; } = new TextNode("");
    public ToggleNode Enabled { get; set; } = new ToggleNode(true);
}

[Submenu(CollapsedByDefault = true, EnableSelfDrawCollapsing = true, RenderMethod = nameof(Render))]
public class ExclusionSettings
{
    private static List<ExcludedMember> DefaultExclusions =>
    [
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "M", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "TheGame", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "Address", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "CoreSettings", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "Cache", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "pCache", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "pM", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.RemoteMemoryObject", Name = "pTheGame", Type = ExcludedMemberType.Property },
        new ExcludedMember { ContainingType = "ExileCore.PoEMemory.Component", Name = "OwnerAddress", Type = ExcludedMemberType.Property },
    ];

    public List<ExcludedMember> Exclusions { get; set; }

    private readonly ConditionalWeakTable<ExcludedMember, MemberInfo> _resolvedInfo = new();

    public void Render(DevPlugin plugin)
    {
        var exclusionList = Exclusions ?? DefaultExclusions;

        void TryUpdateExclusionList()
        {
            Exclusions ??= exclusionList;
            RebuildExcludedMemberList();
        }

        void RebuildExcludedMemberList()
        {
            _resolvedInfo.Clear();
            plugin.IgnoredProperties = GetExcludedMemberInfos();
        }

        if (Exclusions != null && ImGui.Button("Reset"))
        {
            Exclusions = null;
            RebuildExcludedMemberList();
        }

        if (ImGui.Button("Rebuild excluded member list"))
        {
            RebuildExcludedMemberList();
        }

        if (ImGui.BeginTable("Excluded Members", 4, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.Borders))
        {
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthStretch, 200);
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch, 200);
            ImGui.TableSetupColumn("Delete", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableHeadersRow();
            foreach (var excludedMember in exclusionList.ToList())
            {
                ImGui.TableNextRow(ImGuiTableRowFlags.None, 24);
                ImGui.PushID(ImGui.TableGetRowIndex());
                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(ImGui.GetColumnWidth());
                if (ImGui.InputText("##type", ref excludedMember.ContainingType, 500))
                {
                    TryUpdateExclusionList();
                }

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(ImGui.GetColumnWidth());
                if (ImGui.InputText("##name", ref excludedMember.Name, 200))
                {
                    TryUpdateExclusionList();
                }

                ImGui.TableNextColumn();
                if (ImGui.Button("Delete"))
                {
                    exclusionList.Remove(excludedMember);
                    TryUpdateExclusionList();
                }

                ImGui.TableNextColumn();
                var memberFound = LookupMember(excludedMember) != null;
                ImGui.TextColored(memberFound ? new Vector4(0, 1, 0, 1) : new Vector4(1, 0, 0, 1), memberFound ? "Found" : "Not found");
                ImGui.PopID();
            }

            ImGui.EndTable();
        }


        if (ImGui.Button("Add"))
        {
            exclusionList.Add(new ExcludedMember { ContainingType = "", Name = "" });
            TryUpdateExclusionList();
        }
    }

    internal HashSet<(Type DeclaringType, string Name)> GetExcludedMemberInfos()
    {
        var exclusionList = Exclusions ?? DefaultExclusions;
        var set = new HashSet<(Type DeclaringType, string Name)>();
        foreach (var excludedMember in exclusionList)
        {
            if (_resolvedInfo.GetValue(excludedMember, LookupMember) is { } member)
            {
                set.Add((member.DeclaringType, member.Name));
            }
        }

        return set;
    }

    private static MemberInfo LookupMember(ExcludedMember member)
    {
        if (string.IsNullOrWhiteSpace(member.ContainingType) || string.IsNullOrWhiteSpace(member.Name))
        {
            return null;
        }

        var type = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType(member.ContainingType)).FirstOrDefault(x => x != null);
        return type?.GetAllProperties().FirstOrDefault(x => x.Name == member.Name && x.DeclaringType?.FullName == member.ContainingType);
    }
}

public class ExcludedMember
{
    public ExcludedMemberType Type;
    public string ContainingType;
    public string Name;
}

[JsonConverter(typeof(StringEnumConverter))]
public enum ExcludedMemberType
{
    Property,
    Field,
}