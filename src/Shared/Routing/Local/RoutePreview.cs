using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal static class RoutePreview
{
    internal static float Distance(PhysicsSnapshot snapshot, ReadOnlySpan<Vector2> hull, bool advance)
    {
        float distance = RouteLookahead.CruiseDistance(snapshot.Model, snapshot.State, advance);
        if (!advance) return distance;
        // The extra hundred metres start at the outer edge of the hull.
        float radiusSquared = 0;
        foreach (var point in hull) radiusSquared = Math.Max(radiusSquared, point.LengthSquared());
        return Math.Min(320, Math.Max(distance, 100 + MathF.Sqrt(radiusSquared)));
    }
}
