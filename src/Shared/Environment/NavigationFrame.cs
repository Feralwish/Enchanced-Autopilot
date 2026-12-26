using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Borrowed for one decision. Never retain the world's buffers across a resurvey.
internal readonly ref struct NavigationFrame(
    PhysicsSnapshot physics, ReadOnlySpan<Vector2> hull, ReadOnlySpan<ObstacleEdge> edges,
    MovingIceBody[] movingIce, bool complete, float clearance, Func<Vector2,Vector2,float>? penalty)
{
    internal readonly PhysicsSnapshot Physics = physics;
    internal readonly ReadOnlySpan<Vector2> Hull = hull;
    internal readonly ReadOnlySpan<ObstacleEdge> Edges = edges;
    internal readonly MovingIceBody[] MovingIce = movingIce;
    internal readonly bool Complete = complete;
    internal readonly float Clearance = clearance;
    internal readonly Func<Vector2,Vector2,float>? Penalty = penalty;
}
