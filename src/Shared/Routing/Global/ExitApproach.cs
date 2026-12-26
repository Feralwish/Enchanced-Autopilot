using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal static class ExitApproach
{
    // Same outer approach ring as the geometry planner. It leaves 10 m of
    // clearance inside the game's point exit. Arrival itself is confirmed by
    // Submarine.AtEndExit, never inferred from reaching a graph node.
    private static readonly float Outer=ArrivalRoute.ApproachRadius(0,true,2);

    internal static bool Inside(Vector2 point,Vector2 destination) =>
        Vector2.DistanceSquared(point,destination)<=(Outer+.01f)*(Outer+.01f);

    // The game's exit also includes a narrow strip beyond the preferred
    // approach ring. Do not push into rock for extra clearance the hull
    // cannot have if the actual submarine already qualifies for transition.
    internal static bool TryStop(Vector2 position,Vector2 destination,ref Vector2 target,float tolerance,
        ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,bool complete,bool diverted,bool confirmed)
    {
        if(Inside(target,destination) &&
            RouteProgressCursor.CanFinish(position,target,tolerance,hull,edges,complete,diverted))return true;
        if(!confirmed || !RouteProgressCursor.CanFinish(position,position,0,hull,edges,complete,diverted))return false;
        target=position;
        return true;
    }

    internal static Vector2[] Trim(ReadOnlySpan<Vector2> nodes,Vector2 current,Vector2 destination,
        float nominal,bool pointExit)
    {
        var path=ArrivalRoute.StopBefore(nodes,current,destination,nominal);
        if(!pointExit || path.Length==0 || Inside(path[^1],destination))return path;

        // A native path only reaches the nearest waypoint. It can miss the
        // nominal circle, pass through a usable outer ring, then go beyond it.
        path=ArrivalRoute.StopBefore(nodes,current,destination,Outer);
        if(path.Length==0 || Inside(path[^1],destination))return path;
        var delta=path[^1]-destination;
        if(!float.IsFinite(delta.LengthSquared()))return [];
        // Keep the entire native route. This extra leg is only an aim for
        // the local planner, with the usual hull sweep, obstacle and ice checks.
        var entry=destination+Vector2.Normalize(delta)*Outer;
        Array.Resize(ref path,path.Length+1);
        path[^1]=entry;
        return path;
    }
}
