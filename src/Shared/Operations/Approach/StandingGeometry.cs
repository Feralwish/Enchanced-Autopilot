using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal readonly record struct StandingCandidate(Vector2 Position,bool Current,bool QueryLimited,float Score);

// Generate returns each hatch/access pair in score order. Merge those lists
// incrementally so only one entry per pair competes for the next physical check.
internal sealed class StandingOptions<T>
{
    private readonly record struct Batch(T Source,List<StandingCandidate> Choices,int Index,int Order);
    private readonly PriorityQueue<Batch,(float Score,int Order)> queue=new();
    private int order;
    internal void Add(T source,List<StandingCandidate> choices)
    {
        if(choices.Count==0)return;
        var batch=new Batch(source,choices,0,order++);
        queue.Enqueue(batch,(choices[0].Score,batch.Order));
    }
    internal bool TryNext(out StandingCandidate candidate,out T source)
    {
        if(!queue.TryDequeue(out var batch,out _)){candidate=default;source=default!;return false;}
        candidate=batch.Choices[batch.Index];source=batch.Source;
        int next=batch.Index+1;
        if(next<batch.Choices.Count)
            queue.Enqueue(batch with {Index=next},(batch.Choices[next].Score,batch.Order));
        return true;
    }
    internal void Clear(){queue.Clear();order=0;}
}

// Pure geometry: candidate generation does not depend on NPC waypoints or a successful diver route.
internal static class StandingGeometry
{
    internal static readonly Vector2[] DiverHull=[new(-.5f,-1),new(.5f,-1),new(.5f,1),new(-.5f,1)];
    internal static (Vector2 Start,Vector2 End) MouthSegment(Vector2 access,Vector2 inward)=>
        (access-1.5f*inward,access+3*inward);

    // At most two corners around the hull followed by a one- or two-turn
    // detour around the lip. Materialize only the winning candidate.
    internal readonly record struct SwimTurns(Vector2? Turn=null,Vector2? Bend=null,Vector2? First=null,Vector2? Last=null)
    {
        internal Vector2[] Route(Vector2 exit,Vector2 access)
        {
            Span<Vector2> points=stackalloc Vector2[6];
            int count=0;
            points[count++]=exit;
            if(Turn is {} turn)points[count++]=turn;
            if(Bend is {} bend)points[count++]=bend;
            if(First is {} first)points[count++]=first;
            if(Last is {} last)points[count++]=last;
            points[count++]=access;
            return points[..count].ToArray();
        }
    }

    // Use the same dimensions and margin as the verified swim. In particular
    // an ice edge on the chord of a detour is not evidence that it is blocked.
    internal static bool AccessBlockedBy(Vector2 hatch,ReadOnlySpan<Vector2> route,Vector2 inward,
        ReadOnlySpan<ObstacleEdge> edges,float clearance=.25f)
    {
        // A failed collision check is conservative for movement, but invalid
        // coordinates are not proof that a particular wall blocks the way.
        if(route.Length<2 || !GeometrySweep.Finite(hatch) || !GeometrySweep.Finite(inward) ||
            !float.IsFinite(clearance) || clearance<0)return false;
        foreach(var point in route)if(!GeometrySweep.Finite(point))return false;
        var (outside,inside)=MouthSegment(route[^1],inward);
        foreach(var edge in edges)
        {
            if(edge.ShipOnly || edge.QueryBoundary || !GeometrySweep.Finite(edge.A) ||
                !GeometrySweep.Finite(edge.B) || !GeometrySweep.Finite(edge.Velocity))continue;
            var from=hatch;
            foreach(var to in route)
            {
                if(GeometrySweep.Intersects(DiverHull,from,to,edge,0,0,clearance))return true;
                from=to;
            }
            if(inward!=Vector2.Zero && GeometrySweep.Intersects(DiverHull,outside,inside,edge,0,0,clearance))return true;
        }
        return false;
    }

    internal static List<StandingCandidate> Generate(Vector2 current,Vector2 access,Vector2 exitOffset,
        Vector2 outward,float hullRadius,float queryRadius,int attempt,bool expanded,bool hatchFallback=false)
    {
        var result=new List<StandingCandidate>(18);
        float limit=Math.Max(0,queryRadius-hullRadius-2);
        Add(current);
        // The last sweep used to exactly replay the outer sector. Sample the
        // gaps between its hatch offsets and an extra ring around the access.
        // Keep checking the current position in case an obstacle has drifted.
        float side=(attempt-(hatchFallback ? .5f : 1))*3;
        var tangent=new Vector2(-outward.Y,outward.X);
        foreach(float offset in new[]{3f,7f,14f})
        {
            float clearance=offset+(hatchFallback?attempt*1.5f:0);
            var origin=access-exitOffset-outward*clearance;
            Add(origin);
            if(side>0){Add(origin+tangent*side);Add(origin-tangent*side);}
        }
        // A berth beside a recess can require both a lateral shift and a
        // change of depth. Check the diagonals before routing to the far side.
        int count=expanded?12:8;
        for(int i=0;i<count;i++)
        {
            float angle=MathF.Tau*i/count+(attempt-1)*.12f;
            Add(access+new Vector2(MathF.Cos(angle),MathF.Sin(angle))*(hullRadius+(hatchFallback?8:4)));
        }
        return result.OrderBy(c=>c.Score).ToList();
        void Add(Vector2 point)
        {
            if(!GeometrySweep.Finite(point))return;
            bool limited=Vector2.Distance(current,point)>limit;
            if(limited)
            {
                if(limit<3)return;
                point=current+Vector2.Normalize(point-current)*limit;
            }
            if(result.Any(c=>Vector2.DistanceSquared(c.Position,point)<1))return;
            bool same=Vector2.DistanceSquared(current,point)<1;
            float score=Vector2.Distance(point+exitOffset,access)+Vector2.Distance(current,point)*.1f-(same?4:0);
            result.Add(new(point,same,limited,score));
        }
    }
    // Sample the side of the recess visible from the actual hatch. A uniform
    // ring around the signal can put every candidate beyond an overhang.
    // At a cave, making room to swim around the hull can be more useful
    // than gaining another two metres along the direct line to the exit.
    internal static List<StandingCandidate> NearSide(Vector2 current,Vector2 access,Vector2 exitOffset,
        float hullRadius,float queryRadius,bool caveEntrance=false)
    {
        var choices=new List<StandingCandidate>();
        var radial=current+exitOffset-access;
        float range=radial.Length(),centre=Vector2.Distance(current,access);
        float limit=queryRadius-hullRadius-2;
        if(!float.IsFinite(range) || !float.IsFinite(centre) || !float.IsFinite(limit) ||
            range<14 || limit<=0)return choices;
        radial/=range;
        // A cave has a hull-exclusion boundary. A usable diver exit can
        // be on the far shoulder of the vessel, beyond the usual 40 m fan.
        float reach=caveEntrance?Math.Clamp(2*hullRadius+16,52,80):40;
        float last=Math.Min(reach,caveEntrance?range:range-2);
        for(int i=-4;i<=4;i++)
        {
            var ray=Vector2.Transform(radial,Matrix3x2.CreateRotation(i*.12f));
            for(float radius=12;radius<=last;radius+=2)
            {
                var point=access+ray*radius-exitOffset;
                float travel=Vector2.Distance(current,point);
                if(travel<2 || travel>limit || Vector2.Distance(point,access)>centre-1)continue;
                choices.Add(new(point,false,false,radius+.1f*travel));
            }
        }
        choices.Sort((a,b)=>a.Score.CompareTo(b.Score));
        // Check a nearby temporary berth itself last, after closer options.
        if(caveEntrance && range>20 && range<=reach)
            choices.Add(new(current,true,false,float.MaxValue));
        return choices;
    }

    internal static bool UsefulLocal(float swim,float direct,bool confirmedEntrance)=>
        float.IsFinite(swim) && (confirmedEntrance || swim<=direct+5);

    internal static bool UsefulCurrent(float exitDistance,bool verifiedAccess)=>verifiedAccess && float.IsFinite(exitDistance) && exitDistance<=20;
    // Cave.StartPos lies on a face of the cave's exclusion rectangle. A
    // corner can clip the diver at this exact point while leaving an opening
    // alongside it. Require a continuous crossing into the same cave.
    internal static bool TryMouthLane(Vector2 marker,Vector2 inward,Vector2[] swimmer,
        ReadOnlySpan<ObstacleEdge> edges,out Vector2 point)
    {
        point=marker;
        if(!GeometrySweep.Finite(marker) || !GeometrySweep.Finite(inward) ||
            inward.LengthSquared()!=1 || swimmer.Length<3)return false;
        var tangent=new Vector2(-inward.Y,inward.X);
        // Pick a tested lane near the middle of the widest continuous gap.
        // Choosing the first barely fitting sample can strand the last turn
        // of a swim along the wall. Never average across a blocked sample.
        int run=0,widest=0,middle=0;
        for(int i=-4;i<=4;i++)
        {
            var center=marker+tangent*(i*.5f);
            var (start,end)=MouthSegment(center+inward*.5f,inward);
            bool clear=true;
            foreach(var edge in edges)
                if(!edge.ShipOnly && GeometrySweep.Intersects(swimmer,start,end,edge,0,0,.25f))
                {clear=false;break;}
            if(!clear){run=0;continue;}
            run++;
            int mid=i-run/2;
            if(run%2==0 && mid>=0)mid++;
            if(run>widest || run==widest && Math.Abs(mid)<Math.Abs(middle))
            {widest=run;middle=mid;}
        }
        if(widest==0)return false;
        point=marker+tangent*(middle*.5f)+inward*.5f;
        return true;
    }
    // A real hatch can face away from the work site. Check both shoulders of
    // the full attached hull before asking the character waypoint graph, whose
    // open-water nodes need not follow the hull or reach a shallow recess.
    internal static bool TrySwimAround(Vector2[] hull,Vector2 berth,Vector2 exit,Vector2 outward,Vector2 access,
        Vector2[] swimmer,ReadOnlySpan<ObstacleEdge> edges,out float distance,bool aroundLip=false)=>
        TrySwimAround(hull,berth,exit,outward,access,swimmer,edges,out distance,out _,aroundLip);
    internal static bool TrySwimAround(Vector2[] hull,Vector2 berth,Vector2 exit,Vector2 outward,Vector2 access,
        Vector2[] swimmer,ReadOnlySpan<ObstacleEdge> edges,out float distance,out SwimTurns turns,bool aroundLip=false)
    {
        distance=float.PositiveInfinity;turns=default;
        if(hull.Length<3 || outward.LengthSquared()<.5f)return false;
        Vector2 tangent=new(-outward.Y,outward.X);
        float left=float.PositiveInfinity,right=float.NegativeInfinity,near=left,far=right;
        foreach(var p in hull)
        {
            float side=Vector2.Dot(p,tangent),height=Vector2.Dot(p,outward);
            left=Math.Min(left,side);right=Math.Max(right,side);
            near=Math.Min(near,height);far=Math.Max(far,height);
        }
        for(int side=0;side<2;side++)
        {
            var flank=berth+tangent*(side==0?left-2:right+2);
            var turn=flank+outward*(far+2);
            if(!SwimLeg(exit,turn,hull,berth,swimmer,edges))continue;
            float first=Vector2.Distance(exit,turn);
            for(int step=0;step<3;step++)
            {
                var bend=step==0?turn:flank+outward*(step==1?(near+far)*.5f:near-2);
                if(step!=0 && !SwimLeg(turn,bend,hull,berth,swimmer,edges))break;
                bool direct=SwimLeg(bend,access,hull,berth,swimmer,edges);
                float tail=Vector2.Distance(bend,access);
                SwimTurns detour=default;
                if(!direct && (!aroundLip || !TrySwimDetour(hull,berth,bend,access,swimmer,edges,out tail,out detour)))continue;
                float length=first+Vector2.Distance(turn,bend)+tail;
                if(length<distance)
                {
                    distance=length;
                    turns=detour with {Turn=turn,Bend=step==0?null:bend};
                }
                if(direct)break;
            }
        }
        return float.IsFinite(distance);
    }
    internal static bool DirectSwim(Vector2[] hull,Vector2 berth,Vector2 exit,Vector2 access,
        Vector2[] swimmer,ReadOnlySpan<ObstacleEdge> edges)
    {
        if(swimmer.Length<3 || GeometrySweep.Intersects(hull,berth,berth,new(exit,access,Vector2.Zero),0,0,.75f))return false;
        foreach(var edge in edges)
            if(!edge.ShipOnly && !edge.QueryBoundary && GeometrySweep.Intersects(swimmer,exit,access,edge,0,0,.25f))return false;
        return true;
    }

    // On a clear translation the shortest usable swim may start partway
    // along the leg. This proposes a berth only. The caller must still check
    // the whole ship, the door and the braking and holding forecasts.
    internal static bool TryExitAlongLeg(Vector2[] hull,Vector2 from,Vector2 to,Vector2 offset,Vector2 access,
        Vector2[] swimmer,ReadOnlySpan<ObstacleEdge> edges,out Vector2 proposed)
    {
        proposed=from;
        if(hull.Length<3 || swimmer.Length<3 || !GeometrySweep.Finite(from) || !GeometrySweep.Finite(to) ||
            !GeometrySweep.Finite(offset) || !GeometrySweep.Finite(access) || Vector2.DistanceSquared(from,to)<16 ||
            DirectSwim(hull,to,to+offset,access,swimmer,edges))return false;
        float best=Vector2.Distance(from+offset,access)-2;
        float limit=Math.Max(20,Vector2.Distance(to+offset,access)+10);
        for(int i=7;i>=1;i--)
        {
            var point=Vector2.Lerp(from,to,i/8f);
            float length=Vector2.Distance(point+offset,access);
            if(length>=best || length>limit ||
                Vector2.DistanceSquared(from,point)<4 || Vector2.DistanceSquared(to,point)<1 ||
                !SwimLeg(point+offset,access,hull,point,swimmer,edges))continue;
            proposed=point;best=length;
        }
        return proposed!=from;
    }

    // A clear patch at the resource can be separated from the exit by an
    // overhang. Native waypoints often skip the narrow band around its lip.
    // Each detour stays in the same local observation as the straight leg.
    internal const float DetourRadius=20;
    internal static bool TrySwimDetour(Vector2[] hull,Vector2 berth,Vector2 exit,Vector2 access,
        Vector2[] swimmer,ReadOnlySpan<ObstacleEdge> edges,out float distance)=>
        TrySwimDetour(hull,berth,exit,access,swimmer,edges,out distance,out _);
    internal static bool TrySwimDetour(Vector2[] hull,Vector2 berth,Vector2 exit,Vector2 access,
        Vector2[] swimmer,ReadOnlySpan<ObstacleEdge> edges,out float distance,out SwimTurns turns)
    {
        distance=float.PositiveInfinity;turns=default;
        var delta=access-exit;
        float length=delta.Length();
        if(hull.Length<3 || swimmer.Length<3 || !float.IsFinite(length) || length<1 || length>50 ||
            !SwimLeg(exit,exit,hull,berth,swimmer,edges) || !SwimLeg(access,access,hull,berth,swimmer,edges))
            return false;
        var side=new Vector2(-delta.Y,delta.X)/length;
        for(float width=2;width<=DetourRadius;width+=2)
        {
            float shortest=2*MathF.Sqrt(length*length*.25f+width*width);
            if(shortest>=distance || shortest>length+30)break;
            for(int sign=-1;sign<=1;sign+=2)
            {
                var shift=side*(sign*width);
                var middle=exit+delta*.5f+shift;
                if(SwimLeg(exit,middle,hull,berth,swimmer,edges) &&
                    SwimLeg(middle,access,hull,berth,swimmer,edges))
                {distance=shortest;turns=new(First:middle);return true;}
                var first=exit+delta*.25f+shift;
                var last=exit+delta*.75f+shift;
                float dogleg=Vector2.Distance(exit,first)+Vector2.Distance(first,last)+Vector2.Distance(last,access);
                if(dogleg<distance && dogleg<=length+30 &&
                    SwimLeg(exit,first,hull,berth,swimmer,edges) &&
                    SwimLeg(first,last,hull,berth,swimmer,edges) &&
                    SwimLeg(last,access,hull,berth,swimmer,edges))
                {distance=dogleg;turns=new(First:first,Last:last);}
            }
        }
        return float.IsFinite(distance);
    }

    private static bool SwimLeg(Vector2 from,Vector2 to,Vector2[] hull,Vector2 berth,Vector2[] swimmer,ReadOnlySpan<ObstacleEdge> edges)
    {
        // The diver's half diagonal plus the same 25 cm margin as terrain.
        if(GeometrySweep.Intersects(hull,berth,berth,new(from,to,Vector2.Zero),0,0,1.4f))return false;
        foreach(var edge in edges)
            if(!edge.ShipOnly && GeometrySweep.Intersects(swimmer,from,to,edge,0,0,.25f))return false;
        return true;
    }
    internal static float Rank(float accessLength,float signalDistance,float manoeuvreLength,bool current)=>
        accessLength+signalDistance*.2f+manoeuvreLength*.1f-(current?4:0);
    internal static bool Clear(Vector2[] shape,Vector2 start,Vector2 end,IReadOnlyList<ObstacleEdge> edges,float clearance)
    {
        foreach(var edge in edges)if(GeometrySweep.Intersects(shape,start,end,edge,0,0,clearance))return false;
        return true;
    }
    internal static bool HasWaterAccess(Vector2 point,IReadOnlyList<ObstacleEdge> physicalEdges)
    {
        Vector2[] diver={new(-.4f,-.8f),new(.4f,-.8f),new(.4f,.8f),new(-.4f,.8f)};
        return GeometrySweep.Finite(point) && Clear(diver,point,point,physicalEdges,.2f);
    }
}
