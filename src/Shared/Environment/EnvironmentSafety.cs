using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Virtual ship-only obstacles. Unlike route costs, every later physical manoeuvre
// must respect these boundaries, including acoustic detours, combat and ice escapes.
internal static class EnvironmentSafety
{
    internal const float StandOff=10;
    private const int Sides=16;

    internal static IEnumerable<Vector2[]> Capture(IEnumerable<EnvironmentHazard> hazards,bool minimum,Vector2? goal)
    {
        foreach(var zone in hazards)
        {
            if(zone.Kind is not (EnvironmentKind.Crystal or EnvironmentKind.Vent or EnvironmentKind.Web))continue;
            var polygon=Envelope(zone,zone.Kind==EnvironmentKind.Web?zone.Margin:StandOff);
            if(zone.Kind!=EnvironmentKind.Web || !minimum || goal==null)
            {yield return polygon;continue;}
            // Preserve the agreed minimum-approach exception only near the mission.
            // Subtract an inscribed 80m circle: no exemption can leak beyond 80m.
            var remaining=polygon;
            for(int i=0;i<Sides && remaining.Length>=3;i++)
            {
                var normal=Direction(i*MathF.Tau/Sides);
                float plane=Vector2.Dot(goal.Value,normal)+80*MathF.Cos(MathF.PI/Sides);
                var outside=Clip(remaining,normal,plane,false);
                if(outside.Length>=3)yield return outside;
                remaining=Clip(remaining,normal,plane,true);
            }
        }
    }

    // Intersect tangent support planes. The resulting convex polygon contains
    // the complete rotated native shape plus its Euclidean stand-off; an inscribed
    // circle would silently reduce the required ten metres between vertices.
    internal static Vector2[] Envelope(EnvironmentHazard zone,float margin)
    {
        var points=new Vector2[Sides];
        var x=Direction(zone.Rotation);var y=new Vector2(-x.Y,x.X);
        float Support(Vector2 n)=>margin+(zone.Shape switch
        {
            EnvironmentShape.Circle=>zone.Radius,
            EnvironmentShape.Capsule=>zone.Radius+zone.HalfSize.Y*Math.Abs(Vector2.Dot(n,y)),
            _=>zone.HalfSize.X*Math.Abs(Vector2.Dot(n,x))+zone.HalfSize.Y*Math.Abs(Vector2.Dot(n,y))
        });
        for(int i=0;i<Sides;i++)
        {
            var a=Direction(i*MathF.Tau/Sides);var b=Direction((i+1)*MathF.Tau/Sides);
            float sa=Support(a),sb=Support(b),cross=a.X*b.Y-a.Y*b.X;
            points[i]=zone.Center+new Vector2((sa*b.Y-a.Y*sb)/cross,(a.X*sb-sa*b.X)/cross);
        }
        return points;
    }

    private static Vector2 Direction(float angle)=>new(MathF.Cos(angle),MathF.Sin(angle));
    private static Vector2[] Clip(Vector2[] polygon,Vector2 normal,float plane,bool inside)
    {
        var result=new List<Vector2>();
        var previous=polygon[^1];float before=Vector2.Dot(previous,normal)-plane;
        foreach(var current in polygon)
        {
            float after=Vector2.Dot(current,normal)-plane;
            bool a=inside?before<=0:before>=0,b=inside?after<=0:after>=0;
            if(a!=b)result.Add(previous+(current-previous)*(before/(before-after)));
            if(b)result.Add(current);
            previous=current;before=after;
        }
        // Tangencies are not area obstacles.
        if(result.Count<3)return Array.Empty<Vector2>();
        float area=0;var origin=result[0];
        for(int i=1;i+1<result.Count;i++)
        {var a=result[i]-origin;var b=result[i+1]-origin;area+=a.X*b.Y-a.Y*b.X;}
        return Math.Abs(area)<.00001f?Array.Empty<Vector2>():result.ToArray();
    }
}
