using System;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

/// <summary>World simulation coordinates. Velocity translates both endpoints in sim units/second.</summary>
public readonly record struct ObstacleEdge(Vector2 A, Vector2 B, Vector2 Velocity)
{
    // Navigation prohibitions are not physical walls for swimmers.
    public bool ShipOnly { get; init; }
    // Bounds of the current sensor query move with the vessel. They still constrain
    // safety, but their motion is not a change of the physical scene being compared.
    public bool QueryBoundary { get; init; }
    public bool DockingFixture { get; init; }
}

public static class GeometrySweep
{
    internal static float SurveyRadius(float speed,float hullRadius) =>
        Math.Clamp(speed * 12 + hullRadius * 2 + 20, 60, 180);

    public static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);

    /// <summary>
    /// Continuous collision of a translating convex hull and translating line segment.
    /// SAT on the Minkowski sum of the hull and movement segment prevents step tunnelling.
    /// Clearance expands projected intervals conservatively; no sampling of hull vertices.
    /// </summary>
    public static bool Intersects(ReadOnlySpan<Vector2> hull, Vector2 start, Vector2 end,
        ObstacleEdge edge, float timeStart, float duration, float clearance)
    {
        if (hull.Length < 3 || !Finite(start) || !Finite(end) || !Finite(edge.A)
            || !Finite(edge.B) || !Finite(edge.Velocity) || !float.IsFinite(timeStart)
            || !float.IsFinite(duration) || duration < 0 || !float.IsFinite(clearance) || clearance < 0)
            return true;
        Vector2 a = edge.A + edge.Velocity * timeStart;
        Vector2 b = edge.B + edge.Velocity * timeStart;
        Vector2 movement = end - start - edge.Velocity * duration;
        Vector2 minBounds = new(float.PositiveInfinity), maxBounds = new(float.NegativeInfinity);
        foreach (Vector2 vertex in hull)
        {
            if (!Finite(vertex)) return true;
            minBounds = Vector2.Min(minBounds, vertex + start);
            maxBounds = Vector2.Max(maxBounds, vertex + start);
        }
        minBounds += Vector2.Min(Vector2.Zero, movement) - new Vector2(clearance);
        maxBounds += Vector2.Max(Vector2.Zero, movement) + new Vector2(clearance);
        if (maxBounds.X < MathF.Min(a.X, b.X) || MathF.Max(a.X, b.X) < minBounds.X
            || maxBounds.Y < MathF.Min(a.Y, b.Y) || MathF.Max(a.Y, b.Y) < minBounds.Y) return false;
        for (int i = 0; i < hull.Length; i++)
        {
            if (!Finite(hull[i])) return true;
            Vector2 side = hull[(i + 1) % hull.Length] - hull[i];
            if (Separated(hull, start, movement, a, b, new Vector2(-side.Y, side.X), clearance)) return false;
        }
        Vector2 obstacleSide = b - a;
        if (Separated(hull, start, movement, a, b, new Vector2(-obstacleSide.Y, obstacleSide.X), clearance)) return false;
        if (Separated(hull, start, movement, a, b, new Vector2(-movement.Y, movement.X), clearance)) return false;
        return true;
    }

    // A clearance margin must not trap a physically separated ship. Permit parallel
    // motion/retreat within that margin, while still rejecting motion toward contact.
    public static bool SafeMotion(ReadOnlySpan<Vector2> hull, Vector2 start, Vector2 end,
        ObstacleEdge edge, float timeStart, float duration, float clearance)
    {
        if (hull.Length<3 || !Finite(start) || !Finite(end) || !Finite(edge.A) || !Finite(edge.B) || !Finite(edge.Velocity) ||
            !float.IsFinite(timeStart) || !float.IsFinite(duration) || duration<0 || !float.IsFinite(clearance) || clearance<0) return false;
        if (!Intersects(hull,start,end,edge,timeStart,duration,clearance)) return true;
        Vector2 a=edge.A+edge.Velocity*timeStart,b=edge.B+edge.Velocity*timeStart;
        float gap=Separation(hull,start,a,b,out Vector2 normal);
        if (gap >= 0 && !Intersects(hull,start,end,edge,timeStart,duration,Math.Max(0,Math.Min(clearance,gap-.001f))))
            return true;
        // An exact initial contact also needs this outward-only test: SAT includes
        // its t=0 endpoint, so a zero-clearance sweep still reports that contact.
        // An initial envelope/contact overlap can exceed a fixed depth tolerance.
        // Its depth is not evidence of a new collision. Permit strictly outward
        // recovery only; all other edges and the entire stopping forecast still apply.
        Vector2 relative=end-start-edge.Velocity*duration;
        if (Vector2.Dot(relative,normal)<=.000001f) return false;
        float mid=Separation(hull,start+relative*.5f,a,b,out _);
        float finish=Separation(hull,start+relative,a,b,out _);
        return mid>=gap && finish>gap;
    }
    private static float Separation(ReadOnlySpan<Vector2> hull, Vector2 position,Vector2 a,Vector2 b,out Vector2 outward)
    {
        float best=float.NegativeInfinity;outward=Vector2.Zero;
        for(int i=0;i<=hull.Length;i++)
        {
            Vector2 side=i==hull.Length ? b-a : hull[(i+1)%hull.Length]-hull[i];
            if(side.LengthSquared()<1e-10f)continue;
            Vector2 axis=Vector2.Normalize(new Vector2(-side.Y,side.X));
            float min=float.PositiveInfinity,max=float.NegativeInfinity;
            foreach(var vertex in hull){float v=Vector2.Dot(vertex+position,axis);min=Math.Min(min,v);max=Math.Max(max,v);}
            float pa=Vector2.Dot(a,axis),pb=Vector2.Dot(b,axis);
            float left=min-Math.Max(pa,pb),right=Math.Min(pa,pb)-max;
            float gap=Math.Max(left,right);
            if(gap>best){best=gap;outward=left>=right?axis:-axis;}
        }
        return best;
    }

    private static bool Separated(ReadOnlySpan<Vector2> hull, Vector2 start, Vector2 movement,
        Vector2 a, Vector2 b, Vector2 axis, float clearance)
    {
        float lengthSquared = axis.LengthSquared();
        if (lengthSquared < 1e-12f) return false;
        // All projections share the same scale; normalize only the clearance.
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        foreach (Vector2 vertex in hull)
        {
            float p = Vector2.Dot(vertex + start, axis);
            min = MathF.Min(min, p); max = MathF.Max(max, p);
        }
        float shift = Vector2.Dot(movement, axis);
        min += MathF.Min(0, shift); max += MathF.Max(0, shift);
        float pa = Vector2.Dot(a, axis), pb = Vector2.Dot(b, axis);
        float padding = clearance * MathF.Sqrt(lengthSquared);
        return max + padding < MathF.Min(pa, pb) || MathF.Max(pa, pb) + padding < min;
    }
}
