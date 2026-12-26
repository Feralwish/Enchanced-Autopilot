using System.Numerics;
namespace EnhancedAutopilot.Prototype;

// Preference only: hard swept-hull proofs remain the callers' responsibility.
internal static class RouteComfort
{
    internal static float PointPenalty(ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 point,float preferredClearance,GeometryIndex? geometry=null)
    {
        if(!float.IsFinite(preferredClearance)||preferredClearance<=0||hull.Length<3)return 0;
        float nearest=preferredClearance*preferredClearance;
        Vector2 low=new(float.PositiveInfinity),high=new(float.NegativeInfinity);
        foreach(var vertex in hull){low=Vector2.Min(low,vertex+point);high=Vector2.Max(high,vertex+point);}
        foreach(var edge in (geometry??GeometryIndex.Get(edges)).Query(hull,point,point,clearance:preferredClearance))
        {
            if(edge.QueryBoundary||edge.ShipOnly||edge.Velocity.LengthSquared()>1e-6f)continue;
            if(high.X+preferredClearance<Math.Min(edge.A.X,edge.B.X)||low.X-preferredClearance>Math.Max(edge.A.X,edge.B.X)||
                high.Y+preferredClearance<Math.Min(edge.A.Y,edge.B.Y)||low.Y-preferredClearance>Math.Max(edge.A.Y,edge.B.Y))continue;
            if(GeometrySweep.Intersects(hull,point,point,edge,0,0,0)){nearest=0;break;}
            for(int i=0;i<hull.Length;i++)
            {
                Vector2 a=hull[i]+point,b=hull[(i+1)%hull.Length]+point;
                nearest=Math.Min(nearest,DistanceSquared(a,edge.A,edge.B));
                nearest=Math.Min(nearest,DistanceSquared(edge.A,a,b));
                nearest=Math.Min(nearest,DistanceSquared(edge.B,a,b));
            }
        }
        return RouteMetric.Room(MathF.Sqrt(nearest),preferredClearance);
    }
    private static float DistanceSquared(Vector2 p,Vector2 a,Vector2 b)
    {
        Vector2 delta=b-a;float square=delta.LengthSquared();
        return Vector2.DistanceSquared(p,square>1e-10f?a+delta*Math.Clamp(Vector2.Dot(p-a,delta)/square,0,1):a);
    }
    internal static float Penalty(ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 from,Vector2 to,float preferredClearance,Func<Vector2,Vector2,float>? routePenalty=null,GeometryIndex? geometry=null)
    {
        float penalty=0;
        if(float.IsFinite(preferredClearance)&&preferredClearance>0)
        {
            float length=Vector2.Distance(from,to);
            float spacing=Math.Max(2,preferredClearance*.5f);
            int steps=Math.Clamp((int)MathF.Ceiling(length/spacing),1,5);
            geometry??=GeometryIndex.Get(edges);
            for(int i=0;i<steps;i++)penalty+=PointPenalty(hull,edges,Vector2.Lerp(from,to,(i+.5f)/steps),preferredClearance,geometry)/steps;
            // A long shortcut can straddle a short projection between all five
            // samples. Charge one local pinch, not a narrow corridor along the
            // entire ray. No change to swept collision limits or reachability.
            if(length>steps*spacing && hull.Length>=3)
            {
                float margin=preferredClearance*.5f;
                float pinch=Math.Min(.75f,1.5f*preferredClearance/length);
                if(penalty<pinch)
                    foreach(var edge in geometry.Query(hull,from,to,clearance:margin))
                    {
                        if(edge.QueryBoundary || edge.ShipOnly || edge.Velocity.LengthSquared()>1e-6f)continue;
                        if(!GeometrySweep.Intersects(hull,from,to,edge,0,0,margin))continue;
                        penalty=pinch;
                        break;
                    }
            }
        }
        float environmental=routePenalty?.Invoke(from,to)??0;
        return penalty+RouteMetric.Environment(environmental);
    }
    internal static float Cost(ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 from,Vector2 to,float preferredClearance,Func<Vector2,Vector2,float>? routePenalty=null,GeometryIndex? geometry=null,
        RouteMetric metric=default)
        =>RouteMetric.Weighted(metric.Seconds(to-from),Penalty(hull,edges,from,to,preferredClearance,routePenalty,geometry),0);
}
