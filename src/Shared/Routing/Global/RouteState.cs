using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// A planning job, its accepted leg and the terminal hold have different lifetimes.
// Replacing a leg never revokes a physical arrival or restarts the retry timer.
internal sealed class RouteState
{
    internal readonly RouteProgressState Progress = new();
    internal readonly PassageReview Passage = new();
    internal bool PassageStalled => ClearanceGuide != null && Passage.Stalled;
    internal int RouteGeneration { get; private set; }
    internal GeometryNavigationJob? GeometryJob { get; private set; }
    internal Vector2? PendingGoal => GeometryJob is { Finished: false } survey ? survey.Destination : null;
    internal FlightProfile? GeometryProfile { get; private set; }
    internal Vector2[]? GeometryPath { get; private set; }
    // Like native waypoints, conditional directions provide intent only. They
    // cannot establish a clear corridor, an approach stand or an arrival.
    internal Vector2[]? ClearanceGuide { get; private set; }
    internal Vector2[]? TravelNodes => GeometryPath ?? ClearanceGuide;
    internal bool GeometryFallback { get; private set; }
    internal bool GeometryApproach { get; private set; }
    internal bool GeometryBudgetLimited { get; private set; }
    internal Vector2? PlanningAnchor { get; private set; }
    internal Vector2? HoldAnchor { get; private set; }
    internal Vector2[]? ArrivalNodes { get; private set; }
    internal float UntilPath { get; private set; }

    internal void SetArrivalPoint(Vector2? point) => HoldAnchor = point;
    internal void Tick(float dt) => UntilPath -= dt;

    internal static bool CrossesGuide(ReadOnlySpan<Vector2> guide,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<Vector2> contour,float margin)
    {
        for(int i=1;i<guide.Length;i++)
        for(int j=0;j<contour.Length;j++)
            if(GeometrySweep.Intersects(hull,guide[i-1],guide[i],
                new(contour[j],contour[(j+1)%contour.Length],default),0,0,margin))return true;
        return false;
    }

    // Opening one of several obstructions warrants a new survey, never a
    // promotion of the hypothetical path to a verified one.
    internal bool RefreshClearance()
    {
        if(ClearanceGuide==null || GeometryJob==null)return false;
        if(!GeometryJob.ClearanceChanged(out bool sideOpening))
        {
            // A newly open side passage can make the negative survey stale.
            // Keep the guide and require another settled wait before retrying.
            if(sideOpening && Passage.Search!=null)Passage.Reset();
            return false;
        }
        ResetGeometry(retainObservation:true);
        InvalidateTransitPath();
        return true;
    }

    // Keep monitoring the original guide during a second, physical-only
    // survey. A failed search must not consume the opening notification.
    internal bool AcceptAlternative(GeometryNavigationJob alternative)
    {
        if (!ReferenceEquals(Passage.Search, alternative) || ClearanceGuide == null ||
            HoldAnchor != null || !alternative.Finished || !alternative.Success ||
            !ArrivalRoute.Valid(alternative.Route)) return false;
        GeometryJob = alternative;
        GeometryFallback = false;
        Complete(alternative);
        InvalidateTransitPath();
        return true;
    }

    internal void InvalidateArrival()
    {
        InvalidateTransitPath();
        HoldAnchor = null;
    }

    internal void InvalidateTransitPath()
    {
        ArrivalNodes = null;
        UntilPath = 0;
    }

    internal void AcceptTransitPath(Vector2[]? nodes)
    {
        ArrivalNodes = nodes;
        UntilPath = float.PositiveInfinity;
    }

    internal void SetNativeNodes(Vector2[] nodes)
    {
        ArrivalNodes = nodes;
        Progress.Restart(retainObservation: true);
    }

    internal void RejectNativeNodes() => ArrivalNodes = null;

    internal void ReplaceLeg(Vector2[]? leg)
    {
        Passage.Reset();
        if (!ReferenceEquals(TravelNodes, leg)) RouteGeneration++;
        ClearanceGuide = null;
        GeometryPath = leg;
        Progress.Restart(retainObservation: true);
    }

    internal void ResetGeometry(bool retainObservation = false)
    {
        Passage.Reset();
        if (TravelNodes != null) RouteGeneration++;
        GeometryJob = null;
        GeometryPath = null;
        ClearanceGuide = null;
        Progress.Restart(retainObservation);
        GeometryFallback = GeometryApproach = GeometryBudgetLimited = false;
        PlanningAnchor = null;
    }

    internal void ResetTransit(bool retainObservation)
    {
        ResetGeometry(retainObservation);
        Progress.ClearCounters();
        InvalidateTransitPath();
        HoldAnchor = null;
    }

    internal bool SelectProfile(FlightProfile profile, bool invalidateFirst)
    {
        if (GeometryProfile == profile) return false;
        bool invalidate = GeometryProfile.HasValue || invalidateFirst;
        GeometryProfile = profile;
        if (invalidate)
        {
            ResetGeometry();
            InvalidateTransitPath();
        }
        return invalidate;
    }

    internal void Begin(GeometryNavigationJob job, Vector2 position)
    {
        Passage.Reset();
        GeometryJob = job;
        GeometryBudgetLimited = false;
        PlanningAnchor = position;
    }

    internal void Complete(GeometryNavigationJob job)
    {
        if (!ReferenceEquals(GeometryJob, job) || !job.Finished)
            throw new InvalidOperationException("Cannot commit an inactive or unfinished navigation job.");
        PlanningAnchor = null;
        GeometryBudgetLimited = job.BudgetLimited;
        if (job.Success && ArrivalRoute.Valid(job.Route))
        {
            ReplaceLeg(job.Route);
            GeometryApproach = job.JointApproach;
        }
        else
        {
            GeometryFallback = true;
            if (job.ClearanceGuide is { Length: > 1 } guide && ArrivalRoute.Valid(guide))
            {
                ClearanceGuide = guide;
                RouteGeneration++;
                Progress.Restart(retainObservation: true);
            }
        }
    }
}
