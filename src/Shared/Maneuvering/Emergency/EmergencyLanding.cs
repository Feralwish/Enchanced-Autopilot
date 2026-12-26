using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// During a loss of buoyancy there is no vertical stopping distance. Trace the
// fall all the way to load-bearing terrain, including the horizontal stop.
internal static class EmergencyLanding
{
    private const float StepSeconds=.2f;
    private const float MaxSlope=.3f;
    private const float RoughSlope=.55f;
    private const int RoughAttempts=8;
    private const float SupportFraction=.2f;
    private const int ForecastSteps=200;

    internal static bool TryPlan(PhysicsSnapshot snapshot,Vector2[] hull,ReadOnlySpan<ObstacleEdge> edges,
        IReadOnlySet<ObstacleEdge> rock,ReadOnlySpan<RouteFlow> currents,float? priorX,
        out float targetX,out Vector2 command,Vector2? exclusion=null,float radius=0,MovingIceBody[]? ice=null)
        =>TryPlan(snapshot,hull,edges,rock,currents,priorX,out targetX,out command,out _,exclusion,radius,ice);

    internal static bool TryPlan(PhysicsSnapshot snapshot,Vector2[] hull,ReadOnlySpan<ObstacleEdge> edges,
        IReadOnlySet<ObstacleEdge> rock,ReadOnlySpan<RouteFlow> currents,float? priorX,
        out float targetX,out Vector2 command,out bool rough,Vector2? exclusion=null,float radius=0,MovingIceBody[]? ice=null,
        bool allowSlopes=true)
    {
        var (model,state)=snapshot;
        rough=false;
        targetX=state.Position.X;
        command=PhysicsPredictor.BrakeCommand(model,state,RouteFlow.Sample(currents,state.Position));
        if(!state.IsFinite || state.Velocity.Y>=-.15f || !model.CannotArrestDescent(state.Velocity.Y))return false;
        command.Y=100;
        if(hull.Length<3 || rock.Count==0 || edges.IsEmpty)return false;
        if(exclusion is {} centreToAvoid && (!GeometrySweep.Finite(centreToAvoid) ||
            !(radius>0) || !float.IsFinite(radius) ||
            Vector2.DistanceSquared(state.Position,centreToAvoid)<radius*radius))return false;

        Vector2 low=new(float.PositiveInfinity),high=new(float.NegativeInfinity);
        foreach(var vertex in hull)
        {
            if(!GeometrySweep.Finite(vertex))return false;
            low=Vector2.Min(low,vertex);high=Vector2.Max(high,vertex);
        }
        float width=high.X-low.X,centre=(low.X+high.X)*.5f;
        if(!(width>0) || !(high.Y>low.Y))return false;
        var scene=GeometryIndex.Get(edges);
        // All candidate shelves share one time-indexed forecast for this
        // planning tick. Only a clear descent through contact is a proof.
        var forecast=ice is {Length:>0} ? ice.Select(b=>new IceForecast(b,ForecastSteps,StepSeconds)).ToArray() : null;
        bool ClearIce(Vector2 from,Vector2 to,int tick,float extra)
        {
            float margin=1+Math.Min(2,tick*StepSeconds*.15f)+extra;
            var min=Vector2.Min(from,to)+low;
            var max=Vector2.Max(from,to)+high;
            for(int i=0;i<forecast!.Length;i++)
            {
                var body=ice![i];
                var path=forecast[i];
                if(!path.CouldMeet(min-new Vector2(margin),max+new Vector2(margin),(tick+1)*StepSeconds))continue;
                var start=path.At(tick);
                var offset=start-body.Position;
                var delta=path.At(tick+1)-start;
                if(!GeometrySweep.Finite(offset) || !GeometrySweep.Finite(delta))return false;
                if(!path.SweptBoundsOverlap(min,max,offset,delta,margin))continue;
                foreach(var edge in body.Edges)
                {
                    var moving=new ObstacleEdge(edge.A+offset,edge.B+offset,delta/StepSeconds);
                    if(extra>0 ? GeometrySweep.Intersects(hull,from,to,moving,0,StepSeconds,margin)
                        : !GeometrySweep.SafeMotion(hull,from,to,moving,0,StepSeconds,margin))return false;
                }
            }
            return true;
        }
        Func<Vector2,Vector2,int,float,bool>? movingClear=forecast==null?null:ClearIce;
        // Keep the original stop only while the whole trajectory remains possible.
        (float Left,float Right)? priorContact=null;
        if(priorX is {} keep && float.IsFinite(keep) &&
            Reach(snapshot,hull,scene,rock,currents,keep,centre,width,exclusion,radius,movingClear,out var retained,out priorContact,out _))
        {targetX=keep;command=retained;return true;}

        float vx=state.Velocity.X;
        float coast=state.Position.X+centre+vx*StepSeconds+MathF.CopySign(model.StoppingDistanceX(vx),vx);
        // With no current, every candidate has the same vertical trajectory.
        // Discard deep terrain outside that envelope before doing any sweeps.
        float below=float.NegativeInfinity;
        if(currents.IsEmpty)
        {
            var end=state;
            for(int i=0;i<ForecastSteps;i++)
                end=PhysicsPredictor.Step(model,end,new(0,100),StepSeconds);
            if(end.IsFinite)below=end.Position.Y+low.Y-.01f;
        }
        var choices=new List<(float Cost,float X)>();
        foreach(var edge in edges)
        {
            if(!Floor(edge,rock) || Math.Max(edge.A.Y,edge.B.Y)<below)continue;
            float left=Math.Min(edge.A.X,edge.B.X),right=Math.Max(edge.A.X,edge.B.X);
            float inset=Math.Min((right-left)*.5f,width*.5f+.5f);
            float x=Math.Clamp(coast,left+inset,Math.Max(left+inset,right-inset));
            float drop=state.Position.Y+low.Y-Height(edge,x);
            if(drop< -width*MaxSlope)continue;
            float grade=Grade(edge);
            float cost=Math.Max(0,drop)+grade*width;
            choices.Add((cost+Math.Abs(x-coast),x-centre));
            // If braking alone leaves enough support, avoid building up
            // sideways speed to improve an already reachable touchdown.
            if(coast>=left+width*SupportFraction && coast<=right-width*SupportFraction &&
                Math.Abs(x-coast)>.1f)
                choices.Add((cost,coast-centre));
            // A long hull need not be entirely over the shelf. Try a nearer
            // stop with support beyond both sides of the centre if there is
            // too little time left to cross the whole lip and brake.
            float nearInset=width*.28f+.6f;
            if(nearInset<inset)
            {
                float near=Math.Clamp(coast,left+nearInset,right-nearInset);
                if(Math.Abs(near-x)>.1f)
                    choices.Add((cost+Math.Abs(x-coast)+.5f,near-centre));
            }
        }
        choices.Sort();
        // Different heights on the same vertical line produce exactly the
        // same descent. A rejected path cannot reach a deeper candidate.
        var tested=new HashSet<float>();
        foreach(var (_,x) in choices)
        {
            if(!tested.Add(x))continue;
            (float Left,float Right)? obstruction=priorContact;
            if(x!=priorX && Reach(snapshot,hull,scene,rock,currents,x,centre,width,exclusion,radius,movingClear,
                out var first,out obstruction,out _))
            {targetX=x;command=first;return true;}
            // A wide shelf may have only one natural braking point. When a
            // projection covers it, try clearing each end with the whole hull.
            // A new descent still needs a stopped, supported landing.
            if(obstruction is not {} obstacle)continue;
            float a=obstacle.Left-high.X-1.1f;
            float b=obstacle.Right-low.X+1.1f;
            if(Math.Abs(a+centre-coast)>Math.Abs(b+centre-coast))(a,b)=(b,a);
            for(int side=0;side<2;side++)
            {
                float candidate=side==0?a:b;
                if(!float.IsFinite(candidate) || !tested.Add(candidate) ||
                    !Reach(snapshot,hull,scene,rock,currents,candidate,centre,width,exclusion,radius,movingClear,
                        out var shifted,out _,out _))continue;
                targetX=candidate;command=shifted;return true;
            }
        }
        // A proven shelf always wins, even over a previously selected slope.
        if(!allowSlopes)return false;
        // Only spend extra forecasts when there is milder terrain than a wall.
        choices.Clear();
        foreach(var edge in edges)
        {
            if(!Floor(edge,rock,RoughSlope) || Grade(edge)<=MaxSlope || Math.Max(edge.A.Y,edge.B.Y)<below)continue;
            float left=Math.Min(edge.A.X,edge.B.X),right=Math.Max(edge.A.X,edge.B.X);
            float inset=Math.Min((right-left)*.5f,width*.7f+.5f);
            float x=Math.Clamp(coast,left+inset,Math.Max(left+inset,right-inset));
            float drop=state.Position.Y+low.Y-Height(edge,x);
            if(drop< -width*RoughSlope)continue;
            Offer(choices,(Math.Max(0,drop)+Grade(edge)*width+Math.Abs(x-coast),x-centre));
        }
        if(choices.Count==0)return false;
        if(priorX is {} prior && float.IsFinite(prior))Offer(choices,(-1,prior));
        // Score the actual default action, including drive lag and current.
        Reach(snapshot,hull,scene,rock,currents,0,centre,width,exclusion,radius,movingClear,
            out _,out _,out float best,rough:true,brake:true);
        foreach(var (_,x) in choices)
        {
            if(Reach(snapshot,hull,scene,rock,currents,x,centre,width,exclusion,radius,movingClear,
                out var input,out _,out float risk,rough:true))
            {
                // Avoid changing course for a marginal or equal improvement.
                risk+=.1f*Math.Abs(x+centre-coast);
                if(risk+.5f<best)
                {best=risk;targetX=x;command=input;rough=true;}
            }
        }
        return rough;
    }

    // Keep at most eight distinct half-metre stopping positions, even on a
    // heavily subdivided floor. Compare both cost and X for stable ties.
    private static void Offer(List<(float Cost,float X)> choices,(float Cost,float X) candidate)
    {
        if(!float.IsFinite(candidate.X) || !float.IsFinite(candidate.Cost) ||
            choices.Count==RoughAttempts && candidate.CompareTo(choices[^1])>=0)return;
        for(int i=0;i<choices.Count;i++)
        {
            if(MathF.Round(candidate.X*2)!=MathF.Round(choices[i].X*2))continue;
            if(candidate.CompareTo(choices[i])>=0)return;
            choices.RemoveAt(i);
            break;
        }
        if(choices.Count==RoughAttempts)choices.RemoveAt(RoughAttempts-1);
        choices.Insert(~choices.BinarySearch(candidate),candidate);
    }

    private static bool Floor(ObstacleEdge e,IReadOnlySet<ObstacleEdge> rock,float slope=MaxSlope)=>
        !e.QueryBoundary && !e.ShipOnly && !e.DockingFixture && e.Velocity==Vector2.Zero &&
        Math.Abs(e.A.X-e.B.X)>.01f && Math.Abs(e.A.Y-e.B.Y)<=slope*Math.Abs(e.A.X-e.B.X) &&
        rock.Contains(e);

    private static float Grade(ObstacleEdge e)=>Math.Abs((e.B.Y-e.A.Y)/(e.B.X-e.A.X));
    private static float Height(ObstacleEdge e,float x)=>e.A.Y+(x-e.A.X)*(e.B.Y-e.A.Y)/(e.B.X-e.A.X);

    private static Vector2 Steer(PhysicsModel model,PhysicsState state,float x,float current)
    {
        float dx=x-state.Position.X,v=state.Velocity.X;
        float brake=model.ForceFor(-dx)/model.Mass-MathF.CopySign(1,dx)*current;
        float speed=RouteFollower.ApproachSpeed(Math.Abs(dx),brake*.85f,.45f);
        float demand=(MathF.CopySign(speed,dx)-v)/.35f+model.DragX*v*Math.Abs(v)-current;
        return new(Math.Clamp(demand*model.Mass/model.ForceFor(demand),-1,1)*100,100);
    }

    private static bool Reach(PhysicsSnapshot snapshot,Vector2[] hull,GeometryIndex scene,IReadOnlySet<ObstacleEdge> rock,
        ReadOnlySpan<RouteFlow> currents,float x,float centre,float width,Vector2? exclusion,float radius,
        Func<Vector2,Vector2,int,float,bool>? movingClear,out Vector2 first,out (float Left,float Right)? obstruction,
        out float risk,bool rough=false,bool brake=false)
    {
        var (model,state)=snapshot;
        first=default;
        obstruction=null;
        risk=float.PositiveInfinity;
        for(int i=0;i<ForecastSteps;i++)
        {
            var flow=RouteFlow.Sample(currents,state.Position);
            var input=brake ? new Vector2(PhysicsPredictor.BrakeCommand(model,state,flow).X,100) : Steer(model,state,x,flow.X);
            if(i==0)first=input;
            var next=PhysicsPredictor.Step(model,state,input,StepSeconds,flow);
            if(!next.IsFinite || exclusion is {} avoid &&
                !WreckClearance.CanReturn(state.Position,next.Position,avoid,radius))return false;
            if(movingClear!=null && !movingClear(state.Position,next.Position,i,0))return false;
            float t=i*StepSeconds;
            ObstacleEdge? contact=null;
            bool unsafeContact=false;
            float fraction=float.PositiveInfinity,offset=0;
            var nearby=scene.Query(hull,state.Position,next.Position,t,StepSeconds,.5f);
            foreach(var edge in nearby)
            {
                if(!Floor(edge,rock,rough?RoughSlope:MaxSlope))
                {
                    if(!GeometrySweep.SafeMotion(hull,state.Position,next.Position,edge,t,StepSeconds,.5f))
                    {
                        if(Math.Max(Math.Abs(state.Velocity.X),Math.Abs(next.Velocity.X))<=.4f &&
                            BelowTouchdown(edge,nearby,rock,hull,state.Position,next.Position))continue;
                        if(edge.QueryBoundary || edge.ShipOnly || edge.DockingFixture || edge.Velocity!=Vector2.Zero)
                        {obstruction=null;return false;}
                        // More than one projection can enter the swept keel
                        // in this step. Clear their combined width, whichever
                        // one the spatial index happened to enumerate first.
                        float left=Math.Min(edge.A.X,edge.B.X),right=Math.Max(edge.A.X,edge.B.X);
                        obstruction=obstruction is {} span
                            ? (Math.Min(span.Left,left),Math.Max(span.Right,right)) : (left,right);
                    }
                    continue;
                }
                if(obstruction.HasValue || unsafeContact)continue;
                bool hit=GeometrySweep.Intersects(hull,state.Position,next.Position,edge,t,StepSeconds,0);
                if(!hit && (!rough || Grade(edge)<=MaxSlope ||
                    GeometrySweep.SafeMotion(hull,state.Position,next.Position,edge,t,StepSeconds,.5f)))continue;
                // Reject a glancing strike at a lip, an underside or a shelf
                // reached too early to stop lateral drift.
                if(next.Velocity.Y>=0 || Math.Max(Math.Abs(state.Velocity.X),Math.Abs(next.Velocity.X))>.4f ||
                    !brake && Math.Abs(next.Position.X-x)>.5f){unsafeContact=true;continue;}
                foreach(var p in hull)
                    if(state.Position.Y+p.Y<Height(edge,state.Position.X+p.X)-.01f){unsafeContact=true;break;}
                if(!hit || unsafeContact)continue;
                // A step can cross several shelves. The upper lip bears the
                // first load even when the lower shelf would support the keel.
                if(!FirstContact(edge,hull,state.Position,next.Position,centre,out float part,out float lateral))
                {unsafeContact=true;continue;}
                if(part>fraction || part==fraction && contact is {} other &&
                    !PreferContact(edge,lateral,other,offset))continue;
                fraction=part;offset=lateral;contact=edge;
            }
            if(obstruction.HasValue || unsafeContact)return false;
            if(contact is {} support)
            {
                if(rough)
                {
                    risk=TerrainRisk(snapshot,hull,scene,rock,support,centre,width,exclusion,radius,movingClear,
                        i,flow,Vector2.Lerp(state.Position,next.Position,fraction),next,offset);
                    return float.IsFinite(risk);
                }
                return Supported(support,Vector2.Lerp(state.Position,next.Position,fraction).X+centre,width,rock,
                    scene.Query(hull,state.Position,next.Position,t,StepSeconds,width*MaxSlope+.5f));
            }
            state=next;
        }
        return false;
    }

    // At a shared vertex prefer the steeper face, then a fixed tie-break
    // independent of the order/orientation of the geometry supplied by the game.
    private static bool PreferContact(ObstacleEdge a,float offsetA,ObstacleEdge b,float offsetB)
    {
        static (float,float,float,float,float,float) Order(ObstacleEdge e,float offset)
        {
            var (left,right)=e.A.X<e.B.X?(e.A,e.B):(e.B,e.A);
            return (-Grade(e),offset,left.X,left.Y,right.X,right.Y);
        }
        return Order(a,offsetA).CompareTo(Order(b,offsetB))<0;
    }

    // Intersect the actual keel with the finite face, not its infinite line.
    // A vertex stabbing the middle of a flat keel is not a bearing surface.
    private static bool FirstContact(ObstacleEdge edge,Vector2[] hull,Vector2 from,Vector2 to,float centre,
        out float fraction,out float offset)
    {
        float gap=float.PositiveInfinity;
        foreach(var v in hull)gap=Math.Min(gap,from.Y+v.Y-Height(edge,from.X+v.X));
        float travel=from.Y-to.Y+Height(edge,to.X)-Height(edge,from.X);
        fraction=Math.Clamp(gap/travel,0,1);
        offset=0;
        if(!(travel>0) || !float.IsFinite(fraction))return false;
        float x=from.X+(to.X-from.X)*fraction;
        float left=float.PositiveInfinity,right=float.NegativeInfinity;
        foreach(var v in hull)
        {
            if(from.Y+v.Y-Height(edge,from.X+v.X)>gap+.001f)continue;
            left=Math.Min(left,x+v.X);right=Math.Max(right,x+v.X);
        }
        left=Math.Max(left,Math.Min(edge.A.X,edge.B.X));
        right=Math.Min(right,Math.Max(edge.A.X,edge.B.X));
        if(left>right)return false;
        offset=Math.Clamp(x+centre,left,right)-(x+centre);
        return true;
    }

    // Risk is expressed as equivalent extra fall distance. Project the impact
    // onto the slope without relying on friction. Require room for the hull
    // and a delayed horizontal stop before the slope runs out or turns steep.
    private static float TerrainRisk(PhysicsSnapshot snapshot,Vector2[] hull,GeometryIndex scene,
        IReadOnlySet<ObstacleEdge> rock,ObstacleEdge contact,float centre,float width,Vector2? exclusion,float radius,
        Func<Vector2,Vector2,int,float,bool>? movingClear,int tick,Vector2 flow,Vector2 at,PhysicsState next,float offset)
    {
        const float reject=float.PositiveInfinity,reaction=.45f;
        var model=snapshot.Model;
        float slope=(contact.B.Y-contact.A.Y)/(contact.B.X-contact.A.X);
        float scale=1+slope*slope;
        float speed=(next.Velocity.X+slope*next.Velocity.Y)/scale;
        float sink=PhysicsPredictor.Buoyancy(model,next.WaterVolume)+flow.Y;
        float load=(flow.X+slope*sink)/scale;
        // A current can reverse the slide. In that case reserve both sides
        // and use the weaker drive, including residual thrust during reversal.
        bool left=speed<0 || load<0,right=speed>0 || load>0;
        float force=left && right ? Math.Min(model.ForceFor(1),model.ForceFor(-1)) : model.ForceFor(left?1:-1);
        float brake=force/(scale*model.Mass)-Math.Abs(load);
        if(!(brake>0))return reject;
        float drift=Math.Abs(speed)+Math.Abs(next.EngineFraction)*model.ForceFor(next.EngineFraction)/
            (scale*model.Mass*PhysicsModel.DriveResponseRate);
        float delayed=drift+reaction*Math.Abs(load);
        float seconds=reaction+delayed/brake;
        float slide=(drift+delayed)*reaction*.5f+delayed*delayed/(2*brake);
        if(!(seconds<=4 && slide<=width*.5f))return reject;
        float radiusNeeded=slide*MathF.Sqrt(1+RoughSlope*RoughSlope);
        if(exclusion is {} avoid && Vector2.Distance(at,avoid)<radius+radiusNeeded)return reject;
        int end=tick+1+(int)MathF.Ceiling(seconds/StepSeconds);
        if(end>ForecastSteps)return reject;
        if(movingClear!=null)
            for(int j=tick;j<end;j++)
                if(!movingClear(at,at,j,radiusNeeded))return reject;
        var near=scene.Query(hull,at,at,tick*StepSeconds,(end-tick)*StepSeconds,width+.5f);
        float mid=at.X+centre;
        float elevation=Height(contact,mid+offset),lowest=elevation;
        Span<ObstacleEdge> footprint=stackalloc ObstacleEdge[48];
        int used=0;
        if(!TraceSupport(contact,near,rock,mid-width*.5f-(left?slide:0),-1,ref lowest,footprint,ref used) ||
            !TraceSupport(contact,near,rock,mid+width*.5f+(right?slide:0),1,ref lowest,footprint,ref used))return reject;
        foreach(var edge in near)
            if(!footprint[..used].Contains(edge) && GeometrySweep.Intersects(hull,at,at,edge,tick*StepSeconds,
                (end-tick)*StepSeconds,radiusNeeded+.5f))return reject;
        return snapshot.State.Position.Y-at.Y+(elevation-lowest)+slide+
            Math.Abs(slope)*(width+Math.Abs(offset));
    }

    // Follow only connected rock. A low surface across a gap is a second
    // fall, even if it happens to sit directly under the projected stern.
    private static bool TraceSupport(ObstacleEdge edge,ReadOnlySpan<ObstacleEdge> near,IReadOnlySet<ObstacleEdge> rock,
        float limit,int direction,ref float lowest,Span<ObstacleEdge> footprint,ref int used)
    {
        for(int i=0;i<footprint.Length/2;i++)
        {
            footprint[used++]=edge;
            var end=direction*(edge.B.X-edge.A.X)>0?edge.B:edge.A;
            if(direction*(end.X-limit)>=0)
            {
                lowest=Math.Min(lowest,Height(edge,limit));
                return true;
            }
            lowest=Math.Min(lowest,end.Y);
            ObstacleEdge? extension=null;
            foreach(var next in near)
            {
                var (a,b)=direction*(next.B.X-next.A.X)>0?(next.A,next.B):(next.B,next.A);
                if(direction*(b.X-end.X)<=0 || Vector2.DistanceSquared(a,end)>=.0001f || !Floor(next,rock,RoughSlope))continue;
                if(extension is {} prior && prior!=next)return false;
                extension=next;
            }
            if(extension is not {} more)return false;
            edge=more;
        }
        return false;
    }

    // At a cliff the shelf and the steep face share a vertex. The clearance
    // sweep can reach that face just before the keel reaches the shelf, or
    // continue through it after touchdown within the same simulation step.
    // Only the part below the first contact plane is hidden by the shelf.
    private static bool BelowTouchdown(ObstacleEdge side,ReadOnlySpan<ObstacleEdge> nearby,
        IReadOnlySet<ObstacleEdge> rock,Vector2[] hull,Vector2 from,Vector2 to)
    {
        if(side.QueryBoundary || side.ShipOnly || side.DockingFixture || side.Velocity!=Vector2.Zero ||
            !rock.Contains(side) || to.Y>=from.Y)return false;
        var (top,foot)=side.A.Y>side.B.Y?(side.A,side.B):(side.B,side.A);
        foreach(var floor in nearby)
        {
            if((top!=floor.A && top!=floor.B) || !Floor(floor,rock) || foot.Y>=Height(floor,foot.X))continue;
            float gap=float.PositiveInfinity;
            foreach(var v in hull)
                gap=Math.Min(gap,from.Y+v.Y-Height(floor,from.X+v.X));
            if(gap<0)continue;
            float travel=from.Y-to.Y+Height(floor,to.X)-Height(floor,from.X);
            if(travel<gap)return true; // Entire sweep remains above solid rock.
            float offset=from.X+(to.X-from.X)*(travel>0?gap/travel:0);
            foreach(var v in hull)
            {
                if(from.Y+v.Y-Height(floor,from.X+v.X)>gap+.0001f)continue;
                float x=offset+v.X;
                if(x>=Math.Min(floor.A.X,floor.B.X) && x<=Math.Max(floor.A.X,floor.B.X) &&
                    GeometrySweep.Intersects(hull,from,to,floor,0,StepSeconds,0))return true;
            }
        }
        return false;
    }

    // The sea floor can be split into many short Voronoi segments. Require
    // continuous support on both sides of the hull centre, never across a gap.
    private static bool Supported(ObstacleEdge contact,float mid,float width,IReadOnlySet<ObstacleEdge> rock,
        ReadOnlySpan<ObstacleEdge> near)
    {
        var (left,right)=contact.A.X<contact.B.X?(contact.A,contact.B):(contact.B,contact.A);
        float margin=width*SupportFraction;
        while(left.X>mid-margin || right.X<mid+margin)
        {
            bool extended=false;
            foreach(var edge in near)
            {
                if(!Floor(edge,rock))continue;
                var (a,b)=edge.A.X<edge.B.X?(edge.A,edge.B):(edge.B,edge.A);
                if(left.X>mid-margin && a.X<left.X && Vector2.DistanceSquared(b,left)<.0001f)
                {left=a;extended=true;}
                if(right.X<mid+margin && b.X>right.X && Vector2.DistanceSquared(a,right)<.0001f)
                {right=b;extended=true;}
            }
            if(!extended)return false;
        }
        return true;
    }
}
