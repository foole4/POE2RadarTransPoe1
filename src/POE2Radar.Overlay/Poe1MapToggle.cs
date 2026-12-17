namespace POE2Radar.Overlay;

/// <summary>Follow rising edges while the game owns focus. F8 only changes the overlay.</summary>
public sealed class Poe1MapToggle
{
    bool focused, tabDown, syncDown;
    public bool Open { get; private set; }

    public bool Update(bool active, bool tab, bool sync, bool modified)
    {
        bool toggle = active && focused && !modified && ((tab && !tabDown) || (sync && !syncDown));
        focused = active;
        tabDown = tab;
        syncDown = sync;
        if (toggle) Open = !Open;
        return toggle;
    }
}
