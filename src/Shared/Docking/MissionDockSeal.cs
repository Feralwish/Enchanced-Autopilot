using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// At lock the native joint centres the hatches and disables collisions
// between the joined bodies. The two side rims may then share the strip
// where the scaled port rectangles overlap. Never use this for free travel.
internal static class MissionDockSeal
{
    internal static bool Fits(DockingGeometry g,float gap,Vector2 ownHalf,Vector2 otherHalf,
        Vector2 from,Vector2 to,ReadOnlySpan<Vector2> part,ObstacleEdge edge)
    {
        if(!edge.DockingFixture || edge.QueryBoundary || edge.ShipOnly || part.Length<3 ||
            !(gap>0) || !float.IsFinite(gap) || !GeometrySweep.Finite(ownHalf) || !GeometrySweep.Finite(otherHalf) ||
            to!=g.LockedPosition(gap) || !g.InRange(from) || Vector2.Dot(from-to,g.Normal)>0)return false;
        var tangent=new Vector2(-g.Normal.Y,g.Normal.X);
        float ownDepth=Vector2.Dot(ownHalf,Vector2.Abs(g.Normal));
        float targetDepth=Vector2.Dot(otherHalf,Vector2.Abs(g.Normal));
        if(gap<Math.Max(ownDepth,targetDepth) || gap>=ownDepth+targetDepth)return false;
        float halfOpening=Vector2.Dot(Vector2.Min(ownHalf,otherHalf),Vector2.Abs(tangent));
        float width=Math.Min(halfOpening,Vector2.Dot(g.Tolerance,Vector2.Abs(tangent)));
        if(!(width>0))return false;
        // Only a wall beside the hollow opening may meet the rim on that
        // same side. A roof crossing the hatch or a distant ledge fails.
        var a=edge.A-g.Port;var b=edge.B-g.Port;
        if(Vector2.Dot(a,tangent)<0)tangent=-tangent;
        float inner=Math.Min(Vector2.Dot(a,tangent),Vector2.Dot(b,tangent));
        float outer=Math.Max(Vector2.Dot(a,tangent),Vector2.Dot(b,tangent));
        float depth=-Math.Min(Vector2.Dot(a,g.Normal),Vector2.Dot(b,g.Normal));
        if(!(inner>=halfOpening-.001f && outer<=halfOpening+width+.001f &&
            depth<=targetDepth+.001f && depth+ownDepth>=gap-.001f))return false;
        foreach(var vertex in part)
        {
            var local=vertex-g.Offset;
            float lateral=Vector2.Dot(local,tangent);
            if(!(lateral>=halfOpening*.5f && lateral<=halfOpening+2*width &&
                Vector2.Dot(local,g.Normal)<=ownDepth+.001f))return false;
        }
        return from==to || !GeometrySweep.Intersects(part,from,from,edge,0,0,0);
    }
}
