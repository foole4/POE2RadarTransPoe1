using System;
using System.Collections.Generic;
using System.Diagnostics;
using Hexa.NET.ImGui;
using Poe1LabelFeed;

namespace DevTree;

public partial class DevPlugin
{
    private bool _publishLabels;
    private Channel _labelChannel;
    private string _feedStatus = "";
    private long _rateStart, _retryFeed;
    private int _published;
    private double _frequency;

    private void DrawLabelFeed()
    {
        ImGui.Checkbox("Live labels to PoE1 Radar", ref _publishLabels);
        if (_publishLabels) ImGui.TextUnformatted(_feedStatus);
    }

    private void CloseFeed()
    {
        _labelChannel?.Dispose();
        _labelChannel = null;
        _published = 0;
        _frequency = 0;
        _rateStart = 0;
    }

    private void StreamLabels()
    {
        if (!_publishLabels)
        {
            if (_labelChannel != null) CloseFeed();
            return;
        }
        if (Environment.TickCount64 < _retryFeed) return;
        try
        {
            var state = GameController.IngameState;
            if (state == null || state.Address == 0 || state.IngameUi == null)
            {
                CloseFeed();
                _feedStatus = "Waiting for PoE1";
                return;
            }
            if (_labelChannel?.State != state.Address)
            {
                CloseFeed();
                _labelChannel = new Channel(state.Address,true);
            }
            long started = Stopwatch.GetTimestamp();
            var ui = state.IngameUi;
            var window = GameController.Window.GetWindowRectangleTimeCache;
            var rows = new List<Entry>();
            var seen = new HashSet<long>();
            foreach (var pair in ui.ItemsOnGroundLabelsVisible)
            {
                if (pair == null || !pair.IsVisible) continue;
                var owner = pair.ItemOnGround;
                var el = pair.Label;
                if (owner == null || owner.Address == 0 || el == null || el.Address == 0 || !el.IsVisible) continue;
                var box = el.GetClientRectCache;
                if (!(box.Width > 1 && box.Height > 1 && box.X >= 0 && box.Y >= 0 &&
                    box.X + box.Width <= window.Width && box.Y + box.Height <= window.Height)) continue;
                var path = owner.Path;
                if (string.IsNullOrEmpty(path) || !seen.Add(owner.Address)) continue;
                var text = el.Text;
                rows.Add(new Entry(owner.Address,el.Address,owner.Id,path,text?.Length > 256 ? text[..256] : text,
                    box.X,box.Y,box.Width,box.Height));
                if (rows.Count >= 1024) break;
            }
            long hover = UIHoverWithFallback?.Address ?? 0;
            long completed = Stopwatch.GetTimestamp();
            if (_rateStart == 0) _rateStart = started;
            _published++;
            double seconds = Stopwatch.GetElapsedTime(_rateStart,completed).TotalSeconds;
            if (seconds >= 1)
            {
                _frequency = _published/seconds;
                _rateStart = completed;
                _published = 0;
            }
            _labelChannel.Publish(new Frame(state.Address,started,completed,(int)window.Width,(int)window.Height,
                hover,_frequency,rows.ToArray()));
            _feedStatus = $"Live: {rows.Count} labels, {_frequency:F0} Hz";
        }
        catch (Exception ex)
        {
            CloseFeed();
            _feedStatus = "Live labels: " + ex.Message;
            _retryFeed = Environment.TickCount64 + 1000;
        }
    }
}
