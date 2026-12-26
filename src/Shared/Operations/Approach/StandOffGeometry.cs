using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Temporary minimum approach policy: nearest reachable stand with a fixed hull-to-rock
// gap and a free hatch. Access coordinates orient the search; they are not diver endpoints.
internal sealed class StandOffGeometry
{
    internal readonly List<Vector2> Candidates=new();
    private readonly record struct Interval(float First,float Last);
    internal IEnumerable<int> Scan(Vector2[] hull,Vector2 access,Vector2 current,
        IReadOnlyList<Vector2[]> physical,IReadOnlyList<Vector2[]> shipOnly,float clearance)
    {
        Candidates.Clear();
        if(hull.Length<3 || !GeometrySweep.Finite(access) || !float.IsFinite(clearance) || clearance<=0)yield break;
        float limit=hull.Max(v=>v.Length())*2+clearance+80;
        float extent=limit+hull.Max(v=>v.Length())+Math.Max(clearance,.75f);
        // Long edges can span the whole neighbourhood without a nearby vertex.
        var nearby=physical.Where(p=>p.Length>=3 && BoundsNear(p,access,extent)).ToArray();
        var prohibitions=shipOnly.Where(p=>p.Length>=3 && BoundsNear(p,access,extent)).ToArray();
        for(int direction=0;direction<33;direction++)
        {
            Vector2 delta=current-access;
            Vector2 ray=direction==0 && delta.LengthSquared()>.01f?Vector2.Normalize(delta):
                new(MathF.Cos(MathF.Tau*(direction-1)/32),MathF.Sin(MathF.Tau*(direction-1)/32));
            var intervals=new List<Interval>();
            foreach(var group in new[]{(nearby,clearance),(prohibitions,.75f)})
            foreach(var polygon in group.Item1)
            for(int i=0;i<polygon.Length;i++)
            {
                if(BlockedInterval(hull,access,ray,polygon[i],polygon[(i+1)%polygon.Length],group.Item2,limit,out float first,out float last))
                    intervals.Add(new(first,last));
                yield return 0;
            }
            float distance=0;
            foreach(var span in intervals.OrderBy(i=>i.First).Append(new(limit,limit)))
            {
                if(span.First>distance+.001f && distance<limit)
                {
                    var point=access+ray*distance;
                    bool inside=false;
                    foreach(var polygon in nearby.Concat(prohibitions))
                    {
                        if(Contains(polygon,point) || hull.Any(v=>Contains(polygon,point+v)))inside=true;
                        yield return 0;if(inside)break;
                    }
                    if(!inside)
                    {
                        if(!Candidates.Any(p=>Vector2.DistanceSquared(p,point)<.25f))Candidates.Add(point);
                        break;
                    }
                }
                distance=Math.Max(distance,span.Last+.02f);
                if(distance>limit)break;
            }
            yield return 0;
        }
    }
    // SAT on a ray gives the complete forbidden interval, including rock protrusions
    // between hull vertices. No point sampling, centre-distance or bounding-radius proxy.
    private static bool BlockedInterval(Vector2[] hull,Vector2 origin,Vector2 ray,Vector2 a,Vector2 b,
        float margin,float limit,out float first,out float last)
    {
        first=0;last=limit;
        for(int i=0;i<=hull.Length;i++)
        {
            var side=i==hull.Length?b-a:hull[(i+1)%hull.Length]-hull[i];
            if(side.LengthSquared()<1e-10f)continue;
            var axis=Vector2.Normalize(new(-side.Y,side.X));
            float low=float.PositiveInfinity,high=float.NegativeInfinity;
            foreach(var vertex in hull){float q=Vector2.Dot(vertex+origin,axis);low=Math.Min(low,q);high=Math.Max(high,q);}
            float pa=Vector2.Dot(a,axis),pb=Vector2.Dot(b,axis),speed=Vector2.Dot(ray,axis);
            float lo=Math.Min(pa,pb)-margin-high,hi=Math.Max(pa,pb)+margin-low;
            if(Math.Abs(speed)<1e-7f){if(lo>0 || hi<0)return false;continue;}
            float x=lo/speed,y=hi/speed;
            first=Math.Max(first,Math.Min(x,y));last=Math.Min(last,Math.Max(x,y));
            if(first>last)return false;
        }
        return true;
    }
    private static bool BoundsNear(Vector2[] p,Vector2 center,float radius)=>
        p.Min(v=>v.X)<=center.X+radius && p.Max(v=>v.X)>=center.X-radius &&
        p.Min(v=>v.Y)<=center.Y+radius && p.Max(v=>v.Y)>=center.Y-radius;
    internal static bool Contains(Vector2[] polygon,Vector2 point)
    {
        bool inside=false;
        for(int i=0,j=polygon.Length-1;i<polygon.Length;j=i++)
        {
            var a=polygon[i];var b=polygon[j];
            if((a.Y>point.Y)!=(b.Y>point.Y) && point.X<(b.X-a.X)*(point.Y-a.Y)/(b.Y-a.Y)+a.X)inside=!inside;
        }
        return inside;
    }
    internal static float HullDistance(Vector2[] hull,Vector2 position,Vector2 target)
    {
        if(Contains(hull,target-position))return 0;
        float best=float.PositiveInfinity;
        for(int i=0;i<hull.Length;i++)best=Math.Min(best,PointDistance(target,position+hull[i],position+hull[(i+1)%hull.Length]));
        return best;
    }
    private static float PointDistance(Vector2 p,Vector2 a,Vector2 b)
    {var d=b-a;float t=d.LengthSquared()<1e-10f?0:Math.Clamp(Vector2.Dot(p-a,d)/d.LengthSquared(),0,1);return Vector2.Distance(p,a+d*t);}
}
