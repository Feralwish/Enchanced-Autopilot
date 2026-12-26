using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// A waiting position is a reachable hull position. It makes no claim that a
// diver can pass a closed entrance. The local survey can resume when it opens.
internal static class StandbyGeometry
{
    // Test a stationary hull against the whole nominal stroke of a drifting
    // obstacle. The unit interval spans its two extremes, not one game second.
    // This ranks possible berths only. Live motion still needs its own proof.
    internal static void AddStroke(List<ObstacleEdge> strokes,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 position,Vector2 origin,Vector2 amplitude)
    {
        if(amplitude==Vector2.Zero)return;
        Vector2 offset=origin-position-amplitude;
        foreach(var edge in edges)strokes.Add(new(edge.A+offset,edge.B+offset,2*amplitude));
    }

    internal static bool Exposed(Vector2[] hull,Vector2 point,ReadOnlySpan<ObstacleEdge> strokes,float margin=2)
    {
        foreach(var edge in strokes)
            if(GeometrySweep.Intersects(hull,point,point,edge,0,1,margin))return true;
        return false;
    }

    // A distance stop in the stroke ranks behind all three ordinary rings.
    // It remains an option when the sheltered side cannot be reached.
    internal static float DistanceStopCost(Vector2[] hull,Vector2 point,int ring,
        ReadOnlySpan<ObstacleEdge> strokes,float margin) =>
        20f * (ring + (Exposed(hull,point,strokes,margin) ? 3 : 0));

    // Only a distance stop has latitude to move. Preserve its range, then
    // expand away from the work site if the entire local arc is occupied.
    internal static bool TrySheltered(Vector2[] hull,Vector2 from,Vector2 target,Vector2 original,
        ReadOnlySpan<ObstacleEdge> strokes,Func<Vector2,bool> canWait,out Vector2 berth)
    {
        berth=original;
        Vector2 delta=original-target;
        float range=delta.Length();
        if(hull.Length<3 || !GeometrySweep.Finite(from) || !float.IsFinite(range) || range<1 ||
            !Exposed(hull,original,strokes))return false;
        Vector2 outward=delta/range;
        Vector2 tangent=new(-outward.Y,outward.X);
        // Keep the new stop inside the normal final approach envelope. Check
        // the nearer side first. Bound expensive braking checks in dense scenes.
        if(Vector2.Dot(tangent,from-original)<0)tangent=-tangent;
        int remaining=6;
        for(int extra=0;extra<=30;extra+=5)
        for(int offset=0;offset<=30;offset+=5)
        for(int sign=1;sign>=(offset==0?1:-1);sign-=2)
        {
            if(extra==0 && offset==0)continue;
            var point=target+Vector2.Normalize(delta+tangent*(offset*sign))*(range+extra);
            if(Vector2.DistanceSquared(point,from)>35*35 || Vector2.DistanceSquared(point,original)>35*35 ||
                Exposed(hull,point,strokes))continue;
            if(canWait(point)){berth=point;return true;}
            if(--remaining==0)return false;
        }
        return false;
    }

    // A native graph endpoint inside fixed terrain is not a valid place to
    // take a submarine. Missing data or a moving body is not such evidence.
    internal static bool Embedded(Vector2[] hull,Vector2 point,ReadOnlySpan<ObstacleEdge> edges)
    {
        foreach(var edge in edges)
            if(!edge.QueryBoundary && !edge.ShipOnly && edge.Velocity==Vector2.Zero &&
                GeometrySweep.Intersects(hull,point,point,edge,0,0,0))return true;
        return false;
    }

    // Both route planners can end in front of a fissure without any cave
    // metadata. A distant endpoint alone is normal for an open deposit.
    // Stage on the rim only when the hull cannot traverse the remaining
    // approach to within the range of the ordinary local berth samples.
    internal static bool NeedsRim(Vector2[] hull,Vector2 end,Vector2 target,ReadOnlySpan<ObstacleEdge> edges,
        out bool embedded)
    {
        embedded=false;
        if(hull.Length<3 || !GeometrySweep.Finite(end) || !GeometrySweep.Finite(target))return false;
        var index=GeometryIndex.Get(edges);
        embedded=Embedded(hull,end,index.Query(hull,end,end));
        if(embedded)return true;
        float distance=Vector2.Distance(end,target);
        float close=hull.Max(v=>v.Length())+14;
        if(distance<=close)return false;
        var approach=target+(end-target)*(close/distance);
        foreach(var edge in index.Query(hull,end,approach,clearance:1))
            if(!edge.QueryBoundary && edge.Velocity==Vector2.Zero &&
                GeometrySweep.Intersects(hull,end,approach,edge,0,0,1))return true;
        return false;
    }

    // Compare to the selected berth, not a drifted vessel position. A
    // released edge of one of two overlapping bodies need not open a route.
    internal static bool Improves(Vector2 prior,Vector2 candidate,Vector2 target)=>
        Vector2.Distance(candidate,target)+2<Vector2.Distance(prior,target);

    // A ship pushed against a wall cannot start a clearance sweep. The same
    // opening may be usable as soon as the ship recovers its holding position.
    // A positive result only defers the survey, never authorizes movement.
    internal static bool RetryFromBerth(Vector2[] hull,Vector2 position,Vector2 berth,Vector2 target,
        ReadOnlySpan<ObstacleEdge> edges,Func<Vector2,Vector2,float>? penalty,Func<Vector2,bool> outside)
    {
        if(Vector2.DistanceSquared(position,berth)<=.25f)return false;
        return TryFind(hull,berth,target,edges,penalty,out _,
            p=>Improves(berth,p,target) && outside(p));
    }

    // A block deep inside a fissure can intersect the line to the signal
    // even though solid rock fixes the nearest place a ship can occupy.
    // Compare the same set of approaches from the same point in both scenes.
    // Neither candidate is a movement command.
    internal static bool OpeningUseful(Vector2[] hull,Vector2 berth,Vector2 target,
        ReadOnlySpan<ObstacleEdge> actual,ReadOnlySpan<ObstacleEdge> open,
        Func<Vector2,Vector2,float>? penalty,Func<Vector2,bool> outside,out Vector2 after)
    {
        if(!TryFind(hull,berth,target,open,penalty,out after,outside))return false;
        if(!TryFind(hull,berth,target,actual,penalty,out var before,outside))before=berth;
        return Improves(before,after,target);
    }

    // A native submarine route can be too narrow even though a diver can
    // reach the deposit. Use the same sliced path search, at diver scale.
    // Freeze moving ice for the survey and verify every leg live afterwards.
    internal static GlobalRouteSearch SwimRoute(Vector2[] hull,Vector2 berth,Vector2 exit,
        Vector2[] goals,List<ObstacleEdge> edges)
    {
        var physical=new List<ObstacleEdge>(edges.Count+hull.Length);
        foreach(var edge in edges)
            if(!edge.ShipOnly || edge.QueryBoundary)physical.Add(edge with{Velocity=Vector2.Zero});
        for(int i=0;i<hull.Length;i++)
            physical.Add(new(berth+hull[i],berth+hull[(i+1)%hull.Length],Vector2.Zero));
        Vector2 lo=exit,hi=exit;
        foreach(var goal in goals){lo=Vector2.Min(lo,goal);hi=Vector2.Max(hi,goal);}
        var span=new Vector2(StandingGeometry.DetourRadius);
        return new(exit,goals,StandingGeometry.DiverHull,physical,[],lo-span,hi+span,1,1){Clearance=.25f};
    }

    internal static bool VerifiedSwim(Vector2[] hull,Vector2 berth,Vector2 exit,Vector2[] route,
        ReadOnlySpan<ObstacleEdge> edges)
    {
        if(hull.Length<3 || route.Length<2 || route[0]!=exit ||
            GeometrySweep.Intersects(hull,berth,berth,new(exit,exit,default),0,0,1.4f))return false;
        var scene=GeometryIndex.Get(edges);
        for(int i=1;i<route.Length;i++)
        {
            var from=route[i-1];var to=route[i];
            if(!GeometrySweep.Finite(to))return false;
            // Match the search exactly, including the diver's height at corners.
            for(int j=0;j<hull.Length;j++)
                if(GeometrySweep.Intersects(StandingGeometry.DiverHull,from,to,
                    new(berth+hull[j],berth+hull[(j+1)%hull.Length],default),0,0,.25f))return false;
            foreach(var edge in scene.Query(StandingGeometry.DiverHull,from,to,clearance:.25f))
                if((edge.QueryBoundary || !edge.ShipOnly) &&
                    GeometrySweep.Intersects(StandingGeometry.DiverHull,from,to,edge,0,0,.25f))return false;
        }
        return true;
    }

    internal static bool TryFind(Vector2[] hull,Vector2 from,Vector2 entrance,
        ReadOnlySpan<ObstacleEdge> edges,Func<Vector2,Vector2,float>? penalty,out Vector2 stop,
        Func<Vector2,bool>? canSettle=null)
    {
        stop=from;
        if(hull.Length<3 || !GeometrySweep.Finite(from) || !GeometrySweep.Finite(entrance))return false;
        float distance=Vector2.Distance(from,entrance);
        if(!float.IsFinite(distance) || distance<4)return false;
        var index=GeometryIndex.Get(edges);
        // Clip each ray against the whole swept hull. Starting at the bearing
        // to the entrance also covers narrow channels between radial samples.
        float best=distance-2,bearing=0;
        // Refine only around the best reachable bearing. A narrow edge at
        // the mouth can otherwise cost several metres between adjacent rays.
        float step=MathF.PI/20;
        for(int pass=0;pass<=3;pass++,step*=.5f)
        {
            if(pass>0 && (stop==from || step*distance<.25f))break;
            float center=bearing;
            for(int i=pass==0?0:1;i<=(pass==0?16:2);i++)
            {
                float angle=center+(i%2==0?1:-1)*((i+1)/2)*step;
                float lateral=distance*MathF.Abs(MathF.Sin(angle));
                if(lateral>=best)continue;
                Vector2 ray=Vector2.Transform(entrance-from,Matrix3x2.CreateRotation(angle));
                Vector2 end=from+ray*MathF.Cos(angle);
                var local=index.Query(hull,from,end,clearance:2);
                if(!MissionStaging.TryAdvance(hull,from,end,entrance,local,null,out var p))continue;
                float score=Vector2.Distance(p,entrance)+.04f*Vector2.Distance(from,p);
                if(score>=best)continue;
                float cost=penalty?.Invoke(from,p)??0;
                if(!float.IsFinite(cost) || score+Math.Max(0,cost)>=best || canSettle?.Invoke(p)==false)continue;
                best=score+Math.Max(0,cost);
                bearing=angle;
                stop=p;
            }
        }
        return stop!=from;
    }

    [Flags]
    internal enum BlockedLeg { None=0, Hull=1, Swim=2, Mouth=4 }

    // Narrowing is distinct from an impassable leg. A verified detour can
    // still pass very close to ice. This is advisory, never a stop command.
    internal static BlockedLeg Restriction(Vector2[] hull,Vector2 from,Vector2 berth,Vector2 exit,
        Vector2 access,Vector2 inward,ReadOnlySpan<Vector2> swim,ObstacleEdge ice)
    {
        if(ice.QueryBoundary || ice.ShipOnly)return BlockedLeg.None;
        var result=BlockedLeg.None;
        if(GeometrySweep.Intersects(hull,from,berth,ice,0,0,3))result|=BlockedLeg.Hull;
        if(GeometrySweep.Intersects(StandingGeometry.DiverHull,exit,access,ice,0,0,2))result|=BlockedLeg.Swim;
        for(int i=1;i<swim.Length && (result&BlockedLeg.Swim)==0;i++)
            if(GeometrySweep.Intersects(StandingGeometry.DiverHull,swim[i-1],swim[i],ice,0,0,2))result|=BlockedLeg.Swim;
        if(inward!=Vector2.Zero)
        {
            var (outside,inside)=StandingGeometry.MouthSegment(access,inward);
            if(GeometrySweep.Intersects(StandingGeometry.DiverHull,outside,inside,ice,0,0,2))result|=BlockedLeg.Mouth;
        }
        return result;
    }

    // These are triggers for a new survey, never permission to move. A wall
    // can still obstruct the ship while allowing the crew through the mouth.
    internal static BlockedLeg Blocked(Vector2[] hull,Vector2 from,Vector2 target,Vector2 inward,
        ObstacleEdge edge,Vector2? closerBerth=null)
    {
        var result=BlockedLeg.None;
        if(edge.QueryBoundary || edge.ShipOnly)return result;
        var (start,end)=StandingGeometry.MouthSegment(target,inward);
        // A deposit can be well above a side entrance. Once we know the
        // reachable side, test the hull only as far as the proposed stand.
        if(GeometrySweep.Intersects(hull,from,closerBerth??target,edge,0,0,2))result|=BlockedLeg.Hull;
        if(GeometrySweep.Intersects(StandingGeometry.DiverHull,from,target,edge,0,0,.25f))result|=BlockedLeg.Swim;
        if(GeometrySweep.Intersects(StandingGeometry.DiverHull,start,end,edge,0,0,.25f))result|=BlockedLeg.Mouth;
        return result;
    }
}
