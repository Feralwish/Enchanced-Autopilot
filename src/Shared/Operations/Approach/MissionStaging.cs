using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// An intermediate stop is useful only if it shortens the remaining approach.
// The complete ship, including any attached hulls, must fit along the whole leg.
internal static class MissionStaging
{
    internal static bool TryAdvance(Vector2[] hull,Vector2 from,Vector2 routePoint,Vector2 objective,
        ReadOnlySpan<ObstacleEdge> edges,Func<Vector2,Vector2,float>? penalty,out Vector2 stop)
    {
        stop=from;
        // The caller has verified the full observation. The spatial query may
        // be empty when an obstruction lies beyond this particular segment.
        if(hull.Length<3 || !GeometrySweep.Finite(from) ||
            !GeometrySweep.Finite(routePoint) || !GeometrySweep.Finite(objective))return false;
        float distance=Vector2.Distance(from,objective);
        float length=Vector2.Distance(from,routePoint);
        if(!float.IsFinite(length) || !float.IsFinite(distance) || length<4)return false;
        // A hull sweep to any shorter point is a subset of the same sweep.
        // Leave extra room for settling rather than aiming at the first contact.
        float lo=0,hi=1;
        while((hi-lo)*length>.25f)
        {
            float mid=(lo+hi)*.5f;
            if(mid==lo || mid==hi)break;
            if(Clear(hull,from,Vector2.Lerp(from,routePoint,mid),edges,2))lo=mid;
            else hi=mid;
        }
        float advance=lo*length;
        if(advance<4)return false;
        var candidate=Vector2.Lerp(from,routePoint,(advance-1)/length);
        float gain=distance-Vector2.Distance(candidate,objective);
        if(gain<2 || !Clear(hull,from,candidate,edges,2))return false;
        float cost=penalty?.Invoke(from,candidate)??0;
        if(!float.IsFinite(cost) || cost>=gain)return false;
        stop=candidate;return true;
    }

    internal static bool Overtaken(Vector2 from,Vector2 stop,Vector2 objective) =>
        Vector2.Distance(from,objective)+2<Vector2.Distance(stop,objective);

    // A survey is not an instruction to return to the point where it began.
    // Retain a selected rim or an existing stop until physically overtaken.
    internal static Vector2? SurveyAnchor(Vector2 from,Vector2 objective,Vector2? rim,Vector2? previous)
    {
        if(rim is {} edge && GeometrySweep.Finite(edge) && !Overtaken(from,edge,objective))return edge;
        if(previous is {} stop && GeometrySweep.Finite(stop) && !Overtaken(from,stop,objective))return stop;
        return null;
    }

    internal static bool Clear(Vector2[] hull,Vector2 from,Vector2 to,ReadOnlySpan<ObstacleEdge> edges,float margin)
    {
        foreach(var edge in edges)
            if(GeometrySweep.Intersects(hull,from,to,edge,0,0,margin))return false;
        return true;
    }
}
