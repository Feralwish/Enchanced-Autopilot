using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// A corridor has no authority over the helm. It supplies a target and, when
// available, a velocity to follow through the next part of the passage.
internal readonly record struct RouteGuidance(Vector2 Offset, Vector2? Velocity, bool ApproachStand)
{
    internal static RouteGuidance Select(LocalRoute navigation, in NavigationFrame scene,
        Vector2 requested, Vector2? velocity, bool berth, float elapsed)
    {
        var snapshot = scene.Physics;
        var offset = requested;
        if (scene.Complete)
            offset = navigation.Select(snapshot.Model, snapshot.State, scene.Hull, scene.Edges,
                requested, elapsed, movingIce:scene.MovingIce, preferredClearance:scene.Clearance,
                routePenalty:scene.Penalty,cruise:berth?null:velocity);
        else
            navigation.Reset();

        if (RouteLookahead.FollowingDetour(navigation.Active, berth, requested, offset))
        {
            berth = false;
            if (velocity.HasValue)
                velocity = RouteLookahead.CorridorVelocity(snapshot, navigation.Continuation, 0, new(snapshot.State.Position + offset, 0));
        }
        if(navigation.SpeedFraction<1 && !berth)velocity*=navigation.SpeedFraction;
        return new(offset, velocity, berth);
    }

    internal RouteGuidance WithFlow(in NavigationFrame scene, ReadOnlySpan<RouteFlow> currents)
    {
        if (currents.IsEmpty || Velocity is not {} desired) return this;
        var guided = RouteFlow.Guide(scene.Physics, Offset, desired, currents, scene.Hull, scene.Edges);
        return guided == desired ? this : new(Offset, guided, false);
    }
}
