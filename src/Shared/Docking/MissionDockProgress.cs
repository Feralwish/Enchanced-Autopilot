namespace EnhancedAutopilot.Prototype;

// Measure useful travel in the current leg. A countdown or a manual wait
// inside the coupling window must never look like an obstructed approach.
internal sealed class MissionDockProgress
{
    private float best=float.PositiveInfinity, idle;
    private bool closing;
    internal static bool ApproachSpeed(bool settled,bool crewBerth)=>!settled && !crewBerth;
    internal static bool Settled(bool previouslySettled,float errorSquared,float speedSquared)=>
        previouslySettled ? errorSquared<4 && speedSquared<.09f : errorSquared<1 && speedSquared<.04f;
    internal bool Abandon(float distance,bool final,bool ready,bool obstructed,float elapsed)
    {
        if(!float.IsFinite(distance))return true;
        if(ready || closing!=final || distance<best-(final?.04f:.25f))
        {
            best=distance;
            closing=final;
            idle=0;
        }
        else idle+=Math.Clamp(elapsed,0,.5f);
        return !ready && idle>=(obstructed?2:final?10:7);
    }
}
