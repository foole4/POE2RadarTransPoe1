using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using ExileCore;
using ExileCore.Shared;
using ExileCore.Shared.Helpers;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.MemoryObjects;
using Hexa.NET.ImGui;

namespace DevTree;

public partial class DevPlugin
{
    private long _dumpDue;
    private Task<string> _dumpWrite;
    private string _dumpStatus = "";
    private bool _includeAllText;
    private string _extraMode;
    private bool _deepDump, _panelDump, _panelFrames;
    private string _panelError = "";

    private void DrawUiDumpButton()
    {
        InspectorControls();
        ImGui.Checkbox("Outline visible inventory and stash items", ref _panelFrames);
        if (_panelError.Length > 0) ImGui.TextUnformatted(_panelError);
        if (_dumpDue == 0 && _dumpWrite == null)
        {
            _extraMode = null;
            if (ImGui.Button("FullDump")) _extraMode="full";
            ImGui.SameLine();
            if (ImGui.Button("VisibleDump")) _extraMode="visible";
            if (_extraMode!=null)
            {
                _dumpDue=Environment.TickCount64+3000;
                _dumpStatus="";
            }
            ImGui.TextUnformatted("3s delay. May include private UI text. FullDump can pause the game.");
            if (ImGui.Button("Save UI dump (3s)"))
            {
                _deepDump = _panelDump = false;
                _dumpDue = Environment.TickCount64 + 3000;
                _dumpStatus = "";
            }
            ImGui.SameLine();
            if (ImGui.Button("Save panels & skills (3s)"))
            {
                _deepDump = false;
                _panelDump = true;
                _dumpDue = Environment.TickCount64 + 3000;
                _dumpStatus = "";
            }
            if (ImGui.Button("Save deep dump (3s)"))
            {
                _deepDump = true;
                _dumpDue = Environment.TickCount64 + 3000;
                _dumpStatus = "";
            }
            ImGui.TextUnformatted("Deep includes loaded items, mods and UI. May pause briefly.");
            ImGui.Checkbox("Include other UI text (may include chat)", ref _includeAllText);
        }
        else if (_dumpDue != 0)
        {
            if (ImGui.Button("Cancel UI dump")) _dumpDue = 0;
            ImGui.SameLine();
            ImGui.TextUnformatted("Hover the target in game. Capture in " +
                Math.Max(0, (_dumpDue - Environment.TickCount64 + 999) / 1000) + " s");
        }
        else ImGui.TextUnformatted("Writing JSON...");
        if (_dumpStatus.Length != 0) ImGui.TextUnformatted(_dumpStatus);
    }

    // All ExileCore getters run on the plugin thread. The worker only sees plain values.
    private void PollUiDump()
    {
        try
        {
            if (_dumpWrite is { IsCompleted: true } finished)
            {
                _dumpWrite = null;
                _dumpStatus = "Saved: " + finished.GetAwaiter().GetResult();
            }
            if (_dumpDue == 0 || Environment.TickCount64 < _dumpDue) return;
            _dumpDue = 0;
            if (_extraMode is string mode)
            {
                _extraMode=null;
                object snapshot=mode=="visible" ? CaptureUiDump(true,true) : new {
                    schema="poe1-full/1", tree=CaptureUiDump(true), panels=CapturePanels(true),
                    roots=CaptureRoots()
                };
                _dumpWrite=Task.Run(()=>WriteUiDump(snapshot,mode));
                return;
            }
            object data = _deepDump ? new {
                schema = "poe1-deep/1", panels = CapturePanels(true), tree = CaptureUiDump()
            } : _panelDump ? CapturePanels() : CaptureUiDump();
            var prefix = _deepDump ? "deep" : _panelDump ? "panels" : "ui";
            _dumpWrite = Task.Run(() => WriteUiDump(data, prefix));
        }
        catch (Exception e) { _dumpStatus = "UI dump failed: " + e.Message; }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);

    private static string WriteUiDump(object data, string prefix)
    {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        var hr = SHGetKnownFolderPath(in downloads, 0, IntPtr.Zero, out var ptr);
        string directory;
        try
        {
            Marshal.ThrowExceptionForHR(hr);
            directory = Marshal.PtrToStringUni(ptr);
            if (string.IsNullOrWhiteSpace(directory)) throw new IOException("Downloads folder not found.");
        }
        finally { Marshal.FreeCoTaskMem(ptr); }

        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"poe1-exileapi-{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json");
        var json = JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(json);
        return file;
    }

    private object CaptureUiDump(bool expanded=false,bool visibleOnly=false)
    {
        int maxNodes=expanded?80000:12000, maxLabels=expanded?12000:2048, maxChildren=expanded?16000:4096;
        var started = DateTimeOffset.UtcNow;
        var state = GameController.IngameState;
        var ui = state?.IngameUi;
        if (ui == null || ui.Address == 0) throw new InvalidOperationException("Load a character in PoE1 first.");
        var rootAddress = ui.Address;
        bool hidden = Settings.HideAddresses;
        bool allText = expanded || _includeAllText;
        var errors = new List<string>();
        int failed = 0;
        bool truncated = false;

        T Read<T>(string field, Func<T> get)
        {
            try { return get(); }
            catch (Exception ex)
            {
                failed++;
                if (errors.Count < 32) errors.Add(field + ": " + ex.GetType().Name);
                return default;
            }
        }

        var ids = new Dictionary<long,string>();
        string Id(long address)
        {
            if (address == 0) return null;
            if (!hidden) return $"0x{address:X}";
            if (!ids.TryGetValue(address, out var id)) ids[address] = id = "ref-" + (ids.Count + 1);
            return id;
        }
        string Ref(RemoteMemoryObject obj) => obj == null ? null : Id(Read("Address", () => obj.Address));
        static double? Number(double v) => double.IsFinite(v) ? v : null;
        static string Clip(string s) => s?.Length > 512 ? s.Substring(0,512) : s;
        object Rect(Element e)
        {
            if (e == null) return null;
            var r = e.GetClientRectCache;
            return new { x = Number(r.X), y = Number(r.Y), width = Number(r.Width), height = Number(r.Height) };
        }
        object DescribeEntity(Entity entity)
        {
            if (entity == null || entity.Address == 0) return null;
            return new { address = Ref(entity), id = entity.Id, path = entity.Path, metadata = entity.Metadata };
        }

        var hover = Read("UIHover", () => UIHoverWithFallback);
        var ground = Read("ItemsOnGroundLabelElement", () => ui.ItemsOnGroundLabelElement);
        var hoverLabel = Read("LabelOnHover", () => ground?.LabelOnHover);
        var queue = new Queue<(Element Element, bool LabelBranch)>();
        var seen = new HashSet<long>();
        var labelRoots = new HashSet<long>();
        var nodes = new List<object>();
        var labels = new List<object>();
        var ancestors = new List<string>();

        string Enqueue(Element el, bool labelBranch)
        {
            if (el == null) return null;
            long address = Read("Element.Address", () => el.Address);
            if (address == 0) return null;
            if (labelBranch) labelRoots.Add(address);
            if (seen.Count >= maxNodes) truncated = true;
            else if (seen.Add(address)) queue.Enqueue((el,labelBranch));
            return Id(address);
        }

        var hoverId = Enqueue(hover,false);
        var groundId = Enqueue(ground,true);
        var hoverLabelId = Enqueue(hoverLabel,true);
        var parent = hover;
        for (int depth = 0; depth < 48 && parent != null; depth++)
        {
            var id = Enqueue(parent,false);
            if (id == null || ancestors.Contains(id)) break;
            ancestors.Add(id);
            parent = Read("Hover.Parent", () => parent.Parent);
        }

        void CaptureLabels(string source, Func<IEnumerable<LabelOnGround>> get)
        {
            var entries = Read(source, () => get()?.Take(maxLabels+1).ToArray());
            if (entries == null) return;
            if (entries.Length > maxLabels) truncated = true;
            foreach (var entry in entries.Take(maxLabels))
            {
                if (entry == null) continue;
                var el = Read("Label", () => entry.Label);
                var shown=Read("Label.IsVisible",()=> (bool?)entry.IsVisible);
                if(visibleOnly && (shown!=true || Read("Label.Element.IsVisible",()=>el?.IsVisible)!=true)) continue;
                labels.Add(new {
                    source, address = Ref(entry), element = Enqueue(el,true),
                    visible = shown,
                    visibleLocal = Read("Label.IsVisibleLocal", () => (bool?)entry.IsVisibleLocal),
                    text = Read("Label.Text", () => Clip(el?.Text)),
                    box = Read("Label.Box", () => Rect(el)),
                    entity = Read("ItemOnGround", () => DescribeEntity(entry.ItemOnGround))
                });
            }
        }
        CaptureLabels("ItemsOnGroundLabelsVisible", () => ui.ItemsOnGroundLabelsVisible);
        CaptureLabels("ItemsOnGroundLabels", () => ui.ItemsOnGroundLabels);
        Enqueue(ui,false);

        while (queue.TryDequeue(out var next))
        {
            var el = next.Element;
            var id = Ref(el);
            var inLabels = el.Address != rootAddress && (next.LabelBranch || labelRoots.Contains(el.Address));
            bool includeText = allText || inLabels || id == hoverId;
            var children = Read("Children", () => el.Children.Take(maxChildren+1).ToArray());
            if (children?.Length > maxChildren) truncated = true;
            var childIds = children?.Take(maxChildren).Select(c => Enqueue(c,inLabels)).ToArray();
            var shownNode=Read("IsVisible",()=> (bool?)el.IsVisible);
            if(visibleOnly && shownNode!=true) continue;
            nodes.Add(new {
                address = id, type = el.GetType().Name,
                parent = Read("Parent", () => Ref(el.Parent)), children = childIds,
                visible = shownNode,
                visibleLocal = Read("IsVisibleLocal", () => (bool?)el.IsVisibleLocal),
                box = Read("Box", () => Rect(el)),
                text = includeText ? Read("Text", () => Clip(el.Text)) : null,
                plainText = includeText ? Read("TextNoTags", () => Clip(el.TextNoTags)) : null,
                entity = inLabels ? Read("Entity", () => DescribeEntity(el.Entity)) : null
            });
        }

        if(visibleOnly) return new { schema="poe1-visible/1",started,finished=DateTimeOffset.UtcNow,
            hidden,nodes,labels,truncated,failed,errors };
        // DevTree already compares pointers to known UI addresses in "Only visible
        // InGameUi". Report only exact matches, not the backing memory or other slots.
        var references = new List<object>();
        void DirectReferences(string name, RemoteMemoryObject owner, RemoteMemoryObject target)
        {
            if (hidden || owner == null || target == null || owner.Address == 0 || target.Address == 0) return;
            var matches = Read(name, () =>
            {
                var slots = ui.M.ReadPointersArray(owner.Address, owner.Address + 10000);
                var offsets = new List<string>();
                for (int i = 0; i < slots.Count; i++)
                    if (slots[i] == target.Address) offsets.Add($"0x{i * 8:X}");
                return offsets;
            });
            references.Add(new { name, from = Ref(owner), to = Ref(target), candidateOffsets = matches });
        }
        DirectReferences("stateToUi", state, ui);
        DirectReferences("uiToGround", ui, ground);
        DirectReferences("stateToHover", state, hover);
        DirectReferences("groundToHoveredLabel", ground, hoverLabel);

        var window = Read("Window", () => {
            var r = GameController.Window.GetWindowRectangleTimeCache;
            return new { width = Number(r.Width), height = Number(r.Height) };
        });
        if (GameController.IngameState?.IngameUi?.Address != rootAddress)
            throw new InvalidOperationException("UI changed during capture. Try again in the same area.");
        return new {
            schema = "poe1-exileapi-ui/1", started, finished = DateTimeOffset.UtcNow,
            exileCore = typeof(Element).Assembly.FullName, window, hidden, allText,
            roots = new { state = Ref(state), inGameUi = Id(rootAddress), ground = groundId,
                hover = hoverId, hoverLabel = hoverLabelId, hoverToRoot = ancestors },
            nodes, labels, references, truncated, failed, errors
        };
    }
}
