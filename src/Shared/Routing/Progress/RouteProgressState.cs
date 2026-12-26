using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// One observer per vessel. The clock and scene are supplied by the game adapter.
internal sealed class RouteProgressState
{
    private readonly RouteProgressWatchdog watchdog = new();
    internal int GeometryIndex { get; private set; }
    internal float Stuck { get; private set; }
    internal int Recovery { get; private set; }
    internal int RouteRetryFailures { get; private set; }
    internal double RouteRetryAt { get; private set; } = double.NaN;
    private double sceneCheckAt;
    private ulong scene;

    internal void Restart(bool retainObservation = false)
    {
        GeometryIndex = 0;
        if (!retainObservation) ResetObservation();
    }

    internal void ResetObservation() => watchdog.Reset();

    internal void ClearCounters()
    {
        Available();
        Stuck = 0;
        Recovery = 0;
    }

    internal int Advance(ReadOnlySpan<Vector2> nodes, Vector2 position, ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges, bool suspended, bool rejoining)
    {
        GeometryIndex = RouteProgressCursor.Advance(nodes, GeometryIndex, position, hull, edges,
            suspended: suspended, rejoining: rejoining || watchdog.Rejoining);
        return GeometryIndex;
    }

    internal bool Observe(Vector2[] nodes, int index, Vector2 position, float elapsed,
        bool travelling, bool diverted, bool? reconnected)
    {
        bool recalculate = watchdog.Observe(nodes, index, position, elapsed, travelling, diverted, reconnected);
        Stuck = watchdog.StalledSeconds;
        if (Stuck == 0) Recovery = 0;
        if (recalculate) Recovery++;
        return recalculate;
    }

    internal void Available()
    {
        RouteRetryAt = double.NaN;
        RouteRetryFailures = 0;
        sceneCheckAt = 0;
        scene = 0;
    }

    internal void ScheduleRetry(double now, Func<ulong> observeScene)
    {
        if (!double.IsNaN(RouteRetryAt)) return;
        scene = observeScene();
        RouteRetryAt = now + Math.Min(30, 5 * (1 << Math.Min(RouteRetryFailures, 3)));
        sceneCheckAt = now + 1;
        RouteRetryFailures = Math.Min(RouteRetryFailures + 1, 4);
    }

    internal bool RetryDue(double now, Func<ulong> observeScene)
    {
        if (double.IsNaN(RouteRetryAt)) return false;
        if (now < RouteRetryAt)
        {
            if (now < sceneCheckAt) return false;
            sceneCheckAt = now + 1;
            if (observeScene() == scene) return false;
        }
        RouteRetryAt = double.NaN;
        return true;
    }
}
