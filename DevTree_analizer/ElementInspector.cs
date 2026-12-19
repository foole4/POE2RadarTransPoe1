using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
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
    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short InspectorKey(int key);

    private bool _inspectElements, _rightHeld;
    private readonly Queue<Task<string>> _elementWrites = new();
    private string _elementStatus = "";
    private long _noticeUntil;
    private int _savedElements;
    private sealed record Preview(long Ui, long Address, long Hover, float X, float Y,
        long At, bool Hidden, object Data);
    private Preview _preview;

    private void Remember(Element target, Element hover, float x, float y)
    {
        long root = GameController.IngameState.IngameUi.Address;
        bool hidden = Settings.HideAddresses;
        long now = Environment.TickCount64;
        if (_preview is { } last && last.Ui == root && last.Address == target.Address &&
            last.Hover == hover.Address && last.Hidden == hidden && now-last.At < 250 &&
            Math.Abs(x-last.X) <= 3 && Math.Abs(y-last.Y) <= 3) return;
        var snap = new ElementSnapshot(a => hidden || a == 0 ? null : $"0x{a:X}");
        _preview = new Preview(root,target.Address,hover.Address,x,y,now,hidden,
            new { utc = DateTimeOffset.UtcNow, x, y, target = snap.Node(target),
                hover = hover.Address == target.Address ? null : snap.Node(hover),
                parent = snap.Read("parent", () => snap.Node(target.Parent)) });
    }

    private void InspectorControls()
    {
        if (ImGui.Checkbox("Highlight UI + save element on right click", ref _inspectElements))
        {
            _rightHeld = true;
            _preview = null;
        }
        if (_inspectElements)
            ImGui.TextUnformatted("RMB also acts in game. Captures nearby UI text. NumPad 9 hides this window.");
        if (_elementStatus.Length != 0) ImGui.TextUnformatted(_elementStatus);
    }

    private void InspectorNotice(string text)
    {
        _noticeUntil = Environment.TickCount64 + 2200;
        _elementStatus = text;
    }

    private static bool ContainsPoint(Element node, float x, float y)
    {
        if (node == null || node.Address == 0 || !node.IsVisible) return false;
        var box = node.GetClientRectCache;
        return box.Width > 0 && box.Height > 0 && x >= box.X && x < box.X + box.Width &&
            y >= box.Y && y < box.Y + box.Height;
    }

    // Keep the game's hover as the anchor. Non-interactive text and icons can
    // be children of the hovered button, so also record the deepest hit.
    private static Element DeepHit(Element hover, float x, float y)
    {
        var current = hover;
        int budget = 800;
        for (int depth = 0; depth < 16 && budget > 0; depth++)
        {
            Element hit = null;
            foreach (var child in current.Children.Take(budget).Reverse())
            {
                budget--;
                if (ContainsPoint(child,x,y)) { hit = child; break; }
            }
            if (hit == null || hit.Address == current.Address) break;
            current = hit;
        }
        return current;
    }

    private void PollElementInspector()
    {
        try
        {
            while (_elementWrites.TryPeek(out var job) && job.IsCompleted)
            {
                _elementWrites.Dequeue();
                var file = job.GetAwaiter().GetResult();
                InspectorNotice($"Saved #{++_savedElements} " + System.IO.Path.GetFileName(file));
            }
            if (!_inspectElements) return;
            bool down = (InspectorKey(2) & 0x8000) != 0;
            bool pressed = down && !_rightHeld;
            _rightHeld = down;
            if (!GameController.Window.IsForeground() || !GameController.InGame)
            {
                _preview = null;
                return;
            }
            if (Environment.TickCount64 < _noticeUntil)
                Graphics.DrawText(_elementStatus, new System.Numerics.Vector2(20,90));
            var mouse = System.Windows.Forms.Cursor.Position;
            var p = GameController.Window.ScreenToClient(mouse.X,mouse.Y);
            var previous = _preview is { } last && last.Ui == GameController.IngameState.IngameUi.Address &&
                last.Hidden == (bool)Settings.HideAddresses && Environment.TickCount64-last.At <= 350 &&
                Math.Abs(last.X-p.X) <= 5 && Math.Abs(last.Y-p.Y) <= 5 ? last.Data : null;
            var hover = UIHoverWithFallback;
            if (!ContainsPoint(hover,p.X,p.Y)) hover = GameController.IngameState.UIHoverElement;
            if (!ContainsPoint(hover,p.X,p.Y))
            {
                _preview = null;
                if (pressed && previous != null)
                    SaveElement(null,null,p.X,p.Y,previous);
                else if (pressed) InspectorNotice("No visible UI element under cursor");
                return;
            }
            var target = DeepHit(hover,p.X,p.Y);
            Graphics.DrawFrame(target.GetClientRectCache,Settings.FrameColor,2);
            if (pressed) SaveElement(target,hover,p.X,p.Y,previous);
            else if (!down) Remember(target,hover,p.X,p.Y);
        }
        catch (Exception ex) { InspectorNotice("Inspector: " + ex.GetType().Name + " " + ex.Message); }
    }

    private void SaveElement(Element target, Element hover, float x, float y, object previous)
    {
        if (_elementWrites.Count >= 12) { InspectorNotice("Save queue full. Please retry."); return; }
        var data = CaptureElement(target,hover,x,y,previous);
        _elementWrites.Enqueue(Task.Run(() => WriteUiDump(data,"element")));
        InspectorNotice("Saving element...");
    }

    private object CaptureElement(Element target, Element hover, float x, float y, object previous)
    {
        var started = DateTimeOffset.UtcNow;
        var ui = GameController.IngameState.IngameUi;
        var root = ui.Address;
        bool hidden = Settings.HideAddresses;
        var ids = new Dictionary<long,string>();
        string Id(long address)
        {
            if (address == 0) return null;
            if (!hidden) return $"0x{address:X}";
            if (!ids.TryGetValue(address,out var id)) ids[address] = id = "ref-" + (ids.Count+1);
            return id;
        }
        var snapshot = new ElementSnapshot(Id);
        var path = new List<string>();
        var nodes = new Dictionary<string,object>();
        void Add(Element e)
        {
            if (e == null || e.Address == 0) return;
            var key = Id(e.Address);
            if (!nodes.ContainsKey(key)) nodes[key] = snapshot.Node(e);
        }
        Add(target);
        Add(hover);
        var parent = target;
        for (int depth=0; parent != null && parent.Address != 0; depth++)
        {
            if (depth >= 48 || path.Contains(Id(parent.Address))) { snapshot.Limited = true; break; }
            Add(parent);
            path.Add(Id(parent.Address));
            if (parent.Address == root) break;
            parent = snapshot.Read("parent", () => parent.Parent) as Element;
            if (parent == null || parent.Address == root || depth >= 5) continue;
            foreach (var sibling in snapshot.Children(parent,80))
                if (sibling?.IsVisible == true) Add(sibling);
        }
        var queue = new Queue<(Element Node,int Depth)>();
        var visited = new HashSet<long>();
        if (target != null) queue.Enqueue((target,0));
        while (queue.Count > 0)
        {
            var (e,depth) = queue.Dequeue();
            if (e == null || !visited.Add(e.Address)) continue;
            Add(e);
            if (depth >= 6) { if (e.ChildCount > 0) snapshot.Limited = true; continue; }
            foreach (var child in snapshot.Children(e,128))
            {
                if (visited.Count + queue.Count >= 512) { snapshot.Limited = true; break; }
                queue.Enqueue((child,depth+1));
            }
        }
        // Only report direct references to this path, never the entire pointer table.
        var links = hidden ? null : snapshot.Read("path links", () => {
            var addresses = path.ToHashSet();
            var slots = ui.M.ReadPointersArray(root,root+10000);
            return Enumerable.Range(0,slots.Count).Where(i => addresses.Contains(Id(slots[i])))
                .Select(i => new { offset = $"0x{i*8:X}", to = Id(slots[i]) }).ToArray();
        });
        var itemInspection = snapshot.Read("item inspection",()=>InspectCell(ui,target,hover,Id,snapshot));
        var navigation = snapshot.Navigation(ui);
        if (GameController.IngameState?.IngameUi?.Address != root)
            throw new InvalidOperationException("UI changed during capture");
        var window = GameController.Window.GetWindowRectangleTimeCache;
        return new {
            schema = "poe1-element/1", started, finished = DateTimeOffset.UtcNow, hidden,
            window = new { width = window.Width, height = window.Height }, cursor = new { x,y },
            root = Id(root), hover = Id(hover?.Address ?? 0), target = Id(target?.Address ?? 0), beforeClick = previous,
            targetToRoot = path, links, nodes, itemInspection, navigation, snapshot.Errors, snapshot.Limited
        };
    }
}
