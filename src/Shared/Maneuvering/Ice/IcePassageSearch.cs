using System.Diagnostics;
using System.Numerics;
namespace EnhancedAutopilot.Prototype;

// Incremental comparison, not a permission to move. Every proposed first command
// is checked again against the live scene by MovingIcePolicy, including stopping.
internal sealed class IcePassageSearch
{
    internal const float Step=.25f;
    internal const int ForecastSteps=240; // Up to 32 seconds of feedback, bounded complete braking tail (60 s total).
    internal sealed record Choice(int Side,int Wait,Vector2[] Points,float Cost,bool Escape=false);
    private PhysicsSnapshot snapshot;
    private Vector2[] hull=Array.Empty<Vector2>();
    private MovingIceBody[] ice=Array.Empty<MovingIceBody>();
    private IceForecast[] forecast=Array.Empty<IceForecast>();
    private GeometryIndex terrainGeometry=GeometryIndex.Get([]);
    private Vector2 low,high,axis,goal;
    private Choice[] choices=Array.Empty<Choice>();
    private PhysicsState predicted;
    private int index,tick,leg,wall,sceneHash;
    private float age,length;
    private bool braking;
    private float[] costs=Array.Empty<float>();
    private string[] outcomes=Array.Empty<string>();
    private string failure="";
    internal Choice? Best {get;private set;}
    internal Choice? BestPassage {get;private set;}
    internal bool Complete=>index>=choices.Length;
    internal bool EvidenceLimited {get;private set;}
    internal bool ProvesNoPass=>choices.Length>0 && Complete && Best==null && !EvidenceLimited;
    internal int CandidateCount=>choices.Length;
    internal ReadOnlySpan<Choice> Candidates=>choices;
    internal int CompletedCandidates=>index;
    internal ReadOnlySpan<float> Costs=>costs;
    internal ReadOnlySpan<string> Outcomes=>outcomes;
    internal void Reset(){choices=Array.Empty<Choice>();costs=Array.Empty<float>();Best=BestPassage=null;wall=0;age=0;index=0;EvidenceLimited=false;}
    internal void Elapse(float elapsed){age+=Math.Clamp(elapsed,0,.5f);}

    internal void Prepare(PhysicsSnapshot current,Vector2[] shape,ObstacleEdge[] obstacles,
        MovingIceBody[] bodies,Vector2[][] positions,CreatureThreat[] actors,Vector2 route,int blocker,float elapsed)
        =>Prepare(current,shape,obstacles,bodies,bodies.Select((b,i)=>new IceForecast(b,ForecastSteps,Step,positions[i])).ToArray(),actors,route,blocker,elapsed);
    internal void Prepare(PhysicsSnapshot current,Vector2[] shape,ReadOnlySpan<ObstacleEdge> obstacles,
        MovingIceBody[] bodies,IceForecast[] positions,CreatureThreat[] actors,Vector2 route,int blocker,float elapsed)
    {
        var forward=route.LengthSquared()>.01f?Vector2.Normalize(route):Vector2.UnitX;
        // A scene change invalidates scores, never silently validates an old path.
        // Query limits follow the vessel, and native collections can change order.
        // Neither restarts an unfinished comparison of the same physical scene.
        // The original limits remain in the immutable geometry index; every selected
        // command is independently checked against the current limits by the caller.
        int hash=17,edgeCount=0,edgeHash=0;
        foreach(var edge in obstacles)
            if(!edge.QueryBoundary && edge.Velocity.LengthSquared()<1e-8f)
            {edgeHash=unchecked(edgeHash+edge.GetHashCode());edgeCount++;}
        hash=unchecked(hash*31+edgeHash);hash=unchecked(hash*31+edgeCount);
        foreach(var point in shape)hash=unchecked(hash*31+point.GetHashCode());
        foreach(var id in bodies.Select(b=>b.Id).OrderBy(id=>id))hash=unchecked(hash*31+id);
        bool modelChanged=current.Model.ForecastChanged(snapshot.Model);
        if(wall==blocker&&choices.Length>0&&age<(Complete?2:4)&&hash==sceneHash&&!modelChanged&&
            Vector2.Dot(axis,forward)>.95f&&Vector2.Distance(current.State.Position,snapshot.State.Position)<Math.Max(10,snapshot.State.Velocity.Length()*4+5)&&
            SameCrossings(bodies,positions))return;
        Reset();wall=blocker;sceneHash=hash;snapshot=current;axis=forward;
        hull=shape.ToArray();terrainGeometry=GeometryIndex.Get(obstacles);ice=bodies;
        forecast=positions;
        low=new(float.PositiveInfinity);high=new(float.NegativeInfinity);
        foreach(var point in hull){low=Vector2.Min(low,point);high=Vector2.Max(high,point);}
        int bodyIndex=Array.FindIndex(bodies,b=>b.Id==blocker);
        if(bodyIndex<0)return;
        var body=bodies[bodyIndex];var tangent=new Vector2(-axis.Y,axis.X);
        float front=float.NegativeInfinity,back=float.PositiveInfinity,left=float.NegativeInfinity,right=float.PositiveInfinity;
        // Four-second swept envelope seeds coarse candidates. Exact moving shapes
        // are still checked at every prediction step for every candidate.
        foreach(var edge in body.Edges)
        foreach(var vertex in new[]{edge.A,edge.B})
        for(int step=0;step<=16;step+=4)
        {
            var relative=vertex+positions[bodyIndex].At(step)-body.Position-current.State.Position;
            float x=Vector2.Dot(relative,axis),y=Vector2.Dot(relative,tangent);
            front=Math.Max(front,x);back=Math.Min(back,x);left=Math.Max(left,y);right=Math.Min(right,y);
        }
        float radiusX=0,radiusY=0;
        foreach(var point in hull){radiusX=Math.Max(radiusX,Math.Abs(Vector2.Dot(point,axis)));radiusY=Math.Max(radiusY,Math.Abs(Vector2.Dot(point,tangent)));}
        if(!float.IsFinite(front))return;
        float exit=Math.Max(15,front+radiusX+6);
        goal=current.State.Position+axis*(exit+8);
        Vector2[] Around(float lateral)=>new[]{current.State.Position+axis*Math.Max(0,back-radiusX-4)+tangent*lateral,
            current.State.Position+axis*exit+tangent*lateral};
        // Absolute vertical release is distinct from a route-relative bypass. Prefer
        // moving against the blocker's current vertical motion, but check both sides.
        // Escapes are local freedom/stop proofs, never proof of the complete passage.
        float preferred=body.Velocity.Y>0?-1:1;
        Choice Vertical(float distance)=>new(distance>0?1:-1,0,
            new[]{current.State.Position+new Vector2(0,distance)},0,Escape:true);
        // The next route waypoint may be above/below a chunk while a short
        // horizontal or diagonal advance is already clear. Prove that local
        // advance and its stop instead of following the chunk vertically.
        var advance=Math.Abs(axis.X)>.25f?new Vector2(Math.Sign(axis.X)*30,0):axis*20;
        var away=new Vector2(0,body.Position.Y>=current.State.Position.Y?-10:10);
        choices=new[]{new Choice(0,0,new[]{goal},0),
            new Choice(0,0,new[]{current.State.Position+advance},0),
            new Choice(0,0,new[]{current.State.Position+advance+away},0),new Choice(1,0,Around(left+radiusY+4),0),
            new Choice(-1,0,Around(right-radiusY-4),0),new Choice(0,8,new[]{goal},0),new Choice(0,16,new[]{goal},0),
            Vertical(preferred*15),Vertical(preferred*30),Vertical(-preferred*15),Vertical(-preferred*30)};
        costs=Enumerable.Repeat(float.PositiveInfinity,choices.Length).ToArray();
        outcomes=Enumerable.Repeat("pending",choices.Length).ToArray();
        Begin();
    }
    private bool SameCrossings(MovingIceBody[] bodies,IceForecast[] updated)
    {
        if(bodies.Length!=ice.Length)return false;
        int at=Math.Clamp((int)(age/Step),0,ForecastSteps);
        const int lookAhead=8; // two seconds
        for(int i=0;i<bodies.Length;i++)
        {
            int old=i;
            if(ice[old].Id!=bodies[i].Id)
            {
                for(old=0;old<ice.Length&&ice[old].Id!=bodies[i].Id;old++) { }
                if(old==ice.Length)return false;
            }
            var predicted=forecast[old].At(at);
            var position=bodies[i].Position;
            if(Vector2.DistanceSquared(position,predicted)>4)return false;
            // A collision can change the next crossing before the body moves
            // appreciably. Compare displacements at matching forecast ages,
            // not raw velocities that naturally change along the spring path.
            int steps=Math.Min(lookAhead,Math.Min(updated[i].Steps,forecast[old].Steps-at));
            if(steps>0 && Vector2.DistanceSquared(updated[i].At(steps)-position,
                forecast[old].At(at+steps)-predicted)>4)return false;
        }
        return true;
    }
    private void Begin(){predicted=snapshot.State;tick=leg=0;length=0;braking=false;failure="";}
    internal static Vector2 Command(Choice choice,PhysicsModel model,PhysicsState state,ref int point)
    {
        point=Math.Clamp(point,0,choice.Points.Length-1);
        while(point<choice.Points.Length-1&&Vector2.DistanceSquared(state.Position,choice.Points[point])<4)point++;
        return RouteFollower.Command(model,state,choice.Points[point]-state.Position);
    }
    internal int StepsPerSlice(float elapsed)
    {
        // Aim to finish even a full-length comparison before the snapshot expires.
        // The first observation already paid for the scene, forecasts and lanes.
        // On subsequent calls budget the remaining work, including a partial lane.
        if(age<=0)return 64;
        int slices=Math.Max(1,(int)((3.8f-age)/Math.Clamp(elapsed,.05f,.5f)));
        int remaining=(choices.Length-index)*ForecastSteps-tick;
        return Math.Clamp((remaining+slices-1)/slices,64,384);
    }
    internal void Advance(long deadline,int maxSteps=64)
    {
        int work=0;
        while(!Complete&&work++<maxSteps&&Stopwatch.GetTimestamp()<deadline)
        {
            var choice=choices[index];
            while(leg<choice.Points.Length&&Vector2.DistanceSquared(predicted.Position,choice.Points[leg])<4)leg++;
            bool reached=leg==choice.Points.Length;
            if(reached||tick>=128)braking=true;
            Vector2 command=braking?PhysicsPredictor.BrakeCommand(snapshot.Model,predicted):tick<choice.Wait?
                PositionKeeper.Command(snapshot.Model,predicted,snapshot.State.Position,true):
                RouteFollower.Command(snapshot.Model,predicted,choice.Points[leg]-predicted.Position);
            var next=PhysicsPredictor.Step(snapshot.Model,predicted,command,Step);
            bool safe=next.IsFinite&&Safe(predicted.Position,next.Position,tick);
            length+=Vector2.Distance(predicted.Position,next.Position);predicted=next;tick++;
            if(!safe||tick>=ForecastSteps||braking&&predicted.Velocity.LengthSquared()<.0225f)
            {
                outcomes[index]=!safe?$"{failure} at {tick*Step:0.00}s":!reached?$"passage incomplete ({leg}/{choice.Points.Length})":predicted.Velocity.LengthSquared()>=.0225f?"stopping incomplete":"safe";
                // Unknown space and a truncated simulation are not proof that the
                // physical passage is closed, and must never authorize gunfire.
                if(failure=="query boundary" || safe && (!reached || predicted.Velocity.LengthSquared()>=.0225f))EvidenceLimited=true;
                // Do not rank an attractive start whose complete passage was never
                // demonstrated, or a forecast that ran out before stopping.
                if(safe&&reached&&predicted.Velocity.LengthSquared()<.0225f)
                {
                    // Passage and stop are simulated. The remaining lateral return
                    // is an efficiency penalty; its safety is replanned live.
                    float cost=tick*Step+length*.025f+Vector2.Distance(predicted.Position,goal)/Math.Max(1,snapshot.Model.MaximumHorizontalSpeed*.6f);
                    costs[index]=cost;
                    if(Best==null||cost<Best.Cost)Best=choice with {Cost=cost};
                    if(!choice.Escape&&choice.Wait==0&&(BestPassage==null||cost<BestPassage.Cost))BestPassage=choice with {Cost=cost};
                }
                index++;if(!Complete)Begin();
            }
        }
    }
    private bool Near(Vector2 from,Vector2 to,ObstacleEdge edge,float time,float margin)
    {
        var a=edge.A+edge.Velocity*time;var b=edge.B+edge.Velocity*time;var shift=edge.Velocity*Step;
        var minimum=Vector2.Min(from,to)+low-new Vector2(margin);var maximum=Vector2.Max(from,to)+high+new Vector2(margin);
        var obstacleLow=Vector2.Min(Vector2.Min(a,b),Vector2.Min(a+shift,b+shift));
        var obstacleHigh=Vector2.Max(Vector2.Max(a,b),Vector2.Max(a+shift,b+shift));
        return !(maximum.X<obstacleLow.X||minimum.X>obstacleHigh.X||maximum.Y<obstacleLow.Y||minimum.Y>obstacleHigh.Y);
    }
    private bool Safe(Vector2 from,Vector2 to,int step)
    {
        for(int n=0;n<ice.Length;n++)
        {
            float boundMargin=1+Math.Min(2,step*Step*.15f);
            if(!forecast[n].CouldMeet(Vector2.Min(from,to)+low-new Vector2(boundMargin),Vector2.Max(from,to)+high+new Vector2(boundMargin),(step+1)*Step))continue;
            var offset=forecast[n].At(step)-ice[n].Position;
            var velocity=(forecast[n].At(step+1)-forecast[n].At(step))/Step;
            float margin=1+Math.Min(2,step*Step*.15f);
            foreach(var edge in ice[n].Edges)
            {
                var moved=new ObstacleEdge(edge.A+offset,edge.B+offset,velocity);
                if(Near(from,to,moved,0,margin)&&!GeometrySweep.SafeMotion(hull,from,to,moved,0,Step,margin)){failure="ice "+ice[n].Id;return false;}
            }
        }
        foreach(var edge in terrainGeometry.Query(hull,from,to,step*Step,Step,.8f))
            if(Near(from,to,edge,step*Step,.8f)&&!GeometrySweep.SafeMotion(hull,from,to,edge,step*Step,Step,.8f))
            {failure=edge.QueryBoundary?"query boundary":"terrain";return false;}
        return true;
    }
}
