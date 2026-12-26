using System.Diagnostics;
using System.Numerics;
namespace EnhancedAutopilot.Prototype;

// Native LevelWall.Update applies at most 1 m/s² toward a sinusoidally moving target;
// the body itself is dynamic. Its target is not the body's prescribed future position.
internal readonly record struct MovingIceBody(int Id,Vector2 Position,Vector2 Velocity,Vector2 Origin,
    Vector2 Amplitude,float Phase,float AngularSpeed,float Damping,ObstacleEdge[] Edges)
{
    // Unscripted bodies translate with their observed velocity. Giving them
    // the native spring would make them turn back towards the sampling point.
    internal bool FreeDrift {get;init;}

    internal Vector2[] Forecast(int steps,float dt)
    {
        var forecast=new IceForecast(this,steps,dt);
        return forecast.Materialize();
    }
}

// Compute precisely the same 60 Hz integration, but only as far as the actual
// mandatory or optional safety proof has progressed. Later proofs extend this
// per-update cache; no previous motion check is approximated or discarded.
internal sealed class IceForecast
{
    private readonly MovingIceBody body;
    private readonly float dt,h,phaseStep;
    private float phase;
    private readonly int substeps;
    private Vector2[] positions;
    private readonly int maximumSteps;
    private Vector2 position,velocity;
    private int filled;
    private readonly bool stationary;
    private readonly Vector2 low,high;
    internal const float MaxClearance=3;
    internal bool Stationary=>stationary;
    internal Vector2 Minimum=>low;
    internal Vector2 Maximum=>high;
    internal int ComputedSteps=>filled;
    internal int Steps=>maximumSteps;
    internal IceForecast(MovingIceBody body,int steps,float dt,Vector2[]? existing=null)
    {
        this.body=body;this.dt=dt;maximumSteps=steps;
        positions=existing is {Length:>0} && existing.Length>steps?existing:new Vector2[1];
        if(ReferenceEquals(positions,existing))filled=steps;
        positions[0]=position=body.Position;velocity=body.Velocity;
        substeps=Math.Max(1,(int)MathF.Ceiling(dt*60));h=dt/substeps;
        // Level.Update has already advanced MoveState and applied its force
        // when the helm observes the wall, before the next World.Step.
        phase=body.Phase;phaseStep=body.AngularSpeed*h;
        stationary=velocity==Vector2.Zero&&body.Amplitude==Vector2.Zero&&body.Origin==position;
        low=new(float.PositiveInfinity);high=new(float.NegativeInfinity);
        foreach(var edge in body.Edges){low=Vector2.Min(low,Vector2.Min(edge.A,edge.B));high=Vector2.Max(high,Vector2.Max(edge.A,edge.B));}
    }
    // The native clamped spring accelerates by at most 1m/s². This conservative
    // bound avoids integrating a far body before it could reach this swept hull.
    internal bool CouldMeet(Vector2 minimum,Vector2 maximum,float until)
    {
        if(body.Edges.Length==0)return false;
        if(!GeometrySweep.Finite(low)||!GeometrySweep.Finite(high)||!GeometrySweep.Finite(body.Velocity)||!float.IsFinite(until)||until<0)return true;
        float travel=stationary?0:body.Velocity.Length()*until+.5f*until*(until+1f/60);
        return !float.IsFinite(travel)||!(high.X+travel<minimum.X||low.X-travel>maximum.X||high.Y+travel<minimum.Y||low.Y-travel>maximum.Y);
    }
    // Once both forecast points are known, the translated outline fits in
    // this swept box. Use the same order of float operations as the edge test.
    internal bool SweptBoundsOverlap(Vector2 from,Vector2 to,Vector2 offset,Vector2 delta,float margin)
    {
        Vector2 a=low+offset,b=high+offset;
        Vector2 start=Vector2.Min(a,a+delta)-new Vector2(margin);
        Vector2 end=Vector2.Max(b,b+delta)+new Vector2(margin);
        return !(end.X<from.X || end.Y<from.Y || start.X>to.X || start.Y>to.Y);
    }
    internal Vector2 At(int index)
    {
        if((uint)index>(uint)maximumSteps)throw new ArgumentOutOfRangeException(nameof(index));
        if(stationary)return body.Position;
        if(index>=positions.Length)Array.Resize(ref positions,Math.Min(maximumSteps+1,Math.Max(index+1,positions.Length*2)));
        while(filled<index)
        {
            int i=++filled;
            for(int j=0;j<substeps;j++)
            {
                var delta=body.FreeDrift?Vector2.Zero:body.Origin+body.Amplitude*(float)Math.Sin(phase)-position;
                if(delta.LengthSquared()>1)delta=Vector2.Normalize(delta);
                velocity=(velocity+delta*h)*Math.Clamp(1-h*Math.Max(0,body.Damping),0,1);
                position+=velocity*h;
                phase+=phaseStep;
                if(MathF.Abs(phase)>=MathF.Tau)phase%=MathF.Tau;
            }
            positions[i]=position;
        }
        return positions[index];
    }
    // The local planner and the last moving-body check must agree about
    // the same pulse. Test in the body's frame for this step, not at a
    // constant velocity extrapolated from the observation for the whole stop.
    internal bool ClearStep(ReadOnlySpan<Vector2> hull,Vector2 hullMin,Vector2 hullMax,
        Vector2 from,Vector2 to,int step,ref int checks,int limit=int.MaxValue,bool anchored=false)
    {
        // A verified, actively held berth has no growing along-route error.
        // Still sweep its live hull and the moving outline at each forecast step.
        float margin=anchored?1:Math.Min(MaxClearance,1+step*dt*.15f);
        var min=Vector2.Min(from,to)+hullMin;
        var max=Vector2.Max(from,to)+hullMax;
        // A helm command may start one physics tick later than the sample.
        // Reserve that tick at the predicted crossing speed, including after a turn.
        const float tick=1f/60;
        if(!CouldMeet(min-new Vector2(margin),max+new Vector2(margin),(step+1)*dt+tick))return true;
        var position=At(step);
        var offset=position-body.Position;
        var velocity=(At(step+1)-position)/dt;
        if(!GeometrySweep.Finite(offset)||!GeometrySweep.Finite(velocity))return false;
        if(!anchored && margin<MaxClearance)margin=Math.Min(MaxClearance,margin+velocity.Length()*tick);
        var shift=velocity*dt;
        if(!SweptBoundsOverlap(min,max,offset,shift,margin))return true;
        var paddedMin=min-new Vector2(margin);
        var paddedMax=max+new Vector2(margin);
        foreach(var edge in body.Edges)
        {
            var moving=new ObstacleEdge(edge.A+offset,edge.B+offset,velocity);
            if(!Overlaps(paddedMin,paddedMax,moving.A,moving.B,shift))continue;
            if(++checks>limit || !GeometrySweep.SafeMotion(hull,from,to,moving,0,dt,margin))return false;
        }
        return true;
    }

    internal static bool Overlaps(Vector2 low,Vector2 high,Vector2 a,Vector2 b,Vector2 shift)
    {
        var obstacleLow=Vector2.Min(Vector2.Min(a,b),Vector2.Min(a+shift,b+shift));
        var obstacleHigh=Vector2.Max(Vector2.Max(a,b),Vector2.Max(a+shift,b+shift));
        return !(high.X<obstacleLow.X||low.X>obstacleHigh.X||high.Y<obstacleLow.Y||low.Y>obstacleHigh.Y);
    }

    internal Vector2[] Materialize()
    {
        if(positions.Length!=maximumSteps+1)Array.Resize(ref positions,maximumSteps+1);
        if(stationary)Array.Fill(positions,body.Position);
        else At(maximumSteps);
        return positions;
    }
}

// Broad phase for the specialized ice forecast. Every rejected body is beyond
// the displacement physically reachable during the complete safety horizon.
// This intentionally admits false positives instead of doing a costly trajectory
// integration for every distant wall before the bounded local proof starts.
internal static class IceCaptureRegion
{
    internal static float DistanceSquared(Vector2 point,Vector2 low,Vector2 high)
    {
        if(!GeometrySweep.Finite(point)||!GeometrySweep.Finite(low)||!GeometrySweep.Finite(high)||low.X>high.X||low.Y>high.Y)return 0;
        var delta=Vector2.Max(Vector2.Max(low-point,point-high),Vector2.Zero);
        return delta.LengthSquared();
    }
    internal static bool Relevant(Vector2 point,float radius,Vector2 low,Vector2 high,MovingIceBody body)
    {
        if(!float.IsFinite(radius)||radius<0||!GeometrySweep.Finite(body.Position)||!GeometrySweep.Finite(body.Velocity)||
            !GeometrySweep.Finite(body.Origin)||!GeometrySweep.Finite(body.Amplitude)||!float.IsFinite(body.Phase)||
            !float.IsFinite(body.AngularSpeed)||!float.IsFinite(body.Damping))return true;
        if(DistanceSquared(point,low,high)<=radius*radius)return true;
        if(body.Velocity==Vector2.Zero&&body.Amplitude==Vector2.Zero&&body.Origin==body.Position)return false;
        const double horizon=IcePassageSearch.ForecastSteps*IcePassageSearch.Step;
        if(body.FreeDrift)
        {
            var travel=body.Velocity*(float)horizon;
            return DistanceSquared(point,Vector2.Min(low,low+travel),Vector2.Max(high,high+travel))<=radius*radius;
        }
        const double h=1.0/60.0;
        // For the clamped spring use U(r)=r²/2 (r<=1), otherwise r-1/2.
        // Spring potential is 1-Lipschitz, and the target travels at most
        // |amplitude|*|angular speed| per second. A discrete Euler step obeys
        // E_next <= (E + targetMove + h²/2)/(1-h²), including damping. Iterating
        // this conservative inequality bounds the entire 60-second trajectory
        // without integrating thousands of samples for every distant wall.
        var target=body.Origin+body.Amplitude*MathF.Sin(body.Phase);
        double separation=Vector2.Distance(body.Position,target);
        double energy=.5*(double)body.Velocity.LengthSquared()+(separation<=1?.5*separation*separation:separation-.5);
        double targetSpeed=(double)body.Amplitude.Length()*Math.Abs(body.AngularSpeed);
        double bounded=(energy+targetSpeed*horizon+.5*h*horizon)*Math.Exp(horizon*h/(1-h*h));
        double extent=Math.Max(1,bounded+.5)+body.Amplitude.Length()+4;
        if(!double.IsFinite(extent)||extent>float.MaxValue/4)return true;
        var shift=body.Origin-body.Position;
        var pad=new Vector2((float)extent);
        var sweptLow=Vector2.Min(low,low+shift-pad);
        var sweptHigh=Vector2.Max(high,high+shift+pad);
        return DistanceSquared(point,sweptLow,sweptHigh)<=radius*radius;
    }
}

internal enum IceTrafficMode { Clear, Bypass, Yield, Emergency, Caution }
internal readonly record struct IceTrafficDecision(IceTrafficMode Mode,Vector2 Command,int WallId,bool PassageBlocked,bool ProvedBlocked,bool BudgetLimited=false,bool Immediate=false,float CollisionSeconds=float.PositiveInfinity,bool SafePassage=false,bool UnsafeHold=false,bool BlockerVerified=false)
{
    // The safe escape may encounter a different wall from the actual berth.
    internal int HoldBlockerId {get;init;}
    // A failed terrain forecast or exhausted comparison is not an ice collision.
    internal string Motion => Mode switch
    {
        IceTrafficMode.Clear=>"",
        IceTrafficMode.Bypass=>"МАНЁВР (ОБХОД ПОДВИЖНОГО ЛЬДА)",
        IceTrafficMode.Yield=>"УДЕРЖАНИЕ (ОЖИДАНИЕ БЕЗОПАСНОГО ПРОХОДА ЛЬДА)",
        IceTrafficMode.Caution when WallId==0=>"КОРРЕКТИРОВКА (ПРОВЕРКА БЕЗОПАСНОСТИ МАРШРУТА)",
        IceTrafficMode.Caution when !float.IsFinite(CollisionSeconds)=>"КОРРЕКТИРОВКА (ПРОВЕРКА ПРОХОДА ЛЬДА)",
        IceTrafficMode.Caution=>"КОРРЕКТИРОВКА (ПРОГНОЗ ПЕРЕСЕЧЕНИЯ СО ЛЬДОМ)",
        _ when WallId==0=>"ТОРМОЖЕНИЕ (ПРОХОД НЕ ПОДТВЕРЖДЁН)",
        _=>"ТОРМОЖЕНИЕ (ОПАСНОЕ СБЛИЖЕНИЕ СО ЛЬДОМ)"
    };
}

internal sealed class MovingIcePolicy
{
    private const float Step=.25f;
    private const int Steps=40;
    // Keep an intention, never a previously proved command. The speed,
    // thrust and clearance of the crossing are recomputed on every update.
    private enum CrossingMotion { Course, ArrestDepth, FollowFloe, Escape }
    private readonly record struct Crossing(int Wall,(int Order,int Target) Scope,Vector2 Bearing,
        Vector2 Axis,CrossingMotion Motion,int Following=0);
    private Crossing crossing;
    private (int Order,int Target) passageScope;
    internal void ForgetCrossing()=>crossing=default;
    private Vector2? anchor,escapingBerth;
    // A lateral exit from between a shelf and a rising or sinking floe.
    // Keep the turn fixed in world coordinates when rechecking the manoeuvre.
    private readonly record struct Refuge(Vector2 Goal,Vector2 Start,int Direction,int AlongY=0)
    {
        internal Vector2 Aim(Vector2 position) =>
            Direction!=0 && (position.X-Start.X)*Direction<IceForecast.MaxClearance
                ? new(Goal.X,Start.Y) : Goal;
    }
    private Refuge? refugePath;
    private int side,wallId;
    private int releaseWall,brakingWall,pulseWall;
    private Vector2 releaseCommand,retreatHeading;
    private float clearAge,sideAge,bypassProbeAge;
    private bool provedBlocked,comparisonCurrent;
    private float waitRemaining=-1;
    private Vector2 waitingCommand;
    private readonly IcePassageSearch passage=new();
    private IcePassageSearch.Choice? selectedPassage;
    private IcePassageSearch.Choice? lastWaitChoice;
    private int passagePoint;
    private ObstacleEdge[] scratch=[];

    // Per-vessel buffer. The caller consumes this view synchronously before
    // requesting another one. Searches keep only their own immutable snapshots.
    internal ReadOnlySpan<ObstacleEdge> Terrain(ReadOnlySpan<ObstacleEdge> source,HashSet<(Vector2,Vector2)> excluded)
    {
        if(excluded.Count==0)return source;
        if(scratch.Length<source.Length)scratch=new ObstacleEdge[Math.Max(source.Length,scratch.Length*2)];
        int count=0;
        foreach(var edge in source)
            if(!excluded.Contains((edge.A,edge.B)))scratch[count++]=edge;
        return scratch.AsSpan(0,count);
    }
    internal Vector2? Anchor=>anchor;
    internal bool NoSafeExit=>comparisonCurrent && passage.ProvesNoPass;
    internal bool ComparisonComplete=>comparisonCurrent && passage.CandidateCount>0&&passage.Complete&&!passage.EvidenceLimited;
    internal bool HasEscape=>selectedPassage is {Escape:true} || passage.Best is {Escape:true} ||
        refugePath.HasValue && escapingBerth.HasValue;
    internal bool SelectedEscape=>selectedPassage is {Escape:true};
    internal bool EscapingFrom(int id)=>id!=0 && wallId==id && SelectedEscape;
    internal IcePassageSearch.Choice? SelectedPassage=>selectedPassage;
    internal void Reset(){ForgetCrossing();anchor=escapingBerth=null;refugePath=null;retreatHeading=default;side=wallId=releaseWall=brakingWall=pulseWall=0;clearAge=sideAge=bypassProbeAge=0;provedBlocked=false;waitRemaining=-1;passage.Reset();selectedPassage=lastWaitChoice=null;passagePoint=0;}

    internal IceTrafficDecision Update(PhysicsSnapshot snapshot,Vector2[] hull,ReadOnlySpan<ObstacleEdge> terrain,
        MovingIceBody[] ice,Vector2 route,Vector2 planned,float elapsed,float budgetMilliseconds=2,CreatureThreat[]? creatures=null,bool defending=false,bool preferProgress=true,
        Func<Vector2,Vector2,ObstacleEdge,float,float,bool>? dockingClearance=null,Func<int,long,Vector2?>? stagingAlternative=null,
        Func<Vector2,Vector2,ObstacleEdge,float,float,bool>? berthClearance=null,bool landingVerified=false,
        Func<Vector2,Vector2>? currentAt=null,Vector2? approachAnchor=null,Vector2? detourCandidate=null,
        bool followingLocalLeg=false,Vector2? crewBerth=null,Vector2 localLeg=default,(int Order,int Target) scope=default)
    {
        comparisonCurrent=false;
        // A passage search spans several updates. A different destination
        // invalidates its candidates even if the same ice still blocks it.
        if(passageScope!=scope)
        {
            Reset();
            passageScope=scope;
        }
        // A hold, bypass and its comparison belong to the live blocker. A
        // destroyed or departed body cannot keep steering while unrelated ice
        // remains in the area. Check membership before spending the time budget.
        if (wallId != 0)
        {
            bool present = false;
            foreach (var body in ice)
                if (body.Id == wallId) { present = true; break; }
            if (!present) Reset();
        }
        var previousCrossing=crossing;
        ForgetCrossing();
        var model=snapshot.Model;var state=snapshot.State;
        var current=state.IsFinite?currentAt?.Invoke(state.Position)??default:default;
        int previousRelease=releaseWall,previousBrake=brakingWall,previousPulse=pulseWall;
        releaseWall=brakingWall=pulseWall=0;
        bool travelling=preferProgress && !defending && !landingVerified && dockingClearance==null &&
            stagingAlternative==null && berthClearance==null && !approachAnchor.HasValue && creatures is not {Length:>0};
        var verifiedBlockers=new Dictionary<int,float>();
        Vector2 forward=route.LengthSquared()>.01f?Vector2.Normalize(route):Vector2.Zero;
        Vector2? priorAnchor=anchor;
        Vector2 previousRetreat=retreatHeading;
        retreatHeading=default;
        int mandatoryBlocker=0;
        bool mandatoryUnsafeHold=false;float mandatoryHoldCollision=float.PositiveInfinity;
        IceTrafficDecision Verified(IceTrafficDecision result,int stoppedBefore=0,bool stranded=false)
        {
            // When all other choices failed or comparison time ran out, the
            // retreat must still clear every obstacle through the complete hold.
            if(mandatoryUnsafeHold && (result.BudgetLimited||stranded) && travelling && forward!=Vector2.Zero)
            {
                // The obstacle ahead and the one crossing the waiting point
                // can differ. Revalidate the fixed point even if their order changes.
                var retreat=priorAnchor is {} point && Vector2.Dot(point-state.Position,forward)<0
                    ? point : state.Position-forward*12;
                if(TryRetreat(ref retreat))
                {
                    anchor=retreat;
                    result=new(IceTrafficMode.Yield,PositionKeeper.Command(model,state,retreat,true,current:current),
                        mandatoryBlocker,true,false,BudgetLimited:result.BudgetLimited,CollisionSeconds:mandatoryHoldCollision,UnsafeHold:true);
                }
                else if(TryCrossingExit(mandatoryBlocker,mandatoryHoldCollision,true,out var alternate) ||
                    TryDiagonalExit(mandatoryBlocker,mandatoryHoldCollision,out alternate))
                    result=alternate with{BudgetLimited=result.BudgetLimited};
            }
            if(travelling && result.Mode==IceTrafficMode.Yield && mandatoryUnsafeHold &&
                anchor is {} stop && Vector2.Dot(stop-state.Position,forward)<0)
            {
                if(wallId!=mandatoryBlocker)
                {
                    // The crossing owns this retreat. A different obstacle on
                    // the route must not prolong it when the crossing is gone.
                    wallId=mandatoryBlocker;side=0;sideAge=0;provedBlocked=false;
                    selectedPassage=lastWaitChoice=null;passagePoint=0;waitRemaining=-1;passage.Reset();
                }
                retreatHeading=forward;
            }
            float collision=result.WallId!=0&&verifiedBlockers.TryGetValue(result.WallId,out var time)?time:float.PositiveInfinity;
            if(result.WallId!=0 && travelling && result.Command.X*state.Velocity.X<0 && Math.Abs(state.Velocity.X)>.5f &&
                !result.Immediate && !result.BudgetLimited && !result.SafePassage && (!result.UnsafeHold || stoppedBefore!=0) &&
                !mandatoryUnsafeHold && selectedPassage==null && result.Mode!=IceTrafficMode.Emergency)
                brakingWall=stoppedBefore!=0?stoppedBefore:result.WallId;
            if(result.Mode==IceTrafficMode.Bypass && preferProgress && !defending && !result.Immediate &&
                !result.SafePassage && !result.UnsafeHold && !mandatoryUnsafeHold && !result.BudgetLimited &&
                float.IsFinite(collision) && collision>3 && result.Command.Y!=0)
            {releaseWall=result.WallId;releaseCommand=result.Command;}
            if(travelling && result.Mode==IceTrafficMode.Bypass && selectedPassage is {Escape:true})
                crossing=new(result.WallId,scope,forward,default,CrossingMotion.Escape);
            return result with
            {
                BlockerVerified=float.IsFinite(collision),
                HoldBlockerId=mandatoryUnsafeHold?mandatoryBlocker:0,
                UnsafeHold=result.UnsafeHold||mandatoryUnsafeHold,
                CollisionSeconds=Math.Min(collision,Math.Min(result.CollisionSeconds,mandatoryHoldCollision))
            };
        }
        Vector2 brake=PhysicsPredictor.BrakeCommand(model,state,current);
        if(!model.CanPredict||!state.IsFinite||hull.Length<3)
            return new(IceTrafficMode.Emergency,brake,0,false,false);
        bool attending=crewBerth.HasValue && !preferProgress && !defending && !landingVerified &&
            dockingClearance==null && stagingAlternative==null && route==Vector2.Zero;
        passage.Elapse(elapsed);
        long deadline=float.IsFinite(budgetMilliseconds)?Stopwatch.GetTimestamp()+(long)(Math.Max(0,budgetMilliseconds)*Stopwatch.Frequency/1000):long.MaxValue;
        var forecast=ice.Select(body=>new IceForecast(body,IcePassageSearch.ForecastSteps,Step)).ToArray();
        Vector2 hullMin=new(float.PositiveInfinity),hullMax=new(float.NegativeInfinity);
        foreach(var point in hull){hullMin=Vector2.Min(hullMin,point);hullMax=Vector2.Max(hullMax,point);}
        bool Near(Vector2 from,Vector2 to,ObstacleEdge edge,float time,float duration,float margin)
        {
            var a=edge.A+edge.Velocity*time;var b=edge.B+edge.Velocity*time;
            var shift=edge.Velocity*duration;
            var low=Vector2.Min(from,to)+hullMin-new Vector2(margin);
            var high=Vector2.Max(from,to)+hullMax+new Vector2(margin);
            return IceForecast.Overlaps(low,high,a,b,shift);
        }
        bool exhausted=false,incompleteStop=false,lateTerrain=false;float lastCollision=float.PositiveInfinity;
        var terrainGeometry=GeometryIndex.Get(terrain);
        int pulseSteps=4; float lastStop=float.PositiveInfinity;
        Vector2 pulseVelocity=default;
        bool Test(Vector2 command,Vector2? hold,out Vector2 finish,out int hit,bool routeIntent=false,bool brakingOnly=false,int waitSteps=0,IcePassageSearch.Choice? escape=null,bool required=false,bool reconnect=false,bool crewHold=false,bool berthApproach=false,Refuge? exit=null)
        {
            var predicted=state;hit=0;finish=state.Position;lastCollision=lastStop=float.PositiveInfinity;
            int driveSteps=waitSteps+(routeIntent?28:waitSteps>0?12:pulseSteps);
            bool stagingPulse=stagingAlternative!=null&&!routeIntent&&!brakingOnly&&waitSteps==0&&escape==null&&hold==null;
            bool berthPulse=berthClearance!=null&&!routeIntent&&!brakingOnly&&waitSteps==0&&escape==null&&hold==null&&command==planned;
            bool stationPulse=attending && !routeIntent && !brakingOnly && waitSteps==0 && escape==null &&
                hold==null && command==planned;
            bool reached=false;int rejoin=-1;Vector2 rejoinOrigin=default,rejoinGoal=default;
            // Ten seconds is the minimum wait/interception observation, not a
            // deadline at which a still-moving boat can be declared unsafe (or
            // a route intention declared safe). Extend to its actual stop, with
            // a hard bounded cap; query boundaries remain solid throughout.
            for(int i=0;i<IcePassageSearch.ForecastSteps;i++)
            {
                if(!required&&Stopwatch.GetTimestamp()>deadline){exhausted=true;return false;}
                // A command must remain safe when the next planning update cannot arrive.
                // Brake after one second (three for a wait-and-pass candidate,
                // seven for route interception);
                // a hold uses its actual feedback throughout.
                if(escape!=null&&Vector2.DistanceSquared(predicted.Position,escape.Points[^1])<4)reached=true;
                var flow=currentAt?.Invoke(predicted.Position)??default;
                var control=rejoin>=0 ? i<rejoin+12 ? RouteFollower.Command(model,predicted,rejoinGoal-predicted.Position,current:flow) : PhysicsPredictor.BrakeCommand(model,predicted,flow) :
                    escape!=null ? reached||i>=128 ? PhysicsPredictor.BrakeCommand(model,predicted,flow) :
                    RouteFollower.Command(model,predicted,escape.Points[^1]-predicted.Position) :
                    brakingOnly?PhysicsPredictor.BrakeCommand(model,predicted,flow):hold is {} point?
                    crewHold && i==0?command:PositionKeeper.Command(model,predicted,exit?.Aim(predicted.Position)??point,!crewHold||berthApproach,current:flow):
                    i<waitSteps?PositionKeeper.Command(model,predicted,state.Position,true,current:flow):
                    i<driveSteps?command:PhysicsPredictor.BrakeCommand(model,predicted,flow);
                var next=PhysicsPredictor.Step(model,predicted,control,Step,flow);
                if(!next.IsFinite)return false;
                if(i+1==driveSteps)pulseVelocity=next.Velocity;
                // The normal motion envelope stays in force for the pulse and
                // braking. Stop expanding it only at a nearly stationary berth.
                bool anchored=(crewHold || stationPulse && float.IsFinite(lastStop)) &&
                    predicted.Velocity.LengthSquared()<=.0225f && next.Velocity.LengthSquared()<=.0225f &&
                    Vector2.DistanceSquared(next.Position,crewBerth.GetValueOrDefault())<1;
                int iceChecks=0;bool struck=false;
                for(int n=0;n<ice.Length;n++)
                {
                    if(forecast[n].ClearStep(hull,hullMin,hullMax,predicted.Position,next.Position,i,ref iceChecks,anchored:anchored))continue;
                    // Preserve one stable owner for simultaneous crossings.
                    if(!struck || ice[n].Id<hit)hit=ice[n].Id;
                    struck=true;
                }
                if(struck)
                {
                    lastCollision=(i+1)*Step;
                    if(required||routeIntent)
                        verifiedBlockers[hit]=verifiedBlockers.TryGetValue(hit,out var old)?Math.Min(old,lastCollision):lastCollision;
                    return false;
                }
                foreach(var edge in terrainGeometry.Query(hull,predicted.Position,next.Position,i*Step,Step,.8f))
                    if(Near(predicted.Position,next.Position,edge,i*Step,Step,.8f)&&
                        !(berthPulse ? berthClearance!(predicted.Position,next.Position,edge,i*Step,Step)
                            : dockingClearance!=null && (edge.DockingFixture ||
                            stagingPulse&&!edge.QueryBoundary&&!edge.ShipOnly&&edge.Velocity.LengthSquared()<=.000001f)
                            ? dockingClearance(predicted.Position,next.Position,edge,i*Step,Step)
                            : GeometrySweep.SafeMotion(hull,predicted.Position,next.Position,edge,i*Step,Step,.8f)))
                    {
                        // KeepPosition has already checked two seconds of feedback.
                        // A longer open-loop pulse may run out of room on the tail.
                        lateTerrain=i*Step>=2 && !edge.QueryBoundary && !edge.DockingFixture &&
                            !edge.ShipOnly && edge.Velocity==Vector2.Zero;
                        return false;
                    }
                predicted=next;finish=next.Position;
                if(escape==null&&hold==null&&i>=driveSteps&&predicted.Velocity.LengthSquared()<=.0225f)
                {
                    lastStop=Math.Min(lastStop,(i+1)*Step);
                    if(i>=Steps-1)return true;
                }
                if(escape!=null&&reached&&predicted.Velocity.LengthSquared()<.0225f)
                {
                    if(!reconnect)return true;
                    if(rejoin<0)
                    {
                        if(route.LengthSquared()<1)return false;
                        rejoin=i+1;rejoinOrigin=predicted.Position;
                        rejoinGoal=rejoinOrigin+Vector2.Normalize(route)*30;
                    }
                    else if(i>=rejoin+12)return Vector2.Dot(predicted.Position-rejoinOrigin,Vector2.Normalize(route))>=5;
                }
            }
            if(exit.HasValue && predicted.Velocity.LengthSquared()>.0225f)return false;
            if(escape!=null){incompleteStop=true;return false;}
            if(hold==null&&predicted.Velocity.LengthSquared()>.0225f)
            {incompleteStop=true;return false;}
            return true;
        }
        bool ProveExit(Refuge path,int blocker,float collision,out IceTrafficDecision result,bool forCrew=false)
        {
            result=default;
            if(!GeometrySweep.Finite(path.Goal) ||
                !Test(default,path.Goal,out var finish,out _,required:true,exit:path) ||
                Vector2.DistanceSquared(finish,path.Goal)>=1)return false;
            var aim=path.Aim(state.Position);
            var command=PositionKeeper.Command(model,state,aim,true,current:current);
            if(forCrew && !Test(command,null,out _,out _,required:true))return false;
            if(wallId!=blocker)Reset();
            wallId=blocker;refugePath=path;anchor=null;selectedPassage=null;waitRemaining=-1;
            if(forCrew)escapingBerth=crewBerth;
            result=new(IceTrafficMode.Bypass,command,blocker,forCrew,false,CollisionSeconds:collision,UnsafeHold:true);
            return true;
        }
        bool TrySideRefuge(Vector2 berth,int id,float collision,Refuge? previous,out IceTrafficDecision result)
        {
            result=default;
            if(collision<=3 || !float.IsFinite(collision))return false;
            int n=Array.FindIndex(ice,b=>b.Id==id);
            if(n<0 || forecast[n].Stationary)return false;
            var edge=forecast[n];
            float shift=edge.At(Math.Clamp((int)(collision/Step),0,edge.Steps)).X-ice[n].Position.X;
            float low=edge.Minimum.X+shift-hullMax.X-IceForecast.MaxClearance-1;
            float high=edge.Maximum.X+shift-hullMin.X+IceForecast.MaxClearance+1;
            Vector2 target=new(berth.X-low<high-berth.X?low:high,berth.Y);
            return Math.Abs(target.X-berth.X)<=(hullMax.X-hullMin.X)*.5f &&
                (!previous.HasValue || Vector2.DistanceSquared(target,previous.Value.Goal)>1) &&
                ProveExit(new(target,state.Position,0),id,collision,out result,forCrew:true);
        }
        bool TryCrossingExit(int id,float collision,bool reverse,out IceTrafficDecision result)
        {
            result=default;
            if(!travelling || Math.Abs(forward.X)<.5f || !float.IsFinite(collision))return false;
            int n=Array.FindIndex(ice,b=>b.Id==id);
            if(n<0 || forecast[n].Stationary)return false;
            int tick=Math.Clamp((int)(collision/Step),0,IcePassageSearch.ForecastSteps);
            var displacement=forecast[n].At(tick)-ice[n].Position;
            if(Math.Abs(displacement.Y)<=Math.Abs(displacement.X))return false;
            const float gap=IceForecast.MaxClearance+1;
            int dir=Math.Sign(forward.X)*(reverse?-1:1);
            float x=displacement.X+(dir>0?forecast[n].Maximum.X-hullMin.X+gap:forecast[n].Minimum.X-hullMax.X-gap);
            if((x-state.Position.X)*dir<=0)return false;
            // While the hull still has way, clear the crossing at constant depth.
            if(!reverse)return ProveExit(new(new(x,state.Position.Y),state.Position,0),id,collision,out result);
            // Too late to pass ahead. Clear the overhang first, then move with
            // the crossing beyond the swept band at the new horizontal station.
            var turn=new Vector2(x,state.Position.Y);
            var vertical=Vector2.UnitY*Math.Sign(displacement.Y);
            float distance=GroupRetreatDistance(ice,forecast,hull,turn,-vertical,0);
            return ProveExit(new(turn+vertical*distance,state.Position,dir),id,collision,out result);
        }
        // A shelf can pin the bow while the opposite end is in the path of a
        // rising or falling floe. If neither a retreat along the route nor a
        // lateral exit fits, clear the shelf while moving with the crossing.
        // The hull quarter points only seed the two alternatives. Each must
        // prove the complete feedback manoeuvre and stay against the live scene.
        bool TryDiagonalExit(int id,float collision,out IceTrafficDecision result)
        {
            result=default;
            int n=Array.FindIndex(ice,b=>b.Id==id);
            if(n<0 || forecast[n].Stationary || !float.IsFinite(collision))return false;
            var delta=forecast[n].At(Math.Clamp((int)(collision/Step),1,forecast[n].Steps))-ice[n].Position;
            if(Math.Abs(delta.Y)<=Math.Abs(delta.X))return false;
            int alongY=Math.Sign(delta.Y);
            var vertical=Vector2.UnitY*alongY;
            float distance=GroupRetreatDistance(ice,forecast,hull,state.Position,-vertical,0);
            if(!float.IsFinite(distance) || distance<=1)return false;
            var end=state.Position+vertical*distance;
            float width=hullMax.X-hullMin.X;
            var slide=Vector2.UnitX*(width*.25f)*(state.Position.X<ice[n].Position.X?1:-1);
            return ProveExit(new(end+slide,state.Position,0,alongY),id,collision,out result) ||
                ProveExit(new(end-slide,state.Position,0,alongY),id,collision,out result);
        }
        bool TryRetreat(ref Vector2 retreat)
        {
            if(Test(Vector2.Zero,retreat,out _,out _,required:true))return true;
            // A fixed retreat can overshoot a shallow pocket or leave a
            // long bow in the crossing. Place the bow beyond the far
            // face at predicted contact, then prove the whole hold.
            int index=Array.FindIndex(ice,b=>b.Id==mandatoryBlocker);
            if(index<0)return false;
            int tick=Math.Clamp((int)(mandatoryHoldCollision/Step),0,IcePassageSearch.ForecastSteps);
            var blocker=ice[index];
            var shift=forecast[index].At(tick)-blocker.Position-state.Position;
            float face=float.PositiveInfinity,bow=float.NegativeInfinity;
            foreach(var edge in blocker.Edges)
                face=Math.Min(face,Math.Min(Vector2.Dot(edge.A+shift,forward),Vector2.Dot(edge.B+shift,forward)));
            foreach(var vertex in hull)bow=Math.Max(bow,Vector2.Dot(vertex,forward));
            float clearance=bow-face+IceForecast.MaxClearance;
            float distance=clearance+1;
            bool Fits(Vector2 target)=>GeometrySweep.Finite(target) &&
                Test(Vector2.Zero,target,out var finish,out _,required:true) && Vector2.DistanceSquared(finish,target)<1;
            var fit=state.Position-forward*distance;
            if(!(distance>0) || !GeometrySweep.Finite(fit))return false;
            if(Vector2.DistanceSquared(fit,retreat)>.01f && Fits(fit)){retreat=fit;return true;}
            if(ice.Length<2)return false;
            float beyond=GroupRetreatDistance(ice,forecast,hull,state.Position,forward,clearance);
            if(!float.IsFinite(beyond) || beyond<=0 || Math.Abs(beyond-distance)<.01f)return false;
            fit=state.Position-forward*beyond;
            if(Vector2.DistanceSquared(fit,retreat)<=.01f || !Fits(fit))return false;
            retreat=fit;return true;
        }
        // The bounded, near-field command-and-stop proof is mandatory. Optional
        // corridor comparison may run out of time; it may never waive this proof.
        bool direct=Test(planned,null,out var directFinish,out int hitPlanned,required:true);
        float plannedCollision=lastCollision,plannedStop=lastStop;
        bool tracking=followingLocalLeg && travelling && localLeg.LengthSquared()>=1 &&
            !anchor.HasValue && selectedPassage==null && waitRemaining<0 && planned!=brake;
        Vector2 leg=tracking?Vector2.Normalize(localLeg):forward;
        // Measure the change in speed toward the active leg, not the
        // projection of the final stop onto a distant, blocked bearing.
        // The hull can be moving away while braking for a tight turn.
        bool ProvesProgress(Vector2 command,Vector2 axis,out int hitBody,bool shortClear=false)
        {
            int prior=pulseSteps;
            pulseSteps=4;
            hitBody=0;
            bool clear=shortClear || Test(command,null,out _,out hitBody);
            pulseSteps=12;
            clear=clear && Test(command,null,out _,out hitBody);
            pulseSteps=prior;
            float initial=Vector2.Dot(state.Velocity,axis);
            return clear && Vector2.Dot(pulseVelocity,axis)>Math.Min(initial,0)+.15f;
        }
        // A late ceiling/floor conflict on final approach need not reverse
        // the engine. Ease only the ballast demand toward the brake and
        // recheck the complete pulse and stopping tail against every body.
        if(!direct && lateTerrain && hitPlanned==0 && wallId==0 && !preferProgress && !defending &&
            !landingVerified && dockingClearance==null && stagingAlternative==null && berthClearance==null &&
            approachAnchor is {} goal && planned.X*brake.X<0 && planned.Y!=brake.Y &&
            planned==PositionKeeper.Command(model,state,goal,approach:true,current:current))
        {
            var eased=new Vector2(planned.X,(planned.Y+brake.Y)*.5f);
            if(Test(eased,null,out var finish,out _))
            {
                direct=true;planned=eased;directFinish=finish;
                plannedCollision=lastCollision;plannedStop=lastStop;
            }
        }
        // A held pulse followed by a full stop can require different clearance
        // from the live feedback controller. Offer alternate docking commands to
        // this same swept terrain and moving-ice validator before publishing a hold.
        if(!direct&&hitPlanned==0&&stagingAlternative!=null)
        {
            for(int i=0;i<2;i++)
            {
                if(Stopwatch.GetTimestamp()>=deadline){exhausted=true;break;}
                if(stagingAlternative(i,deadline) is not {} alternate)continue;
                if(!Test(alternate,null,out var finish,out _))continue;
                direct=true;planned=alternate;directFinish=finish;
                plannedCollision=lastCollision;plannedStop=lastStop;
                break;
            }
        }
        Vector2 full=RouteFollower.Command(model,state,route,current:current);
        // A stop can be safe for one pulse but unsafe over the whole crossing.
        // Once retreat starts, keep its braking feedback past the initial speed
        // threshold. A new heading, live obstruction or safe departure supersedes it.
        bool stalled=!direct||Vector2.Dot(directFinish-state.Position,forward)<.5f;
        var shelter=attending && escapingBerth==crewBerth ? refugePath:null;
        if(refugePath is {} exit)
        {
            refugePath=null;
            if(!escapingBerth.HasValue && travelling)
            {
                if(Vector2.DistanceSquared(exit.Goal,state.Position)>1)
                {
                    if((stalled || !Test(full,null,out _,out _,routeIntent:true,required:true)) &&
                        ProveExit(exit,wallId,float.PositiveInfinity,out var follow))return Verified(follow);
                }
                // Do not repeatedly turn back into the same approaching floe
                // just because a single short pulse fits from the refuge. A
                // fast hull can reach the shelf before it reaches the ice.
                else if(exit.AlongY*forward.Y<0 && ice.Any(b=>b.Id==wallId && exit.AlongY*b.Velocity.Y>0) &&
                    !Test(full,null,out _,out var blockingExit,routeIntent:true,required:true) &&
                    (blockingExit==0 || blockingExit==wallId) &&
                    ProveExit(exit,wallId,lastCollision,out var wait))
                    return Verified(wait with{Mode=IceTrafficMode.Yield,UnsafeHold=false});
            }
        }
        bool retreating=travelling && priorAnchor.HasValue && Vector2.Dot(previousRetreat,forward)>.95f &&
            state.Velocity.LengthSquared()>.0004f;
        // A brief forward pulse can now stop just before the crossing.
        // Confirm that following the route actually clears it before giving up
        // a still-moving retreat. The normal departure test resumes at rest.
        if(retreating && !stalled)
        {
            if(Test(full,null,out _,out _,routeIntent:true,required:true))anchor=priorAnchor=null;
            else stalled=true;
        }
        // Only after the independent pulse and full braking proof: project the
        // actual crew stop, not the position to which the hull just drifted.
        // A moving body reaching that stop later still triggers an escape.
        // Crossing the normal 0.5 m/s hold threshold during an escape
        // does not free the crew berth. Revalidate the same return path
        // until clear, without moving the escape target with the boat.
        bool leavingBerth=attending && escapingBerth==crewBerth && (shelter.HasValue || selectedPassage is {Escape:true});
        if(escapingBerth.HasValue && !leavingBerth && selectedPassage is {Escape:true})selectedPassage=null;
        escapingBerth=null;
        bool crewHold=(direct||leavingBerth) && attending;
        mandatoryUnsafeHold=ice.Length>0 && stalled && (state.Velocity.LengthSquared()<.25f||retreating||leavingBerth) &&
            !Test(planned,crewHold?crewBerth:state.Position,out _,out mandatoryBlocker,required:true,crewHold:crewHold)&&mandatoryBlocker!=0;
        // A correction can accelerate once the path is clear. A slow return
        // alone may pass astern of ice still crossing the faster approach.
        if(leavingBerth && !mandatoryUnsafeHold && ice.Length>0)
            mandatoryUnsafeHold=!Test(planned,crewBerth,out _,out mandatoryBlocker,required:true,crewHold:true,berthApproach:true) &&
                mandatoryBlocker!=0;
        if(mandatoryUnsafeHold)mandatoryHoldCollision=lastCollision;
        if(leavingBerth && selectedPassage is {} crewEscape)
        {
            if(mandatoryUnsafeHold && mandatoryBlocker==wallId)
            {
                var correction=IcePassageSearch.Command(crewEscape,model,state,ref passagePoint);
                if(Test(correction,null,out _,out _,escape:crewEscape,required:true) &&
                    Test(correction,null,out _,out _,required:true))
                {
                    // Reaching an escape point only proves arrival. The next
                    // floe may already be crossing that temporary station.
                    var target=crewEscape.Points[^1];
                    if(Vector2.DistanceSquared(target,state.Position)<=1 &&
                        !Test(default,target,out _,out _,required:true) &&
                        TrySideRefuge(crewBerth!.Value,mandatoryBlocker,mandatoryHoldCollision,null,out var sideExit))
                        return Verified(sideExit);
                    escapingBerth=crewBerth;
                    return Verified(new(IceTrafficMode.Bypass,correction,wallId,true,false,
                        CollisionSeconds:mandatoryHoldCollision,UnsafeHold:true));
                }
            }
            selectedPassage=null;passagePoint=0;
        }
        if(retreating && stalled && priorAnchor is {} refuge)
        {
            if(Test(Vector2.Zero,refuge,out _,out _,required:true))
            {
                retreatHeading=previousRetreat;
                return Verified(new(IceTrafficMode.Yield,PositionKeeper.Command(model,state,refuge,true,current:current),
                    mandatoryUnsafeHold?mandatoryBlocker:wallId,mandatoryUnsafeHold,false));
            }
            anchor=priorAnchor=null;
        }
        if(mandatoryUnsafeHold)
        {
            float collision=mandatoryHoldCollision;int holdHit=mandatoryBlocker;
            if(wallId!=holdHit)Reset();
            wallId=holdHit;anchor=null;waitRemaining=-1;
            selectedPassage=null;passagePoint=0;provedBlocked=false;
            // The sixty-second stationary forecast is a contingency while
            // moving. Crossing the hold-speed threshold must not discard a
            // live, safe turn. A real hold or imminent contact still wins.
            if(tracking && !retreating && direct && collision>3 && !UrgentBrakeConflict(collision) &&
                ProvesProgress(planned,leg,out _,true))
                return Verified(new(IceTrafficMode.Caution,planned,holdHit,false,false,CollisionSeconds:collision,UnsafeHold:true));
            // If the route pulse can actually depart safely, prefer it over a
            // gratuitous vertical release. It is still not a whole passage.
            if(preferProgress&&!defending&&forward!=Vector2.Zero&&
                Test(full,null,out var departure,out _,required:true)&&Vector2.Dot(departure-state.Position,forward)>.5f &&
                // A short pulse can appear to fit only because we are already
                // reversing. Confirm the continuing leg before abandoning it.
                (!retreating || Test(full,null,out _,out _,routeIntent:true,required:true)))
                // The chunk threatens the abandoned waiting point, not this
                // verified departure. Keep its danger diagnostic separate from
                // a route obstruction; no protocol may shoot on this alone.
                return Verified(new(IceTrafficMode.Caution,full,holdHit,false,false,CollisionSeconds:collision,UnsafeHold:true));
            var blocking=ice.First(body=>body.Id==holdHit);
            // If the floe clips an end of the hull, a nearby position at
            // crew depth may be safer than diving between opposite crossings.
            // Keep the original berth and test the full stay and braking tail.
            if(attending && crewBerth is {} berth)
            {
                if(shelter is {} priorSite && ProveExit(priorSite,holdHit,collision,out var keep,forCrew:true))
                    return Verified(keep);
                if(TrySideRefuge(berth,holdHit,collision,shelter,out var avoid))return Verified(avoid);
                // A second crossing can block the eventual stay before the
                // original one has moved clear. Wait only on a fresh stop proof.
                if(collision>3 && shelter is {} site && Vector2.DistanceSquared(site.Goal,state.Position)<1)
                {
                    var hold=PositionKeeper.Command(model,state,site.Goal,true,current:current);
                    if(Test(hold,null,out _,out _,required:true))
                    {
                        refugePath=site;escapingBerth=berth;
                        return Verified(new(IceTrafficMode.Bypass,hold,holdHit,true,false,CollisionSeconds:collision,UnsafeHold:true));
                    }
                }
            }
            int releaseSide=blocking.Velocity.Y>0?-1:1;
            foreach(int direction in new[]{releaseSide,-releaseSide})
            {
                var escape=new IcePassageSearch.Choice(direction,0,new[]{state.Position+new Vector2(0,direction*15)},0,Escape:true);
                int point=0;var command=IcePassageSearch.Command(escape,model,state,ref point);
                if(Test(command,null,out _,out _,escape:escape,required:true) &&
                    (!attending || Test(command,null,out _,out _,required:true)))
                {
                    selectedPassage=escape;
                    if(attending)escapingBerth=crewBerth;
                    return Verified(new(IceTrafficMode.Bypass,command,holdHit,true,false,CollisionSeconds:collision,UnsafeHold:true));
                }
            }
            // Failed releases do not prove that every passage is closed.
            // Preserve the exact current blocker even if the optional budget
            // was already exhausted; clearance uses this evidence separately.
            if(Stopwatch.GetTimestamp()>deadline)
                return Verified(new(collision<=.75f?IceTrafficMode.Emergency:IceTrafficMode.Caution,brake,holdHit,true,false,
                    true,collision<=.75f,collision,UnsafeHold:true));
        }
        // A sinking boat cannot pass a stop-in-water test. After the mandatory
        // pulse and emergency checks, a verified descent to load-bearing terrain
        // is the current intent, not seven seconds of thrust along the old route.
        if(landingVerified && !exhausted && !direct && hitPlanned==0 &&
            !mandatoryUnsafeHold && verifiedBlockers.Count==0 && state.Velocity.Y<-.15f &&
            model.CannotArrestDescent(state.Velocity.Y) && planned.Y==100)
        {
            // A previous conflict can still have the same object ID. Only
            // fresh collisions can veto the newly verified descent.
            if(wallId!=0)Reset();
            return Verified(new(IceTrafficMode.Clear,planned,0,false,false));
        }
        bool shortPulseClear=direct;
        int routeHit=0;
        // The docking controller has already verified the continuous approach with
        // actual port geometry. Full route thrust beyond the port is not its intent.
        bool routeClear=dockingClearance!=null || route.LengthSquared()<.01f || Test(full,null,out _,out routeHit,true);
        float routeCollision=lastCollision;
        // Renewing short pulses can consume all the room for a bypass. Once a moving
        // ship's stopping time overlaps a confirmed route conflict, check a sustained
        // manoeuvre and its full braking tail before committing to further progress.
        // A release can slow us enough to fit a one-second pulse at the
        // floe again. Require the same sustained proof before reversing
        // that release, even below the normal stopping-speed threshold.
        bool continuingEscape=travelling && selectedPassage is {Escape:true} && previousCrossing.Motion==CrossingMotion.Escape &&
            previousCrossing.Scope==scope && Vector2.Dot(previousCrossing.Bearing,forward)>.8f;
        bool leavingEscape=direct && continuingEscape && previousCrossing.Wall==routeHit;
        if(preferProgress&&!defending&&routeHit!=0&&
            (leavingEscape || state.Velocity.LengthSquared()>=.25f && routeCollision<=plannedStop+Step))
        {
            pulseSteps=12;
            direct=Test(planned,null,out directFinish,out hitPlanned,required:true);
            plannedCollision=lastCollision;
        }
        // Never displace a necessary evasion with a filtered detour. The
        // original action gets the mandatory test first. If live ice, terrain
        // or the optional budget rejects the alternative, keep that action.
        if(direct && hitPlanned==0 && routeHit==0 && !mandatoryUnsafeHold && !exhausted &&
            preferProgress && !defending && detourCandidate is {} smoother &&
            Test(smoother,null,out var detourFinish,out _))
        {
            planned=smoother;directFinish=detourFinish;
        }
        int hit=hitPlanned;
        if(hit==0)hit=routeHit;
        if(direct&&routeClear&&!exhausted&&!mandatoryUnsafeHold)
        {
            clearAge+=Math.Clamp(elapsed,0,.5f);
            if(wallId==0||clearAge>=1.5f){Reset();return Verified(new(IceTrafficMode.Clear,planned,0,false,false));}
            // Remember a recent crossing for re-entry, but do not steer on
            // that memory. Both the local pulse and the longer course have
            // just passed their sweeps. The active leg owns the turn.
            if(tracking && verifiedBlockers.Count==0)
                return Verified(new(IceTrafficMode.Caution,planned,wallId,false,false));
        }
        else clearAge=0;
        // The long intention can intersect later while a current forward command
        // and its complete stopping tail remain safe. Prefer that proven motion
        // before any old short waypoint can brake the ship to its endpoint.
        Vector2 advancing=planned;var advanceFinish=directFinish;bool advanceSafe=direct;
        bool canContinue=preferProgress && !defending && !mandatoryUnsafeHold && !exhausted &&
            Math.Abs(forward.X)>=Math.Abs(forward.Y) && state.Velocity.X*forward.X>.5f &&
            plannedCollision>3 && routeCollision>3;
        bool Continues(Vector2 command,out Vector2 finish)
        {
            if(!Test(command,null,out finish,out _))return false;
            var delta=finish-state.Position;
            return Vector2.Dot(delta,forward)>1 && Math.Abs(delta.X)<Math.Abs(route.X);
        }
        bool UrgentBrakeConflict(float collision)
        {
            var stopping=state;float seconds=0;
            for(int step=0;step<32&&stopping.Velocity.LengthSquared()>.04f;step++)
            {
                var flow=currentAt?.Invoke(stopping.Position)??default;
                stopping=PhysicsPredictor.Step(model,stopping,PhysicsPredictor.BrakeCommand(model,stopping,flow),Step,flow);
                seconds+=Step;
            }
            return collision<=seconds+.75f;
        }
        bool ContinuesFor(Vector2 command,int steps)
        {
            int prior=pulseSteps;
            pulseSteps=steps;
            bool clear=Continues(command,out _);
            pulseSteps=prior;
            return clear;
        }
        bool TryPassage(IcePassageSearch.Choice chosen,out Vector2 command)
        {
            int point=passagePoint;
            command=IcePassageSearch.Command(chosen,model,state,ref point);
            // A safe vertical stop only helps if we can resume, or if staying
            // here is itself dangerous. Always retest against the live scene.
            bool useful=!preferProgress || !chosen.Escape || defending || Test(command,null,out _,out _,escape:chosen,reconnect:true);
            bool emergencyEscape=chosen.Escape&&!useful&&!exhausted &&
                !Test(Vector2.Zero,state.Position,out _,out _,required:true);
            if(!(useful||emergencyEscape) || !Test(command,null,out _,out _,escape:chosen.Escape?chosen:null))return false;
            anchor=null;waitRemaining=-1;side=chosen.Side;provedBlocked=false;passagePoint=point;
            return true;
        }
        // A rising or sinking floe can catch a vertically moving hull just
        // beyond the brake forecast. Both pulse lengths must independently
        // clear the whole scene through braking, including the leading floe.
        bool MatchVerticalDrift(int blocker,float collision,out Vector2 release)
        {
            release=brake;
            if(exhausted || mandatoryUnsafeHold || blocker==0 || !float.IsFinite(collision) || collision<=3 ||
                defending || landingVerified || dockingClearance!=null || stagingAlternative!=null ||
                berthClearance!=null || creatures is {Length:>0} || !preferProgress && !approachAnchor.HasValue ||
                Math.Abs(state.Velocity.Y)<.5f || Math.Abs(state.Velocity.X)>=Math.Abs(state.Velocity.Y) ||
                UrgentBrakeConflict(collision))return false;
            int index=0;
            while(index<ice.Length && ice[index].Id!=blocker)index++;
            if(index==ice.Length)return false;
            float y=ice[index].Position.Y;
            float speed=(forecast[index].At(12).Y-y)/(12*Step);
            if(!float.IsFinite(speed) || Math.Abs(speed)<.15f || speed*(state.Position.Y-y)<=0 ||
                speed*state.Velocity.Y<=0)return false;
            float acceleration=(speed-state.Velocity.Y)/Math.Max(2,RouteFollower.BallastResponse(model))
                +model.DragY*state.Velocity.Y*Math.Abs(state.Velocity.Y)-current.Y;
            release=new(brake.X,PhysicsPredictor.VerticalCommand(model,acceleration));
            int prior=pulseSteps;
            pulseSteps=4;
            bool clear=Test(release,null,out _,out _);
            pulseSteps=12;
            clear=clear&&Test(release,null,out _,out _);
            pulseSteps=prior;
            return clear;
        }
        Vector2 ConfirmAcceleration(Vector2 command,bool stopVerified=false)
        {
            // Only the first acceleration after a brake on this same crossing.
            // Keep the chosen ballast demand. Prove a coast with both pulse
            // lengths and full stops; a second acceleration needs no delay.
            if(previousBrake==0 || previousBrake!=wallId || !travelling || !canContinue || exhausted ||
                command.X*forward.X<=0 || selectedPassage!=null || waitRemaining>=0 ||
                !verifiedBlockers.TryGetValue(wallId,out var collision) || collision<=3 ||
                // A proven stop excludes a conflict on the distant route
                // alone from making this local release urgent.
                UrgentBrakeConflict(stopVerified?plannedCollision:collision))
                return command;
            var coast=new Vector2(0,command.Y);
            return ContinuesFor(coast,4) && ContinuesFor(coast,12)?coast:command;
        }
        // A verified local turn outranks a faster pulse straight at the
        // obstacle. If climbing or diving would cut the corner, damp depth
        // first, then consider crossing alongside the moving edge. Preserve
        // the chosen correction only within the same passage and on fresh
        // proof of useful motion through both complete stopping forecasts.
        bool TryFollowTurn()
        {
            if(!tracking || exhausted || mandatoryUnsafeHold || routeHit==0 ||
                routeCollision<=3 || plannedCollision<=3)return false;
            bool lateral=Math.Abs(leg.X)>=.5f;
            bool TryCoast()
            {
                if(!shortPulseClear || pulseSteps!=12 || !canContinue || exhausted)return false;
                var coast=new Vector2(0,planned.Y);
                if(!ContinuesFor(coast,4) || !ContinuesFor(coast,12) ||
                    Vector2.Dot(pulseVelocity,leg)<=.15f)return false;
                hit=routeHit;
                advancing=coast;
                advanceSafe=true;
                return true;
            }
            if(!direct && hitPlanned!=routeHit && !lateral)
            {
                // Braking into a vertical turn can leave the stern over a
                // second floe. Keep the requested turn without reversing
                // both drives if momentum alone clears the stern and we
                // can still stop before the forward crossing.
                return hitPlanned!=0 && planned.X*forward.X<0 && planned.Y*leg.Y>0 && TryCoast();
            }
            bool same=previousCrossing.Wall==routeHit && previousCrossing.Scope==scope &&
                Vector2.Dot(previousCrossing.Bearing,forward)>.8f;
            int trailing=0;
            bool TryMotion(CrossingMotion motion,int following=0)
            {
                if(exhausted)return false;
                Vector2 axis=leg,command=planned;
                float? partialMatch=null;
                if(motion==CrossingMotion.Course)
                {
                    if(!direct || !shortPulseClear)return false;
                }
                else if(motion==CrossingMotion.ArrestDepth)
                {
                    if(!lateral || planned.Y==brake.Y)return false;
                    command=new(planned.X,brake.Y);
                }
                else
                {
                    int n=0;
                    int reference=following!=0 ? following : routeHit;
                    while(n<ice.Length && ice[n].Id!=reference)n++;
                    if(n==ice.Length)return false;
                    var body=ice[n];
                    var projected=forecast[n].At(12);
                    // The rear crossing can threaten the stop even when the
                    // longer route first meets a different floe ahead. Carry
                    // the depth correction only until the stern clears it.
                    if(following!=0 && (!lateral || planned.X*leg.X<=0 ||
                        (state.Position.X-projected.X)*leg.X<=0 ||
                        leg.X>0 && state.Position.X+hullMin.X>forecast[n].Maximum.X+IceForecast.MaxClearance ||
                        leg.X<0 && state.Position.X+hullMax.X<forecast[n].Minimum.X-IceForecast.MaxClearance))
                        return false;
                    float speed=(projected.Y-body.Position.Y)/(12*Step);
                    if(!float.IsFinite(speed) || Math.Abs(speed)<.15f || speed*(state.Position.Y-body.Position.Y)<=0)return false;
                    // During the crossing a vertical next vertex can briefly
                    // hide the exit. Keep the same side only if it still leads
                    // away from the floe and the new route does not oppose it.
                    if(!lateral)
                    {
                        if(!same || Math.Abs(previousCrossing.Axis.X)<.5f ||
                            previousCrossing.Axis.X*(state.Position.X-projected.X)<=0 ||
                            previousCrossing.Axis.X*leg.X<0)return false;
                        axis=new(Math.Sign(previousCrossing.Axis.X),0);
                        command.X=RouteFollower.Command(model,state,axis*(hullMax.X-hullMin.X),current:current).X;
                    }
                    float vy=state.Velocity.Y;
                    float correction=(speed-vy)/RouteFollower.BallastResponse(model);
                    float steady=model.DragY*vy*Math.Abs(vy)-current.Y;
                    command.Y=PhysicsPredictor.VerticalCommand(model,correction+steady);
                    if(vy*speed>0 && Math.Abs(vy)>Math.Abs(speed))
                        partialMatch=PhysicsPredictor.VerticalCommand(model,correction*.5f+steady);
                }
                if(!ProvesProgress(command,axis,out var obstacle,motion==CrossingMotion.Course))
                {
                    if(lateral && obstacle!=0 && obstacle!=routeHit && lastCollision>3)trailing=obstacle;
                    // Matching a following floe too early can let it catch the hull
                    // during braking. Try one midpoint toward the current vertical
                    // speed before reversing thrust. Both stops must still clear.
                    if(partialMatch is not {} y || y==command.Y || exhausted ||
                        obstacle!=(following!=0?following:routeHit) || lastCollision<=12*Step)return false;
                    command.Y=y;
                    if(!ProvesProgress(command,axis,out _))return false;
                }
                advancing=command;advanceSafe=true;
                if(following!=0)hit=routeHit;
                crossing=new(routeHit,scope,forward,axis,motion,following);
                return true;
            }
            var retained=same && Vector2.Dot(leg,previousCrossing.Axis)>.5f
                ?previousCrossing.Motion:CrossingMotion.Course;
            if(!direct && hitPlanned!=routeHit)
                return hitPlanned!=0 && TryMotion(CrossingMotion.FollowFloe,hitPlanned);
            if(retained==CrossingMotion.FollowFloe && previousCrossing.Following!=0 &&
                TryMotion(retained,previousCrossing.Following))return true;
            if(TryMotion(retained) ||
                retained!=CrossingMotion.Course && TryMotion(CrossingMotion.Course) ||
                retained!=CrossingMotion.ArrestDepth && TryMotion(CrossingMotion.ArrestDepth) ||
                retained!=CrossingMotion.FollowFloe && TryMotion(CrossingMotion.FollowFloe) ||
                trailing!=0 && TryMotion(CrossingMotion.FollowFloe,trailing))return true;
            // A long burst can run out of stopping room at the next floe.
            // Keep the intended depth on momentum before reversing thrust.
            return !direct && lateral && planned.X*leg.X>0 && leg.X*forward.X>0 && TryCoast();
        }
        bool followingTurn=TryFollowTurn();
        // A local turn may brake horizontal drift or correct depth while the
        // distant goal still lies on the other side of a moving obstruction.
        // A longer projection onto that blocked heading is not a better turn.
        // Outside a tracked leg distinguish a horizontal turn from pure braking.
        bool followingCourse=followingLocalLeg && Vector2.Dot(state.Velocity,forward)>.5f &&
            plannedCollision>3 && routeCollision>3;
        bool localTurn=travelling && routeHit!=0 &&
            (followingCourse || canContinue && planned!=brake && planned.X*forward.X<0 && full.X*forward.X>0);
        // A distant course can hit terrain while a verified local leg
        // progresses around it. An old ice contact must not replace the
        // local correction just to gain another metre on that course.
        bool localAdvance=direct && !mandatoryUnsafeHold && selectedPassage==null &&
            (localTurn || (routeClear || tracking) && verifiedBlockers.Count==0) &&
            Vector2.Dot(directFinish-state.Position,forward)>.5f;
        if(preferProgress&&!defending&&!exhausted && !followingTurn && !localAdvance && route.LengthSquared()>1 && Vector2.DistanceSquared(full,planned)>1 &&
            Test(full,null,out var fasterFinish,out _))
        {
            if(!advanceSafe || Vector2.Dot(fasterFinish-state.Position,forward)>Vector2.Dot(advanceFinish-state.Position,forward)+.5f)
            {advancing=full;advanceFinish=fasterFinish;advanceSafe=true;}
        }
        if(hit!=0&&wallId!=hit){wallId=hit;anchor=null;side=0;sideAge=0;provedBlocked=false;waitRemaining=-1;passage.Reset();selectedPassage=lastWaitChoice=null;passagePoint=0;}
        int brakeHit=0;
        bool brakeClear=!advanceSafe && state.Velocity.LengthSquared()>=.25f && hitPlanned!=0 &&
            Test(brake,null,out _,out brakeHit,brakingOnly:true,required:true);
        if(!brakeClear && brakeHit!=0)
        {
            float brakeCollisionTime=lastCollision;
            if(hitPlanned==brakeHit && plannedCollision>.75f &&
                MatchVerticalDrift(brakeHit,brakeCollisionTime,out var matched))
            {
                // Crossing the brake threshold must not alternate two safe
                // commands. Keep the verified drift as fallback if the prior
                // escape is newly blocked or the optional budget runs out.
                if(continuingEscape && previousCrossing.Wall==brakeHit && selectedPassage is {Escape:true} escape &&
                    Vector2.DistanceSquared(escape.Points[^1],state.Position)>=4 &&
                    TryPassage(escape,out var retained))
                    return Verified(new(IceTrafficMode.Bypass,retained,brakeHit,true,false,
                        CollisionSeconds:Math.Min(plannedCollision,brakeCollisionTime)));
                if(selectedPassage is {Escape:true})
                {selectedPassage=null;passagePoint=0;passage.Reset();}
                anchor=null;waitRemaining=-1;
                return Verified(new(IceTrafficMode.Bypass,matched,brakeHit,true,false,
                    CollisionSeconds:Math.Min(plannedCollision,brakeCollisionTime)));
            }
            // A moving body can cross BOTH stopping paths (brake now or
            // after one second), yet pass astern of a continuing ship. Here
            // the seven-second route is already clear. Independently prove
            // the three-second release and its full stop before using it.
            if(canContinue && !exhausted && routeClear && pulseSteps==4 && planned!=brake &&
                full.X*forward.X>0 && selectedPassage==null && !landingVerified &&
                dockingClearance==null && stagingAlternative==null && berthClearance==null && !approachAnchor.HasValue &&
                brakeCollisionTime>3 && !UrgentBrakeConflict(brakeCollisionTime) && ContinuesFor(full,12))
            {
                // A failed stopping path can be a ballast conflict. Preserve
                // deceleration already requested and underway if changing
                // just the ballast clears both stopping forecasts. Otherwise
                // use the proven sustained departure without delay.
                var verticalRelease=new Vector2(planned.X,full.Y);
                bool keepBraking=hitPlanned==brakeHit && planned.X*forward.X<0 && state.EngineFraction*forward.X<0 &&
                    !UrgentBrakeConflict(plannedCollision) && ContinuesFor(verticalRelease,4) && ContinuesFor(verticalRelease,12);
                anchor=null;waitRemaining=-1;
                return Verified(new(IceTrafficMode.Bypass,keepBraking?verticalRelease:full,brakeHit,false,false,
                    CollisionSeconds:brakeCollisionTime,UnsafeHold:true));
            }
            // Stopping beneath a shelf can put the hull directly in a crossing.
            // First try to clear it at this depth while momentum still permits.
            if(!routeClear && state.Velocity.X*forward.X>0 &&
                TryCrossingExit(brakeHit,brakeCollisionTime,false,out var clearAhead))
                return Verified(clearAhead);
            // Check both vertical releases against all bodies and terrain.
            var blocking=ice.First(body=>body.Id==brakeHit);
            float dy=state.Position.Y-blocking.Position.Y;
            int first=dy!=0?Math.Sign(dy):blocking.Velocity.Y>0?-1:1;
            for(int attempt=0;attempt<2;attempt++)
            {
                var release=new Vector2(brake.X,(attempt==0?first:-first)*100);
                if(Test(release,null,out var releaseFinish,out _,required:true))
                {
                    // This release has already been proved with full reverse.
                    // For a distant conflict, keep the same vertical escape
                    // with forward thrust or coast if the entire sweep fits.
                    if(canContinue && !exhausted && brakeCollisionTime>3)
                    {
                        var ahead=new Vector2(full.X,release.Y);
                        var coast=new Vector2(0,release.Y);
                        if(full.X*forward.X>0 && Continues(ahead,out _))
                        {
                            // During a sustained vertical release, a power spike may
                            // permit three seconds of acceleration but not one. Keep
                            // the freshly proven braking release if it still advances.
                            bool brakingRelease=travelling && pulseSteps==12 && previousRelease==brakeHit &&
                                releaseCommand.Y*release.Y>0 && releaseCommand.X*forward.X<=0 && state.EngineFraction*forward.X<0 &&
                                selectedPassage==null && waitRemaining<0 && Vector2.Dot(releaseFinish-state.Position,forward)>1 &&
                                !UrgentBrakeConflict(Math.Min(brakeCollisionTime,Math.Min(routeCollision,plannedCollision)));
                            if(!brakingRelease || ContinuesFor(ahead,4) || exhausted)
                                release=brakeHit==wallId?ConfirmAcceleration(ahead):ahead;
                        }
                        else if(!exhausted && Continues(coast,out _))release=coast;
                    }
                    anchor=null;waitRemaining=-1;
                    return Verified(new(IceTrafficMode.Bypass,release,brakeHit,true,false,exhausted));
                }
            }
        }
        if(exhausted)
            return Verified(new(!advanceSafe&&plannedCollision<=.75f?IceTrafficMode.Emergency:IceTrafficMode.Caution,
                advanceSafe?advancing:brake,wallId,hit!=0,false,true,!advanceSafe&&plannedCollision<=.75f,plannedCollision));
        if(wallId==0)
            return Verified(new(IceTrafficMode.Caution,direct?planned:brake,0,false,false,exhausted));
        if(selectedPassage is {} prior && (Vector2.Dot(prior.Points[^1]-state.Position,forward)<-5 && !prior.Escape ||
            Vector2.DistanceSquared(prior.Points[^1],state.Position)<4))
        {selectedPassage=null;passagePoint=0;passage.Reset();}
        // Comparison is cooperative and uses the remaining original time budget.
        // Its scores may span ticks; they NEVER replace the current stopping test.
        long comparisonDeadline=deadline==long.MaxValue?deadline:deadline-Stopwatch.Frequency/1000;
        if(!exhausted&&Stopwatch.GetTimestamp()<comparisonDeadline)
        {
            passage.Prepare(snapshot,hull,terrain,ice,forecast,creatures??Array.Empty<CreatureThreat>(),route,wallId,elapsed);
            // Spread all candidates across successive planning frames. The
            // original wall-clock deadline is still a hard stop for this slice.
            passage.Advance(comparisonDeadline,passage.StepsPerSlice(elapsed));
            comparisonCurrent=true;
        }
        if(followingTurn)
            return Verified(new(IceTrafficMode.Caution,advancing,wallId,true,false,CollisionSeconds:routeCollision));
        // Do not divert a safely advancing boat merely because a vertical escape
        // happened to finish first. Escapes replace waiting/blocked motion.
        if(advanceSafe&&!exhausted&&(preferProgress|| (selectedPassage==null||selectedPassage.Escape)&&routeCollision>3)&&
            (!defending||passage.Best is not {Escape:true})&&
            Vector2.Dot(advanceFinish-state.Position,forward)>.5f)
        {
            // Starting from a verified wait, a one-step change in available
            // thrust can tip the projected advance across the half-metre
            // threshold. Only delay a short pulse while the *same* crossing
            // remains blocked and this exact hold is freshly proven safe.
            if(travelling && !routeClear && routeHit==wallId && previousPulse!=wallId &&
                !mandatoryUnsafeHold && selectedPassage==null &&
                anchor is {} at && state.Velocity.LengthSquared()<.25f &&
                Vector2.DistanceSquared(at,state.Position)<1 &&
                Test(Vector2.Zero,at,out _,out _,required:true))
            {
                pulseWall=wallId;
                if(waitRemaining>0)waitRemaining=Math.Max(0,waitRemaining-Math.Clamp(elapsed,0,.5f));
                return Verified(new(IceTrafficMode.Yield,PositionKeeper.Command(model,state,at,true,current:current),
                    wallId,true,false));
            }
            // A single favorable power sample must not undo the current
            // bypass while the same chunk still crosses the route. Confirm
            // departure on the next live plan. Never reuse an old proof.
            if(canContinue && previousRelease==wallId && routeHit==wallId && advancing.X*forward.X>0 &&
                releaseCommand.Y*advancing.Y<0 && selectedPassage==null)
            {
                var continuing=new Vector2(advancing.X,releaseCommand.Y);
                if(Continues(continuing,out _))advancing=continuing;
            }
            advancing=ConfirmAcceleration(advancing);
            anchor=null;waitRemaining=-1;selectedPassage=null;passagePoint=0;
            return Verified(new(IceTrafficMode.Caution,advancing,wallId,!routeClear,false,exhausted,false,routeCollision,
                SafePassage:false));
        }
        var preferred=defending?passage.Best:passage.BestPassage??passage.Best;
        if(preferred is {} candidate && candidate.Wait==0 &&
            (selectedPassage==null || defending&&candidate.Escape&&!selectedPassage.Escape ||
                !defending&&selectedPassage.Escape&&!candidate.Escape ||
                preferProgress&&ExtendsPassage(selectedPassage,candidate,state.Position,state.Velocity,forward) || candidate.Cost<selectedPassage.Cost*.8f))
        {
            if(!ReferenceEquals(selectedPassage,candidate)){selectedPassage=candidate;passagePoint=0;}
        }
        if(selectedPassage is {} chosen)
        {
            if(TryPassage(chosen,out var command))
                return Verified(new(IceTrafficMode.Bypass,command,wallId,!routeClear,false,SafePassage:!chosen.Escape));
            // A newly unsafe corridor loses its commitment immediately.
            if(!exhausted){selectedPassage=null;passagePoint=0;passage.Reset();}
        }
        if(selectedPassage==null&&waitRemaining<0&&passage.Best is {Wait:>0} waiting&&!ReferenceEquals(waiting,lastWaitChoice)&&
            Test(full,null,out _,out _,waitSteps:waiting.Wait)&&Test(Vector2.Zero,state.Position,out _,out _))
        {waitRemaining=waiting.Wait*Step;waitingCommand=full;lastWaitChoice=waiting;}
        // A seven-second intention intersects, but the actual command followed by
        // its complete stopping forecast is safe. Keep that proven command and
        // re-evaluate next tick; distant forecast membership is not an emergency.
        if(direct&&!exhausted&&Vector2.Dot(directFinish-state.Position,forward)>.5f)
        {anchor=null;waitRemaining=-1;return Verified(new(IceTrafficMode.Caution,planned,wallId,!routeClear,false,false,false,routeCollision,SafePassage:false));}
        if(waitRemaining>=0)
        {
            waitRemaining-=Math.Clamp(elapsed,0,.5f);
            if(waitRemaining<=0)
            {
                waitRemaining=-1;
                if(Test(waitingCommand,null,out var advance,out _)&&Vector2.Dot(advance-state.Position,forward)>.5f)
                {anchor=null;return Verified(new(IceTrafficMode.Bypass,waitingCommand,wallId,!routeClear,false,SafePassage:false));}
            }
        }
        sideAge+=Math.Clamp(elapsed,0,.5f);
        bypassProbeAge+=Math.Clamp(elapsed,0,.5f);
        bool blocked=!routeClear;
        // Preserve an already chosen safe holding point rather than move it with the boat.
        if(anchor is {} fixedPoint && Test(Vector2.Zero,fixedPoint,out _,out _) && provedBlocked&&NoSafeExit&&bypassProbeAge<1)
            return Verified(new(IceTrafficMode.Yield,PositionKeeper.Command(model,state,fixedPoint,true,current:current),wallId,blocked,true));
        var previousAnchor=anchor;
        anchor=null;
        bypassProbeAge=0;
        // Try one stable side first. Every candidate includes a complete braking tail.
        int[] sides=side==0?new[]{1,-1}:new[]{side,-side};
        bool skippedSide=false;
        Vector2 tangent=new(-forward.Y,forward.X);
        bool ReleaseSafe(Vector2 command,bool requireProgress=false) =>
            Test(command,null,out var finish,out _) && (Vector2.Dot(finish-state.Position,forward)>1 ||
                !requireProgress && Math.Abs(Vector2.Dot(finish-state.Position,tangent))>2);
        foreach(int direction in sides)
        {
            if(side!=0&&direction!=side&&sideAge<3){skippedSide=true;continue;}
            var offset=tangent*(direction*25);
            var command=RouteFollower.Command(model,state,forward*20+offset,current:current);
            if(!ReleaseSafe(command))
            {
                var lateral=RouteFollower.Command(model,state,offset,current:current);
                bool lateralSafe=ReleaseSafe(lateral);
                // A fixed diagonal may miss by a small margin. Going straight
                // from it to a lateral target commands full reverse on a long
                // moving hull. Try another ballast demand at the SAME thrust
                // before changing direction. Each pulse needs its own live sweep
                // and complete stop. Keep the proven fallback on budget expiry.
                if(!exhausted && preferProgress && !defending && !mandatoryUnsafeHold &&
                    plannedCollision>.75f && routeCollision>.75f && Math.Abs(forward.X)>=Math.Abs(forward.Y) &&
                    state.Velocity.X*forward.X>.5f && command.X*state.Velocity.X>0 && lateral.X*state.Velocity.X<0)
                {
                    var lift=new Vector2(command.X,MathF.CopySign(100,offset.Y));
                    var level=new Vector2(command.X,PhysicsPredictor.VerticalCommand(model,0));
                    if(lift!=command && ReleaseSafe(lift,true))lateral=lift;
                    else if(!exhausted && level!=command && ReleaseSafe(level,true))lateral=level;
                    else if(!lateralSafe)continue;
                }
                else if(!lateralSafe)continue;
                command=lateral;
            }
            // If the local leg is already arresting vertical drift, a longer
            // burst may fail only for lack of horizontal stopping room.
            // Before reversing both controls and increasing that drift,
            // prove the same leg without thrust. Keep the verified fallback
            // on any uncertainty, including a spent comparison budget.
            if(shortPulseClear && brakeClear && canContinue && travelling && !exhausted &&
                pulseSteps==12 && hitPlanned==routeHit && selectedPassage==null && waitRemaining<0 &&
                planned.Y*state.Velocity.Y<0 && command.Y*state.Velocity.Y>0 &&
                command.X*forward.X<0 && planned.X*forward.X>0 && !UrgentBrakeConflict(plannedCollision))
            {
                var coast=new Vector2(0,planned.Y);
                if(ContinuesFor(coast,4) && ContinuesFor(coast,12))
                    return Verified(new(IceTrafficMode.Caution,coast,wallId,blocked,false));
            }
            if(side!=direction){side=direction;sideAge=0;}
            // This proves only a short release and stop, not the complete
            // passage. It cannot cancel the route-clearance timeout.
            return Verified(new(IceTrafficMode.Bypass,ConfirmAcceleration(command,brakeClear),wallId,blocked,false,SafePassage:false));
        }
        // A temporary crossing is not a reason to destroy a chunk. Test a short
        // safe wait followed by forward movement and the same braking tail.
        bool canWait=false;
        if(!exhausted)
            foreach(int wait in new[]{8,16})
                if(Test(full,null,out var finish,out _,waitSteps:wait) &&
                    Vector2.Dot(finish-state.Position,forward)>1)
                {
                    canWait=true;
                    if(waitRemaining<0){waitRemaining=wait*Step;waitingCommand=full;}
                    break;
                }
        bool noBypass=!exhausted&&!incompleteStop&&!skippedSide&&!canWait&&NoSafeExit;
        // A stop alone is not a safe wait: keep its position feedback outside
        // the complete bounded sixty-second moving-ice forecast.
        // Backward/vertical alternatives are checked only when holding here is unsafe.
        Vector2[] holds={previousAnchor??state.Position,state.Position,state.Position-forward*12,state.Position+new Vector2(0,15),state.Position-new Vector2(0,15)};
        bool currentHoldUnsafe=false;float holdCollision=float.PositiveInfinity;int stationaryHit=0;
        foreach(var point in holds)
        {
            if(Test(Vector2.Zero,point,out _,out int fixedHit))
            {
                anchor=point;
                provedBlocked=noBypass;
                return Verified(new(IceTrafficMode.Yield,PositionKeeper.Command(model,state,point,true,current:current),wallId,blocked,noBypass));
            }
            else if(point==state.Position&&float.IsFinite(lastCollision))
            {currentHoldUnsafe=true;holdCollision=Math.Min(holdCollision,lastCollision);stationaryHit=fixedHit;}
        }
        if(exhausted&&direct)return Verified(new(IceTrafficMode.Caution,planned,wallId,blocked,false,true));
        bool brakeSafe=Test(brake,null,out _,out _,brakingOnly:true);
        if(exhausted&&direct)return Verified(new(IceTrafficMode.Caution,planned,wallId,blocked,false,true));
        float brakeCollision=lastCollision;
        if(currentHoldUnsafe && !mandatoryUnsafeHold && state.Velocity.X*forward.X>0 &&
            TryCrossingExit(stationaryHit,holdCollision,false,out var releaseAhead))
            return Verified(releaseAhead);
        bool immediate=plannedCollision<=.75f||!brakeSafe&&UrgentBrakeConflict(brakeCollision);
        if(!immediate && brakeSafe && currentHoldUnsafe && stationaryHit==wallId &&
            MatchVerticalDrift(stationaryHit,holdCollision,out var matching))
            return Verified(new(IceTrafficMode.Bypass,matching,wallId,blocked,false,
                CollisionSeconds:Math.Min(holdCollision,Math.Min(plannedCollision,routeCollision)),UnsafeHold:true));
        // A fixed hold may drift into a second body even though the actual
        // brake is safe. Confirm the next acceleration against the body on
        // the route, without discarding the failed hold or its diagnostics.
        return Verified(new(immediate?IceTrafficMode.Emergency:IceTrafficMode.Caution,brake,wallId,blocked,false,exhausted,immediate,
            Math.Min(holdCollision,Math.Min(plannedCollision,Math.Min(routeCollision,brakeCollision))),
            UnsafeHold:!exhausted&&(currentHoldUnsafe||!brakeSafe&&float.IsFinite(brakeCollision))),
            stoppedBefore:brakeSafe&&currentHoldUnsafe?routeHit:0,stranded:true);
    }
    // Only needed when both the ordinary retreat and the first blocker's
    // own stopping point fail. Project swept crossings onto the retreat line
    // and seed one further stop beyond the contiguous, occupied interval.
    // These are coarse candidates. Only the full live feedback test can
    // approve a stop. The number of such tests never scales with ice count.
    private static float GroupRetreatDistance(MovingIceBody[] ice,IceForecast[] forecasts,Vector2[] hull,
        Vector2 position,Vector2 forward,float distance)
    {
        Vector2 tangent=new(-forward.Y,forward.X);
        float bow=float.NegativeInfinity,stern=float.PositiveInfinity,lateralMin=stern,lateralMax=bow;
        foreach(var p in hull)
        {
            float x=Vector2.Dot(p,forward),y=Vector2.Dot(p,tangent);
            bow=Math.Max(bow,x);stern=Math.Min(stern,x);lateralMin=Math.Min(lateralMin,y);lateralMax=Math.Max(lateralMax,y);
        }
        var bands=new List<(float Start,float End)>();
        const float gap=IceForecast.MaxClearance;
        for(int i=0;i<ice.Length;i++)
        {
            var body=ice[i];
            if(body.Edges.Length==0)continue;
            float min=float.PositiveInfinity,max=float.NegativeInfinity,low=min,high=max;
            void Include(Vector2 vertex)
            {
                var point=vertex-body.Position;
                float x=Vector2.Dot(point,forward),y=Vector2.Dot(point,tangent);
                min=Math.Min(min,x);max=Math.Max(max,x);low=Math.Min(low,y);high=Math.Max(high,y);
            }
            foreach(var edge in body.Edges){Include(edge.A);Include(edge.B);}
            float start=float.PositiveInfinity,end=float.NegativeInfinity;
            var forecast=forecasts[i];
            var from=body.Position-position;
            int steps=forecast.Stationary?1:forecast.Steps;
            for(int step=1;step<=steps;step++)
            {
                var to=forecast.At(step)-position;
                float a=Vector2.Dot(from,tangent),b=Vector2.Dot(to,tangent);
                if(Math.Min(a,b)+low<=lateralMax+gap && Math.Max(a,b)+high>=lateralMin-gap)
                {
                    float x=Vector2.Dot(from,forward),y=Vector2.Dot(to,forward);
                    start=Math.Min(start,stern-Math.Max(x,y)-max-gap);
                    end=Math.Max(end,bow-Math.Min(x,y)-min+gap);
                }
                from=to;
            }
            if(end>=distance)bands.Add((start,end));
        }
        bands.Sort(static (a,b)=>a.Start.CompareTo(b.Start));
        foreach(var band in bands)
        {
            // Keep the extra metre when available. In a tighter gap centre
            // the hull between both margins and let the full sweep decide.
            if(band.Start>distance)return distance+Math.Min(1,(band.Start-distance)*.5f);
            distance=Math.Max(distance,band.End);
        }
        return distance+1;
    }
    internal static bool ExtendsPassage(IcePassageSearch.Choice prior,IcePassageSearch.Choice next,
        Vector2 position,Vector2 velocity,Vector2 forward)
    {
        if(prior.Escape||next.Escape||prior.Wait!=0||next.Wait!=0||prior.Side!=next.Side)return false;
        float remaining=Vector2.Dot(prior.Points[^1]-position,forward);
        return remaining<Math.Max(10,Math.Max(0,Vector2.Dot(velocity,forward))*4) &&
            Vector2.Dot(next.Points[^1]-prior.Points[^1],forward)>5;
    }
    internal int CompletedCandidates=>passage.CompletedCandidates;
    internal int CandidateCount=>passage.CandidateCount;

}
