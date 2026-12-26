using System.Diagnostics;
using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal enum EncounterMode { Route, Evade, PresentToGuns }
internal readonly record struct CombatIntent(EncounterMode Mode,Vector2 Offset,int TargetId,int GunId)
{
    internal Vector2? ReturnVelocity { get; init; }
}
internal sealed class CombatDirector
{
    private int targetId=-1,gunId=-1;
    private CreatureThreat target;
    private Vector2 motion;
    private Vector2 origin,routeAxis;
    private float age,decisionAge,escapeAge,initialGap,forward=1;
    // Steering time belongs to the whole encounter, not to an individual pursuer.
    private const float FreeEvasionSeconds=5, ClearPassageSeconds=2;
    private float diversionSeconds,clearSeconds,returnFraction;
    private Vector2 diversionStart,returnSide;
    private EncounterMode steeringPhase;
    private bool rejoining,phaseGraceUsed;
    public float ContactRisk { get; private set; }
    public EncounterMode Mode { get; private set; }
    public bool Diverted=>Mode!=EncounterMode.Route && !rejoining;
    internal bool RecentDiversion=>diversionSeconds>0;
    public void Reset(){EndEncounter();ClearDiversion();}
    private void ClearDiversion(){diversionSeconds=clearSeconds=0;returnSide=Vector2.Zero;phaseGraceUsed=false;}
    private void EndEncounter(){Mode=EncounterMode.Route;targetId=gunId=-1;age=decisionAge=escapeAge=ContactRisk=returnFraction=0;motion=Vector2.Zero;rejoining=false;}
    public CombatIntent Update(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,ReadOnlySpan<CreatureThreat> threats,ReadOnlySpan<WeaponSector> guns,
        Vector2 route,float elapsed,float budgetMilliseconds=float.PositiveInfinity,Func<int,bool>? authorizeBattle=null,
        float preferredClearance=0,Func<Vector2,Vector2,float>? routePenalty=null,bool trackingInRange=false,
        Vector2? corridorVelocity=null)
    {
        elapsed=float.IsFinite(elapsed)?Math.Clamp(elapsed,0,.5f):0;
        long deadline=float.IsFinite(budgetMilliseconds)?Stopwatch.GetTimestamp()+(long)(Math.Max(0,budgetMilliseconds)*Stopwatch.Frequency/1000):long.MaxValue;
        if(!model.CanPredict || !state.IsFinite || !GeometrySweep.Finite(route) || model.CannotArrestDescent(state.Velocity.Y))
        {
            // A lateral diversion cannot restore lost buoyancy. Return steering
            // to the normal planner, including its braking and obstacle checks.
            Reset();
            return new(EncounterMode.Route,GeometrySweep.Finite(route)?route:Vector2.Zero,-1,-1);
        }
        if(!trackingInRange && diversionSeconds>0 && route.LengthSquared()<=.0001f)
        {
            // Arrival may be reached while diverted. Release the cursor so
            // the caller can verify the berth on the following planning tick.
            Reset();
            return new(EncounterMode.Route,route,-1,-1);
        }
        float hullRadius=0;foreach(var p in hull)hullRadius=Math.Max(hullRadius,p.Length());
        bool found=false,newEncounter=false;
        if(targetId>=0)
            foreach(var threat in threats)
                if(threat.Id==targetId && EncounterPolicy.NeedsResponse(model,state,hull,threat,route,true))
                {target=threat;found=true;break;}
        if(Mode!=EncounterMode.Route && !found)EndEncounter();
        if(Mode==EncounterMode.Route)
        {
            float nearest=float.PositiveInfinity;
            foreach(var threat in threats)
            {
                if(!EncounterPolicy.NeedsResponse(model,state,hull,threat,route))continue;
                Vector2 relative=threat.Position-state.Position;
                Vector2 velocity=threat.Velocity-state.Velocity;
                float time=velocity.LengthSquared()>1e-6f?Math.Clamp(-Vector2.Dot(relative,velocity)/velocity.LengthSquared(),0,6):0;
                float gap=(relative+velocity*time).Length()-threat.Radius-hullRadius;
                // A turn can put a resting enemy on our next course before actual velocity changes.
                Vector2 planned=route.LengthSquared()>1e-6f?Vector2.Normalize(route)*Math.Max(state.Velocity.Length(),model.MaximumHorizontalSpeed):Vector2.Zero;
                velocity=threat.Velocity-planned;
                time=velocity.LengthSquared()>1e-6f?Math.Clamp(-Vector2.Dot(relative,velocity)/velocity.LengthSquared(),0,4):0;
                gap=Math.Min(gap,(relative+velocity*time).Length()-threat.Radius-hullRadius);
                if(gap<nearest){target=threat;nearest=gap;found=true;}
            }
            if(!found)
            {
                if(diversionSeconds>0 && (clearSeconds+=elapsed)>=ClearPassageSeconds)ClearDiversion();
                return new(Mode,route,-1,-1);
            }
            clearSeconds=0;
            // A target already covered by an operated gun need not pull the boat
            // off a safe route. Native operators retain their firing decisions.
            foreach(var gun in guns)
                if(gun.Readiness>0 && (authorizeBattle?.Invoke(target.Id) ?? (target.Aggressive||target.MissionTarget)) &&
                    gun.Covers(state.Position,target.Position)&&WeaponVisibility.Clear(gun,state.Position,target.Position,hull,edges,0)&&
                    RouteSafe(model,state,hull,edges,threats,route,deadline))
                    return new(EncounterMode.Route,route,target.Id,gun.Id);
            targetId=target.Id;forward=route.X<0?-1:1;
            origin=state.Position;routeAxis=route.LengthSquared()>.0001f?Vector2.Normalize(route):new(forward,0);
            // Latch one passing side for the encounter. The gun layout is consulted on escalation.
            var tangent=new Vector2(-routeAxis.Y,routeAxis.X);
            // A new contact near the centreline must not invert the bypass
            // chosen on the preceding tick. Its safety is checked below.
            float side=Vector2.Dot(tangent,returnSide);
            var bypass=routeAxis+tangent*(Math.Abs(side)>.001f?Math.Sign(side):
                Vector2.Dot(target.Position-state.Position,tangent)>=0?-1:1);
            motion=new Vector2(MathF.Abs(bypass.X)>.01f?MathF.Sign(bypass.X):0,MathF.Abs(bypass.Y)>.01f?MathF.Sign(bypass.Y):0);
            Mode=EncounterMode.Evade;age=0;decisionAge=0;escapeAge=100;newEncounter=true;
            initialGap=Vector2.Distance(target.Position,state.Position)-target.Radius-hullRadius;
        }
        age+=elapsed;decisionAge+=elapsed;escapeAge+=elapsed;
        float currentGap=Vector2.Distance(target.Position,state.Position)-target.Radius-hullRadius;
        if(Mode==EncounterMode.PresentToGuns && authorizeBattle != null && !authorizeBattle(target.Id))
            {Mode=EncounterMode.Evade;gunId=-1;}
        bool usableGun=false;
        foreach(var gun in guns)if(gun.Readiness>0){usableGun=true;break;}
        if(Mode==EncounterMode.Evade && usableGun && (authorizeBattle?.Invoke(target.Id) ?? (target.Aggressive || target.MissionTarget)) &&
            (currentGap<3 || age>=4 && currentGap<initialGap+5))
        {Mode=EncounterMode.PresentToGuns;decisionAge=100;}
        WeaponSector? selected=null;
        bool weaponChanged=false;
        if(Mode==EncounterMode.PresentToGuns)
        {
            foreach(var gun in guns)if(gun.Id==gunId){selected=gun;break;}
            if(selected==null || selected.Value.Readiness<=0)
            {
                selected=null;
                float best=float.NegativeInfinity;
                foreach(var gun in guns)
                {
                    if(gun.Readiness<=0)continue;
                    float score=gun.AimQuality(state.Position,target.Position)+gun.Readiness*.2f;
                    if(score>best){selected=gun;best=score;}
                }
                int nextGun=selected?.Id ?? -1;
                weaponChanged=nextGun!=gunId;
                gunId=nextGun;
                if(selected==null)Mode=EncounterMode.Evade;
            }
        }
        // A selected mission target can drift out of the tracking radius.
        // Its approach leg then needs the same recovery as ordinary transit.
        rejoining=false;
        bool transit=route.LengthSquared()>.0001f && !(trackingInRange && target.MissionTarget);
        if(transit)
        {
            if(diversionSeconds==0)diversionStart=state.Position;
            bool phaseChanged=diversionSeconds>0 && steeringPhase!=Mode;
            steeringPhase=Mode;
            diversionSeconds=Math.Min(FreeEvasionSeconds,diversionSeconds+elapsed);
            // A stationary hull must get a command from a newly selected phase
            // before we judge its translation. Neither a phase change nor a
            // different pursuer restarts the passage clock once under way.
            bool translated=Vector2.DistanceSquared(state.Position,diversionStart)>=.25f;
            bool expired=diversionSeconds>=FreeEvasionSeconds;
            if(expired && !translated && phaseChanged && !phaseGraceUsed)
            {phaseGraceUsed=true;expired=false;}
            // Reclaim a closing turn before a free diversion could carry the
            // vessel past the local goal within the three-second forecast.
            bool closing=Vector2.Dot(state.Velocity,route)*3>=route.LengthSquared();
            if(expired || closing || Vector2.Dot(route,routeAxis)<0)
            {
                diversionSeconds=FreeEvasionSeconds;
                return Rejoin(model,state,hull,edges,threats,route,deadline,preferredClearance,routePenalty,elapsed,corridorVelocity);
            }
        }
        returnFraction=0;
        ContactRisk=ContactCost(model,state,hull,threats,motion,deadline);
        bool emergency=ContactRisk>.15f && escapeAge>=1;
        float lateral=Math.Abs(Cross(routeAxis,state.Position-origin));
        bool returning=(transit && Vector2.Dot(motion,routeAxis)<-.1f) || lateral>18 || Vector2.Dot(state.Position-origin,routeAxis)<-30;
        bool checkExit=preferredClearance>0 || routePenalty!=null || transit && !edges.IsEmpty;
        if(checkExit&&(newEncounter||decisionAge>=1) || weaponChanged || (Mode==EncounterMode.PresentToGuns && decisionAge>=5) || emergency || returning)
        {
            // Choose a sustained translation; do not chase a moving firing-position point.
            // A gun and target stay latched, and direction changes need a material benefit.
            // Share the planner's full scene index. Forecast each swept hull
            // against moving edges at the actual time of the simulated step.
            var geometry=GeometryIndex.Get(edges);
            Vector2 chosen=motion;
            Vector2? leg=transit?route:null;
            float previous=Score(model,state,hull,edges,geometry,selected,motion,forward,target,threats,emergency,leg,deadline,preferredClearance,routePenalty,out var exposure);
            float best=previous;
            var bestExposure=exposure;
            ReadOnlySpan<Vector2> directions=[new(forward,0),new(forward,1),new(forward,-1),new(0,1),new(0,-1),new(-forward,1),new(-forward,-1),new(-forward,0)];
            foreach(var direction in directions)
            {
                if(Stopwatch.GetTimestamp()>deadline)break;
                if(direction==motion)continue;
                float score=Score(model,state,hull,edges,geometry,selected,direction,forward,target,threats,emergency,leg,deadline,preferredClearance,routePenalty,out var candidate);
                // Never reverse an established movement for small score fluctuations.
                float threshold=Vector2.Dot(Vector2.Normalize(direction),Vector2.Normalize(motion))<0?.7f:.3f;
                // In an imminent interception, hull clearance takes priority over gun coverage.
                if(!float.IsFinite(score))continue;
                bool better;
                if(!float.IsFinite(best))better=true;
                else if(transit)
                    better=(!float.IsFinite(previous) || candidate.Immediate<=exposure.Immediate+.08f) &&
                        candidate.Prefer(bestExposure,emergency,score-best,threshold);
                else if(emergency)
                    better=candidate.Total<bestExposure.Total-.08f ||
                        candidate.Total<ContactRisk-.08f && candidate.Total<=bestExposure.Total+.01f && score>best+threshold;
                else better=score>best && score>previous+threshold;
                if(better)
                {chosen=direction;best=score;bestExposure=candidate;}
            }
            // No verified exit, or no time to finish checking one. Do not
            // persist an arbitrary initial side in a blind pocket.
            if(transit && !float.IsFinite(best))return ResumeCourse(route);
            motion=chosen;decisionAge=0;if(emergency)escapeAge=0;
        }
        var offset=new Vector2(motion.X*60,motion.Y*35);
        if(transit)
        {
            float lateralMotion=Cross(routeAxis,offset);
            if(Math.Abs(lateralMotion)>.001f)returnSide=new Vector2(-routeAxis.Y,routeAxis.X)*Math.Sign(lateralMotion);
        }
        return new(Mode,offset,targetId,gunId);
    }
    private CombatIntent ResumeCourse(Vector2 route)
    {
        var result=new CombatIntent(EncounterMode.Route,route,targetId,gunId);
        EndEncounter();
        return result;
    }
    private CombatIntent Rejoin(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,ReadOnlySpan<CreatureThreat> threats,Vector2 route,long deadline,
        float preferredClearance, Func<Vector2,Vector2,float>? routePenalty,float elapsed,Vector2? corridorVelocity)
    {
        float risk=OffsetRisk(model,state,hull,threats,route,deadline,out var direct,out float immediate,
            holdGoal:true,velocity:corridorVelocity);
        float distance=route.Length();
        if(!float.IsFinite(risk) || distance<=1 || risk<=.15f && returnFraction==0)return ResumeCourse(route);
        var geometry=GeometryIndex.Get(edges);
        var side=new Vector2(-route.Y,route.X)*Math.Min(.35f,18/distance);
        if(Vector2.Dot(side,returnSide==Vector2.Zero?motion:returnSide)<0)side=-side;
        Vector2 link=state.Position+route*Math.Min(1,Math.Clamp(model.MaximumHorizontalSpeed*4,16,35)/distance);
        float straightPenalty=RouteComfort.Penalty(hull,edges,state.Position,direct,preferredClearance,routePenalty,geometry);
        var course=new RecoveryCourse(route,link,corridorVelocity,straightPenalty,preferredClearance,routePenalty);
        var best=new RecoveryScore(risk,immediate,risk,corridorVelocity);
        int sign=0;
        bool blocked=false;
        for(int i=1;i>=-1;i-=2)
        {
            var candidate=ForecastReturn(model,state,hull,edges,geometry,threats,course,side*i,deadline);
            if(i==1)blocked=!float.IsFinite(candidate.Cost) || candidate.Immediate>immediate+.08f;
            if(!float.IsFinite(candidate.Cost) || candidate.Immediate>best.Immediate+.08f)continue;
            bool reversing=i<0 && !blocked && (returnFraction>0 || sign>0);
            float margin=reversing?Math.Max(.24f,risk*.06f):Math.Max(.08f,risk*.02f);
            // A genuine danger on the next second takes precedence over a
            // preferred side. Tiny changes in a crowd's aggregate risk do not.
            if(candidate.Cost<best.Cost-margin ||
                candidate.Immediate<best.Immediate-.08f && candidate.Cost<=best.Cost+.08f)
            {best=candidate;sign=i;}
        }
        bool urgent=best.Immediate<immediate-.08f || blocked && returnFraction>0;
        float desired=sign*Math.Clamp((risk-best.Cost)/Math.Max(.5f,risk*.2f),0,1);
        float step=elapsed/Math.Clamp(RouteFollower.BallastResponse(model)*.25f,.6f,1.2f);
        float fraction=urgent?sign:Math.Clamp(desired,returnFraction-step,returnFraction+step);
        if(Math.Abs(fraction)<.01f)return ResumeCourse(route);
        // The actual intermediate trajectory must pass a fresh swept-hull,
        // escape and exposure check. The endpoint alone cannot authorize it.
        if(fraction!=sign)
        {
            var partial=ForecastReturn(model,state,hull,edges,geometry,threats,course,side*fraction,deadline);
            if(partial.Cost<=risk+.04f && partial.Immediate<=immediate+.02f)best=partial;
            else if(sign!=0 && best.Cost<risk-Math.Max(.24f,risk*.06f))fraction=sign;
            else return ResumeCourse(route);
        }
        returnFraction=Math.Abs(fraction);
        returnSide=side*fraction;
        rejoining=true;
        ContactRisk=best.Risk;
        return new(Mode,route+returnSide,targetId,gunId){ReturnVelocity=best.Velocity};
    }

    private readonly record struct RecoveryCourse(Vector2 Route,Vector2 Link,Vector2? Velocity,float Penalty,
        float Clearance,Func<Vector2,Vector2,float>? Environment);
    private readonly record struct RecoveryScore(float Risk,float Immediate,float Cost,Vector2? Velocity);
    private static RecoveryScore ForecastReturn(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,GeometryIndex geometry,ReadOnlySpan<CreatureThreat> threats,
        in RecoveryCourse course,Vector2 side,long deadline)
    {
        // Retain the corridor's drift compensation and stopping speed. Only
        // the lateral component may differ from normal route following.
        Vector2? velocity=course.Velocity+side/(3*RouteFollower.BallastResponse(model));
        float risk=OffsetRisk(model,state,hull,threats,course.Route+side,deadline,out var projected,out var immediate,
            geometry,holdGoal:true,velocity:velocity);
        if(!float.IsFinite(risk) || !ContinuationClear(hull,geometry,projected,course.Link))
            return new(float.PositiveInfinity,float.PositiveInfinity,float.PositiveInfinity,null);
        float penalty=RouteComfort.Penalty(hull,edges,state.Position,projected,course.Clearance,course.Environment,geometry);
        return new(risk,immediate,risk+Math.Max(0,penalty-course.Penalty),velocity);
    }
    // Both forecasts sample in quarter seconds. A small reduction at the end of
    // a three-second prediction should not justify losing steerage right now.
    internal readonly record struct Exposure(float Total,float Immediate,float Recovery)
    {
        internal bool Prefer(Exposure other,bool emergency,float gain,float threshold)
        {
            if(Math.Abs(Immediate-other.Immediate)>.08f)return Immediate<other.Immediate;
            float change=Total+Recovery-other.Total-other.Recovery;
            if(emergency && Math.Abs(change)>.08f)return change<0;
            return gain-4*(Recovery-other.Recovery)>threshold;
        }
    }

    internal static float RecoveryCost(PhysicsModel model,PhysicsState state,PhysicsState result,Vector2 axis)
    {
        // Costs are fractions of a contact sample. Only penalise forward speed
        // actually lost and additional pump time incurred during this leg.
        float speed=Vector2.Dot(state.Velocity,axis);
        float lost=speed>0 ? Math.Clamp((speed-Vector2.Dot(result.Velocity,axis))/Math.Max(1,speed),0,1) : 0;
        float delay=0;
        if(model.HasBallast && !model.DirectVertical)
        {
            float neutral=.07f*model.TotalHullVolume;
            float added=Math.Abs(result.WaterVolume-neutral)-Math.Abs(state.WaterVolume-neutral);
            delay=Math.Clamp(added/(3*model.PumpFlowPerSecond),0,1)*Math.Abs(axis.X);
        }
        return .75f*lost+.25f*delay;
    }

    private float Score(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,GeometryIndex geometry,WeaponSector? gun,Vector2 direction,float forward,CreatureThreat threat,ReadOnlySpan<CreatureThreat> threats,bool emergency,Vector2? leg,long deadline,float preferredClearance,Func<Vector2,Vector2,float>? routePenalty,out Exposure exposure)
    {
        var predicted=state;
        Vector2 offset=new(direction.X*60,direction.Y*35);
        exposure=default;
        float score=0,contact=0,immediate=0;
        if(!emergency && leg.HasValue && Vector2.Dot(direction,routeAxis)<-.1f)
        return float.NegativeInfinity;
        for(int i=0;i<12;i++)
        {
            if(Stopwatch.GetTimestamp()>deadline)return float.NegativeInfinity;
            var next=PhysicsPredictor.Step(model,predicted,RouteFollower.Command(model,predicted,offset),.25f);
            if(!next.IsFinite)return float.NegativeInfinity;
            foreach(var edge in geometry.Query(hull,predicted.Position,next.Position,i*.25f,.25f,.75f))
                if(!GeometrySweep.SafeMotion(hull,predicted.Position,next.Position,edge,i*.25f,.25f,.75f))return float.NegativeInfinity;
            if((preferredClearance>0||routePenalty!=null)&&i%4==3)
                score-=RouteComfort.Penalty(hull,edges,predicted.Position,next.Position,preferredClearance,routePenalty,geometry)*2;
            predicted=next;
            float side=Math.Abs(Cross(routeAxis,predicted.Position-origin));
            float before=Math.Abs(Cross(routeAxis,state.Position-origin));
            float progress=Vector2.Dot(predicted.Position-origin,routeAxis);
            if(!emergency && (side>20 && side>before || progress< -35 && progress<Vector2.Dot(state.Position-origin,routeAxis)))
            return float.NegativeInfinity;
            // Always protect the hull, including when a loaded gun is available.
            foreach(var other in threats)
            {
                float risk=BodyRisk(hull,predicted.Position,other,(i+1)*.25f);
                score-=risk*4;contact+=risk;
            }
            if(i==3)immediate=contact;
            if(i%4!=3)continue;
            float time=(i+1)*.25f;
            Vector2 target=threat.Position+threat.Velocity*time;
            if(gun is { } weapon)
            {
                score+=weapon.AimQuality(predicted.Position,target)*2;
                float center=(weapon.Minimum+weapon.Maximum)*.5f;
                Vector2 firingDirection=new(MathF.Cos(center),-MathF.Sin(center));
                float standOff=Math.Min(Math.Max(8,threat.Radius+8),Math.Max(1,weapon.Range*.6f));
                Vector2 desired=target-weapon.Offset-firingDirection*standOff;
                score-=Vector2.Distance(predicted.Position,desired)/Math.Max(5,weapon.Range)*5;
                if(weapon.Covers(predicted.Position,target) && WeaponVisibility.Clear(weapon,predicted.Position,target,hull,edges,time))score+=3;
            }
            else score-=ThreatClearance.Risk(hull,predicted.Position,threat,time)*2;
        }
        if(preferredClearance>0||routePenalty!=null||leg.HasValue&&!edges.IsEmpty)
        {
            // A short safe translation can end in a dead pocket. Check a bounded
            // static continuation back toward the route, without treating fish as walls.
            float continuation=ContinuationCost(model,hull,edges,geometry,predicted.Position,state.Position,leg,preferredClearance,routePenalty,deadline);
            if(!float.IsFinite(continuation))return float.NegativeInfinity;
            score-=continuation;
        }
        score+=direction.X*forward*.15f;
        score+=Vector2.Dot(predicted.Position-state.Position,routeAxis)*1.5f;
        exposure=new(contact,immediate,leg.HasValue?RecoveryCost(model,state,predicted,routeAxis):0);
        return score;
    }
    private float ContinuationCost(PhysicsModel model,ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,GeometryIndex geometry,
        Vector2 position,Vector2 vessel,Vector2? leg,float preferredClearance,Func<Vector2,Vector2,float>? routePenalty,long deadline)
    {
        float distance=Math.Clamp(model.MaximumHorizontalSpeed*4,16,35);
        Vector2 start=leg.HasValue?vessel:origin;
        Vector2 course=leg is {} live?Vector2.Normalize(live):routeAxis;
        float progress=Vector2.Dot(position-start,course);
        float length=leg?.Length()??float.PositiveInfinity;
        Vector2 rejoin=start+course*Math.Min(length,progress+distance);
        float best=float.PositiveInfinity;
        // Direct return, a forward exit followed by return, and retreat from a recess.
        for(int i=0;i<3;i++)
        {
            if(Stopwatch.GetTimestamp()>deadline)return best;
            Vector2 via=i==0?position:position+course*(i==1?Math.Min(distance*.5f,Math.Max(0,length-progress)):-distance*.5f);
            Vector2 end=i==2?start+course*Math.Min(length,progress+distance*.25f):rejoin;
            if(i!=0&&!ContinuationClear(hull,geometry,position,via)||!ContinuationClear(hull,geometry,via,end))continue;
            float cost=RouteComfort.Cost(hull,edges,position,via,preferredClearance,routePenalty,geometry)+
                RouteComfort.Cost(hull,edges,via,end,preferredClearance,routePenalty,geometry);
            // Distance and exposure are preferences; narrow mandatory exits remain usable.
            best=Math.Min(best,Math.Max(0,cost/Math.Max(1,Vector2.Distance(position,end))-1)*12+(i==2?8:0));
            if(best<.05f)return best;
        }
        return best;
    }
    private static bool ContinuationClear(ReadOnlySpan<Vector2> hull,GeometryIndex geometry,Vector2 from,Vector2 to)
    {
        foreach(var edge in geometry.Query(hull,from,to,clearance:.75f))
            if(edge.Velocity.LengthSquared()<1e-6f&&!GeometrySweep.SafeMotion(hull,from,to,edge,0,0,.75f))return false;
        return true;
    }
    private static float Cross(Vector2 a,Vector2 b)=>a.X*b.Y-a.Y*b.X;
    private static bool RouteSafe(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,ReadOnlySpan<CreatureThreat> threats,Vector2 route,long deadline)
    {
        var predicted=state;var goal=state.Position+route;
        var geometry=GeometryIndex.Get(edges);
        for(int i=0;i<16;i++)
        {
            if(Stopwatch.GetTimestamp()>deadline)return false;
            var next=PhysicsPredictor.Step(model,predicted,RouteFollower.Command(model,predicted,goal-predicted.Position),.25f);
            if(!next.IsFinite)return false;
            foreach(var edge in geometry.Query(hull,predicted.Position,next.Position,i*.25f,.25f,.75f))
                if(!GeometrySweep.SafeMotion(hull,predicted.Position,next.Position,edge,i*.25f,.25f,.75f))return false;
            foreach(var threat in threats)
                if(threat.Kind!=ThreatKind.Ignored && GeometrySweep.Intersects(hull,predicted.Position,next.Position,
                    new(threat.Position,threat.Position,threat.Velocity),i*.25f,.25f,threat.BodyClearance))return false;
            predicted=next;
        }
        return true;
    }
    private static float BodyRisk(ReadOnlySpan<Vector2> hull,Vector2 position,CreatureThreat threat,float time)
        =>threat.Kind==ThreatKind.Ignored ? 0 : ThreatClearance.Risk(hull,position,threat with {Radius=threat.BodyClearance},time);
    private static float ContactCost(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<CreatureThreat> threats,Vector2 direction,long deadline)
        =>OffsetRisk(model,state,hull,threats,new(direction.X*60,direction.Y*35),deadline,out _,out _);
    private static float OffsetRisk(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<CreatureThreat> threats,Vector2 offset,long deadline,out Vector2 projected,out float immediate,
        GeometryIndex? geometry=null,bool holdGoal=false,Vector2? velocity=null)
    {
        float cost=0;var predicted=state;
        projected=state.Position;immediate=0;
        for(int i=0;i<12;i++)
        {
            if(Stopwatch.GetTimestamp()>deadline)return float.PositiveInfinity;
            var aim=holdGoal?offset-(predicted.Position-state.Position):offset;
            var next=PhysicsPredictor.Step(model,predicted,RouteFollower.Command(model,predicted,aim,corridorVelocity:velocity),.25f);
            if(!next.IsFinite)return float.PositiveInfinity;
            if(geometry!=null)
                foreach(var edge in geometry.Query(hull,predicted.Position,next.Position,i*.25f,.25f,.75f))
                    if(!GeometrySweep.SafeMotion(hull,predicted.Position,next.Position,edge,i*.25f,.25f,.75f))
                        return float.PositiveInfinity;
            predicted=next;
            foreach(var threat in threats)cost+=BodyRisk(hull,predicted.Position,threat,(i+1)*.25f);
            if(i==3)immediate=cost;
        }
        projected=predicted.Position;
        return cost;
    }
}
