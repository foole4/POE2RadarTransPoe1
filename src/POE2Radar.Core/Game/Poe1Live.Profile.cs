namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public readonly record struct AreaOffsets(int Tree,int Dimensions,int Grid);
    public Poe1Live NewProbe() => new(read,moduleBase);
    public AreaOffsets Detected => new(treeOffset,dimensionsOffset,gridOffset);
    public AreaOffsets Preferred { get; set; }

    // A profile is only an ordering hint. Every candidate passes the live reader's checks.
    static IEnumerable<int> Candidates(int start,int end,int preferred)
    {
        bool valid=preferred>=start && preferred<=end && (preferred-start)%8==0;
        if(valid) yield return preferred;
        for(int i=start;i<=end;i+=8)
            if(i!=preferred) yield return i;
    }
}
