using System.Diagnostics;

namespace EnhancedAutopilot.Prototype;

internal static partial class RoutePlanner
{
    // PrepareGeometryRoute owns the step on a planning frame.
    internal static double AdvanceSearch(GeometryNavigationJob? job, float untilPlan, float dt, bool sonarAvailable)
    {
        if (!sonarAvailable || !(untilPlan > dt + .00001f) || job is not { Finished: false }) return 0;
        long started = Stopwatch.GetTimestamp();
        job.Step(1);
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
}
