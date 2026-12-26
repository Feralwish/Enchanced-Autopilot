using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal struct DockingPriority
{
    private float closest,remaining;
    internal bool Update(PhysicsSnapshot snapshot,DockingGeometry geometry,bool closing,bool transiting,
        ReadOnlySpan<Vector2> hull,Vector2 stationMin,Vector2 stationMax,bool blocked,float dt)
    {
        float distance=Vector2.Distance(snapshot.State.Position,geometry.Final);
        bool urgent=geometry.ShouldCommit(snapshot,closing,transiting) ||
            transiting && DockingTransit.NeedsBraking(hull,stationMin,stationMax,geometry,snapshot);
        // Keep the approach through small speed fluctuations only while it
        // makes progress. Never pin a failed bypass to the port indefinitely.
        if(blocked || distance>closest+2)remaining=0;
        if(urgent || remaining>0 && distance<=closest-.25f)
        {
            closest=distance;
            remaining=blocked?0:DockingGeometry.EngineReaction;
        }
        else remaining=Math.Max(0,remaining-dt);
        return urgent || remaining>0;
    }
}

// Route the vessel's reference point around the station's actual physics bounds.
// The box is conservative during transit; the recessed docking corridor is checked
// against exact fixtures separately, after reaching the port-facing gate.
internal sealed class DockingTransit
{
    private Vector2[] route=[];
    private int index;
    private Vector2 previousMin,previousMax,previousGate;
    private bool reconsiderTraffic;
    private double nextTrafficReview;
    internal bool Active=>index<route.Length;
    internal void Reset(){route=[];index=0;reconsiderTraffic=false;nextTrafficReview=0;}
    internal void TrafficConflict(double now)
    {
        // A live motion veto merits a new survey, but a blocked channel
        // must not rebuild the station graph on every steering update.
        if(!Active || now<nextTrafficReview)return;
        reconsiderTraffic=true;
        nextTrafficReview=now+1;
    }
    internal static (Vector2 Min,Vector2 Max,Vector2 Gate) Envelope(ReadOnlySpan<Vector2> hull,
        Vector2 stationMin,Vector2 stationMax,DockingGeometry geometry)
    {
        Vector2 lo=new(float.PositiveInfinity),hi=new(float.NegativeInfinity);
        foreach(var p in hull){lo=Vector2.Min(lo,p);hi=Vector2.Max(hi,p);}
        Vector2 min=stationMin-hi-new Vector2(2),max=stationMax-lo+new Vector2(2);
        var gate=geometry.Staging;
        if(geometry.ApproachNormal.X>0)gate.X=Math.Min(gate.X,min.X-1);
        if(geometry.ApproachNormal.X<0)gate.X=Math.Max(gate.X,max.X+1);
        if(geometry.ApproachNormal.Y>0)gate.Y=Math.Min(gate.Y,min.Y-1);
        if(geometry.ApproachNormal.Y<0)gate.Y=Math.Max(gate.Y,max.Y+1);
        return(min,max,gate);
    }
    // At a projecting station flank the port itself may still be far away.
    // Keep steering around the station when a diversion would spend the
    // remaining braking distance. This does not open the closing corridor.
    internal static bool NeedsBraking(ReadOnlySpan<Vector2> hull,Vector2 stationMin,Vector2 stationMax,
        DockingGeometry geometry,PhysicsSnapshot snapshot)
    {
        if(hull.Length<3 || !snapshot.Model.CanPredict)return false;
        var (min,max,_)=Envelope(hull,stationMin,stationMax,geometry);
        var p=snapshot.State.Position;
        var v=snapshot.State.Velocity-geometry.PortVelocity;
        var gap=Vector2.Clamp(p,min,max)-p;
        if(gap==Vector2.Zero)
        {
            // Inside the conservative margin, the nearest face is the exit.
            // A stopped craft or one already peeling away needs no braking.
            var lo=p-min;
            var hi=max-p;
            float nearest=Math.Min(Math.Min(lo.X,lo.Y),Math.Min(hi.X,hi.Y));
            const float drift=.05f;
            return lo.X==nearest && v.X>drift || hi.X==nearest && v.X< -drift ||
                lo.Y==nearest && v.Y>drift || hi.Y==nearest && v.Y< -drift;
        }
        if(DockingGeometry.NeedsBrakingX(snapshot.Model,gap.X,v.X) &&
            EntersBand(gap.Y,v.Y,DockingGeometry.EngineReaction))return true;
        return gap.Y*v.Y>0 && Math.Abs(v.Y)>=DockingGeometry.SafeApproachSpeedY(snapshot.Model,gap.Y,out float lag) &&
            EntersBand(gap.X,v.X,lag);

        static bool EntersBand(float distance,float speed,float seconds) =>
            distance==0 || distance*speed>0 && Math.Abs(distance)<=Math.Abs(speed)*seconds;
    }
    internal bool TryAim(ReadOnlySpan<Vector2> hull,Vector2 stationMin,Vector2 stationMax,
        DockingGeometry geometry,Vector2 position,ReadOnlySpan<ObstacleEdge> edges,out Vector2 aim)
    {
        aim=position;
        if(hull.Length<3 || !GeometrySweep.Finite(stationMin) || !GeometrySweep.Finite(stationMax) ||
            stationMin.X>stationMax.X || stationMin.Y>stationMax.Y)return false;
        var (min,max,gate)=Envelope(hull,stationMin,stationMax,geometry);
        if(Vector2.DistanceSquared(previousMin,min)>.01f || Vector2.DistanceSquared(previousMax,max)>.01f ||
            Vector2.DistanceSquared(previousGate,gate)>.01f){Reset();previousMin=min;previousMax=max;previousGate=gate;}
        // A newly sealed flank can leave the current corner reachable but
        // turn it into a dead end. Only the live hull may recover from contact.
        for(int i=index;i<route.Length;i++)
        {
            var start=i==index?position:route[i-1];
            if(Clear(hull,edges,start,route[i],min,max,i==index))continue;
            Reset();
            break;
        }
        if(!Active)
        {
            route=Find(hull,edges,position,gate,min,max);index=0;
            if(route.Length==0)return false;
        }
        // A shortcut must respect the same traffic that forced the detour.
        // At a reached corner hand the next leg to the live motion check,
        // which can veto it and request a new survey.
        while(index+1<route.Length && Clear(hull,edges,position,route[index+1],min,max,true,
            avoidTraffic:Vector2.DistanceSquared(position,route[index])>=1))index++;
        if(reconsiderTraffic)
        {
            reconsiderTraffic=false;
            if(!Clear(hull,edges,position,route[index],min,max,true,avoidTraffic:true))
            {
                var other=Find(hull,edges,position,gate,min,max,avoidTraffic:true);
                // Traffic never certifies or permanently removes a passage.
                // The live motion forecast still controls the actual command.
                if(other.Length>0){route=other;index=0;}
            }
        }
        aim=route[index];return true;
    }
    internal static bool AtGate(ReadOnlySpan<Vector2> hull,Vector2 stationMin,Vector2 stationMax,
        DockingGeometry geometry,Vector2 position,Vector2? velocity=null)
    {
        var (min,max,gate)=Envelope(hull,stationMin,stationMax,geometry);
        // Already on the port-facing half-plane can join the exact final corridor
        // without unnecessarily travelling back out to the conservative box gate.
        // A slow craft slightly past staging can already be aligned for the
        // final leg. It must still be on the accessible side of the hull.
        return (Vector2.Dot(position-geometry.Staging,geometry.ApproachNormal)<=.1f ||
            velocity is {} v && geometry.CanClose(position,v)) && !Crosses(position,gate,min,max);
    }
    internal static bool ReachedGate(ReadOnlySpan<Vector2> hull,Vector2 stationMin,Vector2 stationMax,
        DockingGeometry geometry,Vector2 position)
    {
        var (_,_,gate)=Envelope(hull,stationMin,stationMax,geometry);
        return Vector2.DistanceSquared(position,gate)<1 || Vector2.DistanceSquared(position,geometry.Staging)<1;
    }
    private static Vector2[] Find(ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 start,Vector2 goal,Vector2 min,Vector2 max,bool avoidTraffic=false)
    {
        const int count=10;
        Span<Vector2> nodes=stackalloc Vector2[count];
        nodes[0]=start;nodes[1]=goal;
        nodes[2]=min-new Vector2(1);nodes[3]=new(max.X+1,min.Y-1);
        nodes[4]=max+new Vector2(1);nodes[5]=new(min.X-1,max.Y+1);
        // Projected exits preserve the available clearance above a roof/below a
        // ceiling instead of requiring enough room for an extra corner climb.
        // A small outward peel also frees an exact contact. Purely tangent travel
        // at t=0 would otherwise be rejected by the same full-hull contact guard.
        float exitY=start.Y+(max.Y-start.Y<=start.Y-min.Y?.05f:-.05f);
        float exitX=start.X+(max.X-start.X<=start.X-min.X?.05f:-.05f);
        nodes[6]=new(min.X-1,exitY);nodes[7]=new(max.X+1,exitY);
        nodes[8]=new(exitX,min.Y-1);nodes[9]=new(exitX,max.Y+1);
        Span<float> costs=stackalloc float[count];costs.Fill(float.PositiveInfinity);costs[0]=0;
        Span<int> parent=stackalloc int[count];parent.Fill(-1);
        Span<bool> done=stackalloc bool[count];done.Clear();
        for(int step=0;step<count;step++)
        {
            int current=-1;float best=float.PositiveInfinity;
            for(int i=0;i<count;i++)if(!done[i] && costs[i]<best){best=costs[i];current=i;}
            if(current<0)break;if(current==1)break;done[current]=true;
            for(int next=1;next<count;next++)
            {
                if(done[next] || !Clear(hull,edges,nodes[current],nodes[next],min,max,current==0,avoidTraffic))continue;
                float cost=costs[current]+Vector2.Distance(nodes[current],nodes[next]);
                if(cost<costs[next]){costs[next]=cost;parent[next]=current;}
            }
        }
        if(parent[1]<0)return[];
        var result=new List<Vector2>(5);
        for(int i=1;i!=0;i=parent[i])result.Add(nodes[i]);
        result.Reverse();return result.ToArray();
    }
    private static bool Clear(ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 start,Vector2 end,Vector2 min,Vector2 max,bool recovery,bool avoidTraffic=false)
    {
        if(Crosses(start,end,min,max))
        {
            if(!recovery || start.X<min.X || start.X>max.X || start.Y<min.Y || start.Y>max.Y)return false;
            // A ship already touching the roof may move away from the nearest face;
            // it may never take a shortcut through the opposite side of the station.
            float nearest=Math.Min(Math.Min(start.X-min.X,max.X-start.X),Math.Min(start.Y-min.Y,max.Y-start.Y));
            bool leaves=end.X<min.X || end.X>max.X || end.Y<min.Y || end.Y>max.Y;
            bool outward=leaves && ((start.X-min.X<=nearest+.01f && end.X<=start.X) ||
                (max.X-start.X<=nearest+.01f && end.X>=start.X) ||
                (start.Y-min.Y<=nearest+.01f && end.Y<=start.Y) ||
                (max.Y-start.Y<=nearest+.01f && end.Y>=start.Y));
            if(!outward)return false;
        }
        foreach(var edge in edges)
        {
            if(edge.Velocity.LengthSquared()>=.000001f)
            {
                // Ignore a transient crossing or a departing contact. Prefer a
                // detour only if this leg remains occupied after the live horizon.
                if(!avoidTraffic || edge.DockingFixture || GeometrySweep.SafeMotion(hull,start,end,edge,3,0,.01f))continue;
            }
            if(!GeometrySweep.SafeMotion(hull,start,end,edge,0,0,.01f))return false;
        }
        return true;
    }
    private static bool Crosses(Vector2 a,Vector2 b,Vector2 min,Vector2 max)
    {
        // Slab intersection against the interior, so travelling along an outside
        // face is permitted. All actual fixture clearances remain mandatory.
        min+=new Vector2(.001f);max-=new Vector2(.001f);
        float from=0,to=1;
        for(int axis=0;axis<2;axis++)
        {
            float start=axis==0?a.X:a.Y,delta=axis==0?b.X-a.X:b.Y-a.Y;
            float low=axis==0?min.X:min.Y,high=axis==0?max.X:max.Y;
            if(Math.Abs(delta)<.000001f){if(start<low || start>high)return false;continue;}
            float first=(low-start)/delta,last=(high-start)/delta;
            if(first>last)(first,last)=(last,first);
            from=Math.Max(from,first);to=Math.Min(to,last);if(from>to)return false;
        }
        return true;
    }
}
