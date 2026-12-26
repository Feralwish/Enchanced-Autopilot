using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal static class ArrivalRoute
{
    // Prefer bringing the whole hull into the exit area, so the stern
    // clears the last narrow passage. When space is tight the centre still
    // has to stay inside the vanilla 60 m radius. No such limit for ports.
    internal static float ExitRadius(ReadOnlySpan<Vector2> hull)
    {
        float extent=0;
        foreach(var vertex in hull)extent=Math.Max(extent,vertex.Length());
        return Math.Max(0,50-extent);
    }

    internal static float ApproachRadius(float nominal, bool levelExit, int ring)
        => levelExit ? Math.Clamp(nominal,0,50)*(1-ring*.5f)+25*ring : nominal+ring*15;

    internal static bool Valid(ReadOnlySpan<Vector2> nodes)
    {
        if(nodes.IsEmpty)return false;
        foreach(var p in nodes)if(!float.IsFinite(p.LengthSquared()))return false;
        return true;
    }

    // Retain the native route, ending at its first entry into the arrival radius.
    public static Vector2[] StopBefore(ReadOnlySpan<Vector2> nodes, Vector2 current, Vector2 destination, float radius)
    {
        // Never skip an invalid waypoint. Joining its neighbours could
        // create a shortcut across rock, even when both endpoints are valid.
        if(!Valid(nodes) || !float.IsFinite(radius) || radius<0 ||
           !float.IsFinite(Vector2.DistanceSquared(current,destination)))return Array.Empty<Vector2>();
        if(Vector2.Distance(current,destination)<=radius)return new[]{current};
        var result=new List<Vector2>();
        Vector2 previous=current;
        foreach(var node in nodes)
        {
            Vector2 delta=node-previous, relative=previous-destination;
            float a=delta.LengthSquared(),b=2*Vector2.Dot(relative,delta),c=relative.LengthSquared()-radius*radius;
            float discriminant=b*b-4*a*c;
            if(a>1e-8f && discriminant>=0)
            {
                float t=(-b-MathF.Sqrt(discriminant))/(2*a);
                if(t>=0 && t<=1){result.Add(previous+delta*t);return result.ToArray();}
            }
            result.Add(node);previous=node;
        }
        return result.ToArray();
    }
}
