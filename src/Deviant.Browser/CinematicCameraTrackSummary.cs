using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>Presence of decoded keyed primary camera channels, not a projection/playback qualification.
/// Alternatives count once per action. Incomplete lists or the optional scan cap retain positive observations.</summary>
public readonly record struct CinematicCameraTrackSummary(int ObservedActions,bool Complete)
{
    public const int MaximumInspectedCurves=16384;

    public static CinematicCameraTrackSummary Inspect(MovieTimelineDocument document,CancellationToken token=default,
        int maximumCurves=MaximumInspectedCurves)
    {
        ArgumentNullException.ThrowIfNull(document);token.ThrowIfCancellationRequested();
        if(maximumCurves is <1 or >MaximumInspectedCurves)throw new ArgumentOutOfRangeException(nameof(maximumCurves));
        int observed=0,inspected=0;
        foreach(var action in document.Actions)
        {
            token.ThrowIfCancellationRequested();
            if(action is not {ClassId:0xfbc,Shot:{} shot})continue;
            bool found=false;
            foreach(var entry in shot.Shots)
            {
                token.ThrowIfCancellationRequested();
                if(entry.Primary.PresentRaw!=1)continue;
                foreach(var curve in entry.Primary.Curves)
                {
                    token.ThrowIfCancellationRequested();
                    if(inspected==maximumCurves)return new(observed,false);
                    inspected++;
                    if(curve.PresentRaw==1&&curve.Keys.Count>0&&
                        curve.Name is "Pos X" or "Pos Y" or "Pos Z" or "Rot X" or "Rot Y" or "Rot Z" or "Fov")
                    {found=true;break;}
                }
                if(found)break;
            }
            if(found)observed++;
        }
        return new(observed,document.Complete);
    }
}