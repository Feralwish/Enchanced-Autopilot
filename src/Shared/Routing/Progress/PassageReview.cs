using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Only an observed stop on a conditional leg owns this clock. RouteState
// revokes it on leg changes. The ordinary travel watchdog stays paused.
internal sealed class PassageReview
{
    private const float Delay = 10;
    private object? obstacle;
    private int segment;
    private float bestDistance, seconds;
    private Vector2 anchor;
    internal GeometryNavigationJob? Search { get; private set; }
    internal bool Stalled => Search is { Finished:true, Success:false };

    internal void Reset()
    {
        obstacle = null;
        Search = null;
        seconds = 0;
    }

    internal bool Observe(object? blocker, ReadOnlySpan<Vector2> guide, int index,
        Vector2 position, Vector2 velocity, float elapsed, bool clearanceFailed=false)
    {
        if (blocker == null || (uint)index >= (uint)guide.Length ||
            !(elapsed > 0 && elapsed <= .5f) || !GeometrySweep.Finite(velocity) ||
            !GeometrySweep.Finite(position))
        {
            Reset();
            return false;
        }
        float distance = Vector2.Distance(position, guide[index]);
        // Small current corrections can cross the entry speed repeatedly.
        // Once settled, use actual travel, including lateral drift, to rearm.
        if (!ReferenceEquals(obstacle, blocker) || segment != index || distance <= bestDistance - 1 ||
            Vector2.DistanceSquared(position, anchor) > 4)
        {
            Reset();
            if (velocity.LengthSquared() > .2f * .2f) return false;
            obstacle = blocker;
            segment = index;
            anchor = position;
            bestDistance = distance;
            if(!clearanceFailed)return false;
        }
        if (Search != null || seconds >= Delay) return false;
        // The crew's window can start on approach. Once actually stationary
        // at that very obstruction, don't wait another ten seconds.
        if(clearanceFailed && velocity.LengthSquared()<=.2f*.2f)seconds=Delay;
        else seconds += elapsed;
        return seconds >= Delay;
    }

    internal void Start(GeometryNavigationJob search) => Search = search;
}
