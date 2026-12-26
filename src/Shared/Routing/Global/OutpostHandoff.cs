using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal static class OutpostHandoff
{
    // Same upper bound as the ordinary braking handoff. A slow vessel need
    // not stop at an intermediate waypoint when a verified leg continues.
    internal const float MaxDistance = 40;

    // A rounded turn can enter the final corridor outside the ordinary
    // five-metre graph tolerance. Reuse the physical re-entry test (including
    // moving edges) without advancing the cursor or authorizing a stop.
    internal static bool CanJoinLastLeg(ReadOnlySpan<Vector2> nodes,int index,Vector2 position,
        ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges)
    {
        if(index<1 || index!=nodes.Length-2 ||
            Vector2.DistanceSquared(position,nodes[^1])>MaxDistance*MaxDistance)return false;
        var last=nodes[^1]-nodes[index];
        return Vector2.Dot(last,position-nodes[index])>0 && Vector2.Dot(last,nodes[^1]-position)>0 &&
            RouteProgressCursor.Advance(nodes,index,position,hull,edges,rejoining:true)==nodes.Length-1;
    }

    internal static bool ContinuesForward(Vector2 position, Vector2 velocity, Vector2 waypoint,
        Vector2 staging, ReadOnlySpan<Vector2> hull, ReadOnlySpan<ObstacleEdge> edges, Vector2? closing=null)
    {
        var leg = waypoint-position;
        var course = staging-position;
        if (!GeometrySweep.Finite(staging) || !GeometrySweep.Finite(velocity) ||
            Vector2.Dot(velocity,course)<=0 || Vector2.Dot(leg,staging-waypoint)<=0) return false;
        // Never skip a turn to reach the station. The waypoint must remain
        // inside the vessel's swept beam along the direct approach.
        float length=course.Length();
        if (!float.IsFinite(length) || length<=0) return false;
        var normal=new Vector2(-course.Y,course.X)/length;
        float offset=Vector2.Dot(leg,normal);
        var end=closing??staging;
        if(!GeometrySweep.Finite(end))return false;
        Vector2 min=Vector2.Zero,max=Vector2.Zero;
        float lo=0,hi=0;
        foreach(var point in hull)
        {
            min=Vector2.Min(min,point);
            max=Vector2.Max(max,point);
            float projection=Vector2.Dot(point,normal);
            lo=Math.Min(lo,projection);
            hi=Math.Max(hi,projection);
        }
        if (offset<lo || offset>hi) return false;
        // Reject moving obstacles unless at least one axis separates them
        // from the entire swept approach and they cannot close that gap.
        min+=Vector2.Min(position,Vector2.Min(staging,end))-new Vector2(.75f);
        max+=Vector2.Max(position,Vector2.Max(staging,end))+new Vector2(.75f);
        foreach(var edge in edges)
        {
            var v=edge.Velocity;
            if(v.LengthSquared()<.000001f)continue;
            if(!GeometrySweep.Finite(v))return false;
            var a=Vector2.Min(edge.A,edge.B);
            var b=Vector2.Max(edge.A,edge.B);
            if(b.X<min.X && v.X<=0 || a.X>max.X && v.X>=0 ||
               b.Y<min.Y && v.Y<=0 || a.Y>max.Y && v.Y>=0)continue;
            return false;
        }
        return RouteProgressCursor.CanFinish(position,staging,length+.01f,hull,edges,true,false);
    }
}
