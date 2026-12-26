using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Immutable, bounded handoff of the actual remaining route. A temporary steering
// aim is not its end, but neither a mission stop nor a docking stop may be extended.
internal static class IceRouteContinuation
{
    internal const int MaximumPoints=24;

    internal static Vector2[] Capture(ReadOnlySpan<Vector2> nodes,int index)
    {
        if(nodes.IsEmpty)return [];
        index=Math.Clamp(index,0,nodes.Length-1);
        var result=nodes.Slice(index,Math.Min(MaximumPoints,nodes.Length-index)).ToArray();
        foreach(var point in result)if(!Finite(point))return [];
        return result;
    }

    // Absolute vertices, excluding the initial position. Clip by distance along
    // the polyline, rather than aiming directly through its corners. If no real
    // continuation is known, the existing bounded aim remains the stopping end.
    internal static Vector2[] Preview(Vector2 position,Vector2 route,ReadOnlySpan<Vector2> nodes,
        float previewDistance,float tailDistance=0)
    {
        if(!Finite(position)||!float.IsFinite(previewDistance)||!float.IsFinite(tailDistance))return [];
        float remaining=Math.Clamp(Math.Max(0,previewDistance)+Math.Max(0,tailDistance),0,640);
        if(remaining<=0)return [];
        if(nodes.IsEmpty)
        {
            if(!Finite(route)||route.LengthSquared()<.000001f)return [];
            float length=route.Length();
            return [position+route*(Math.Min(length,remaining)/length)];
        }
        var points=new List<Vector2>(Math.Min(MaximumPoints,nodes.Length));
        var previous=position;
        for(int i=0;i<nodes.Length&&i<MaximumPoints;i++)
        {
            var target=nodes[i];
            if(!Finite(target))return [];
            float length=Vector2.Distance(previous,target);
            if(length<.001f){previous=target;continue;}
            if(length>=remaining)
            {
                points.Add(Vector2.Lerp(previous,target,remaining/length));
                break;
            }
            points.Add(target);remaining-=length;previous=target;
        }
        return points.ToArray();
    }

    private static bool Finite(Vector2 point)=>float.IsFinite(point.X)&&float.IsFinite(point.Y);
}
