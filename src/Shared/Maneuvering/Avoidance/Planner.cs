using System;
using System.Numerics;
using System.Diagnostics;

namespace EnhancedAutopilot.Prototype;

internal enum PlannerMode { Cruise, Slow, DetourAbove, DetourBelow, Brake, Arrived, Unavailable }

internal readonly record struct PlannerDecision(Vector2 Command, PlannerMode Mode, bool Safe,
    int EvaluatedCandidates, int EdgeChecks, bool BudgetLimited)
{
    internal bool AvoidingCrossing { get; init; }
}

// Scores never establish feasibility. The sweep and stopping proof run
// before this comparison, including for a previously preferred direction.
internal readonly record struct ManeuverUtility(Vector2 Direction, Vector2 Desired, float Response,
    int PreviousSide, float SideAge)
{
    internal float Score(PlannerMode mode,int side,Vector2 advance,Vector2 velocity,float risk,float exposure,bool crossing=false)
    {
        float progress=Vector2.Dot(advance,Direction);
        // A soft environmental penalty may reduce progress, never reward reversing.
        float score=(progress>0?progress/(1+exposure):progress)-risk*40;
        if(Response>0)
        {
            score-=Response*Vector2.Distance(velocity,Desired);
            // Same short-lived preference as a passing contact. Only a
            // freshly proven, risk-free side can win a close comparison.
            if(side!=0 && side==PreviousSide && risk==0 && SideAge<3)
                score+=.6f*(1-SideAge/3);
        }
        else if(crossing)
        {
            // A gap between passing contacts is temporary. Do not earn the
            // static wall bypass bonus for following one of them sideways.
            float slip=Math.Abs(advance.Y*Direction.X-advance.X*Direction.Y);
            float drift=Math.Abs(velocity.Y*Direction.X-velocity.X*Direction.Y);
            score-=(slip+drift*(PlannerContacts.Horizon-1))*.25f;
            if(side!=0 && PreviousSide!=0 && PreviousSide!=side && SideAge<3)score-=.6f;
        }
        else if(side!=0)
        {
            score+=Math.Abs(advance.Y)*.25f-.05f;
            if(PreviousSide==side)score+=.6f;
            else if(PreviousSide!=0 && SideAge<3)score-=2;
        }
        return mode==PlannerMode.Brake ? score-.1f : score;
    }
}

/// <summary>One instance per controlled vessel. All geometry and physics use simulation coordinates.</summary>
internal enum ForecastFailure : byte { None, Solid, Boundary, Dock, ShipOnly, MovingSolid, MovingIce, Overshoot, Budget, Invalid, NoStop }
internal readonly record struct ForecastConflict(ForecastFailure Reason,float Seconds,float Travel);

internal sealed class AvoidancePlanner
{
    // Evidence from the actual candidate tests, never a second collision query.
    internal ForecastConflict DirectConflict {get;private set;}
    internal int Rejected {get;private set;}
    // Use the same bounded prediction window as moving traffic. Evaluation ends
    // at a verified stop, which can take longer than 25 s after a loss of thrust.
    private const float StepSeconds = IcePassageSearch.Step;
    private const float CommandSeconds = 1.0f;
    private const int MaxForecastSteps = IcePassageSearch.ForecastSteps;
    private const int MaxEdgeChecks = 180000;
    private const float Clearance = .75f;
    private int side;
    private float sideAge;
    private float clearAge;
    private int nextCandidate=1;
    private bool compareAlternative, passing;
    private Candidate? retained;
    private Vector2 retainedDirection;
    private Vector2 escapeHeading;
    private readonly HashSet<ObstacleEdge> matched=new();
    private ObstacleEdge[] remainingEdges=[];
    internal int PendingCandidate=>nextCandidate;

    // Orient against the original leg until its detour ends. Crossing a
    // westbound diagonal or oscillating around vertical cannot exchange sides.
    internal static Vector2 EscapeNormal(Vector2 direction,Vector2 leg) =>
        leg.X<0?new(direction.Y,-direction.X):new(-direction.Y,direction.X);

    public void Reset() { side = 0; sideAge = 0; clearAge = 0; nextCandidate=1;retained=null;compareAlternative=passing=false; }

    public PlannerDecision Plan(PhysicsModel model, PhysicsState state, ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> obstacles, Vector2 routeOffset, float elapsedSinceLastPlan,
        bool finalTarget = false, float budgetMilliseconds = float.PositiveInfinity, ReadOnlySpan<CreatureThreat> threats = default,
        float preferredClearance=0,Func<Vector2,Vector2,float>? routePenalty=null,Vector2? corridorVelocity=null,
        bool approachStand=false,MovingIceBody[]? movingIce=null,ReadOnlySpan<RouteFlow> currents=default)
    {
        DirectConflict=default;
        Rejected=0;
        long deadline = float.IsFinite(budgetMilliseconds)
            ? Stopwatch.GetTimestamp() + (long)(Math.Max(0, budgetMilliseconds) * Stopwatch.Frequency / 1000)
            : long.MaxValue;
        Vector2 flow = state.IsFinite ? RouteFlow.Sample(currents,state.Position) : Vector2.Zero;
        Vector2 brake = state.IsFinite ? PhysicsPredictor.BrakeCommand(model, state,flow) : Vector2.Zero;
        if (!model.CanPredict || !state.IsFinite || !GeometrySweep.Finite(routeOffset)
            || hull.Length < 3 || hull.Length > 32)
            return new(brake, PlannerMode.Unavailable, false, 0, 0, false);
        foreach (Vector2 vertex in hull)
            if (!GeometrySweep.Finite(vertex)) return new(brake, PlannerMode.Unavailable, false, 0, 0, false);
        var geometry=GeometryIndex.Get(obstacles);
        var terrain=geometry;
        IceForecast[] forecasts=[];
        Vector2 hullMin=hull[0],hullMax=hull[0];
        if(movingIce is {Length:>0})
        {
            // A sensor boundary can cut a body in half. Replace each exact
            // native edge only once and sweep the entire captured outline.
            // Unmatched edges, ships, bounds and static duplicates stay solid.
            matched.Clear();
            var valid=new List<IceForecast>(movingIce.Length);
            foreach(var body in movingIce)
            {
                if(body.Edges is not {Length:>0} || !GeometrySweep.Finite(body.Position) ||
                    !GeometrySweep.Finite(body.Velocity) || !GeometrySweep.Finite(body.Origin) ||
                    !GeometrySweep.Finite(body.Amplitude) || !float.IsFinite(body.Phase) ||
                    !float.IsFinite(body.AngularSpeed) || !float.IsFinite(body.Damping) ||
                    Array.Exists(body.Edges,e=>!GeometrySweep.Finite(e.A)||!GeometrySweep.Finite(e.B)))continue;
                valid.Add(new(body,MaxForecastSteps,StepSeconds));
                foreach(var edge in body.Edges)matched.Add(new(edge.A,edge.B,body.Velocity));
            }
            if(valid.Count>0)
            {
                forecasts=valid.ToArray();
                foreach(var p in hull){hullMin=Vector2.Min(hullMin,p);hullMax=Vector2.Max(hullMax,p);}
                // The static prefix is usually the entire remainder. Only
                // compact when another solid edge follows a removed face.
                int count=0;
                bool compact=false;
                for(int i=0;i<obstacles.Length;i++)
                {
                    if(matched.Count!=0 && matched.Remove(obstacles[i]))continue;
                    if(i!=count)
                    {
                        if(!compact)
                        {
                            if(remainingEdges.Length<obstacles.Length)remainingEdges=new ObstacleEdge[obstacles.Length];
                            obstacles[..count].CopyTo(remainingEdges);
                            compact=true;
                        }
                        remainingEdges[count]=obstacles[i];
                    }
                    count++;
                }
                if(count!=obstacles.Length)
                    terrain=GeometryIndex.Get(compact ? remainingEdges.AsSpan(0,count) : obstacles[..count]);
            }
        }
        float elapsed = float.IsFinite(elapsedSinceLastPlan) ? Math.Clamp(elapsedSinceLastPlan, 0, 1) : 0;
        sideAge += elapsed;
        float distance = routeOffset.Length();
        if (distance < .75f && finalTarget)
            return new(brake, state.Velocity.LengthSquared() < .04f ? PlannerMode.Arrived : PlannerMode.Brake,
                false, 0, 0, false);
        if (distance < .001f) return new(brake, PlannerMode.Brake, false, 0, 0, false);
        Vector2 direction = routeOffset / distance;
        // The side belongs to the blocked leg. A real turn away from that leg
        // must not carry a vertical escape into the new corridor. Compare with
        // the original heading so that several smaller turns also release it.
        if(side!=0 && Vector2.Dot(escapeHeading,direction)<=0)Reset();
        // The global/local corridor has already selected a side of the obstacle.
        // Track the velocity that keeps the hull in it, including lateral braking.
        Vector2 desired=corridorVelocity.GetValueOrDefault();
        bool tracking=corridorVelocity.HasValue && GeometrySweep.Finite(desired) &&
            desired.LengthSquared()>.01f && Vector2.Dot(desired,direction)>0;
        // Validate the same deceleration profile used by the final hold.
        // A rejected approach must still leave the other safe options open.
        Vector2 full = approachStand ? PositionKeeper.Command(model,state,state.Position+routeOffset,approach:true,current:flow)
            : RouteFollower.Command(model, state, routeOffset,1,corridorVelocity,flow);
        Vector2 original=full;
        bool sustain=tracking && !finalTarget && !approachStand &&
            RouteFollower.SustainThroughLeg(model,state,routeOffset,desired);
        if(sustain)full.X=MathF.CopySign(100,desired.X);
        Span<Candidate> candidates = stackalloc Candidate[25];
        candidates[0] = new(full, PlannerMode.Cruise, 0);
        candidates[1] = new(RouteFollower.Command(model, state, routeOffset, .65f,corridorVelocity,flow), PlannerMode.Slow, 0);
        candidates[2] = new(RouteFollower.Command(model, state, routeOffset, .30f,corridorVelocity,flow), PlannerMode.Slow, 0);
        candidates[3] = new(RouteFollower.Command(model, state, routeOffset, .10f,corridorVelocity,flow), PlannerMode.Slow, 0);
        // Near a corner the speed caps above can produce identical controls.
        // Also consider braking one axis while continuing along the other.
        candidates[4] = new(new(full.X,brake.Y),PlannerMode.Slow,0);
        candidates[5] = new(new(brake.X,full.Y),PlannerMode.Slow,0);
        candidates[6] = new(RouteFollower.Command(model,state,new Vector2(MathF.Sign(routeOffset.X)*20,30),current:flow), PlannerMode.DetourAbove, 1);
        candidates[7] = new(RouteFollower.Command(model,state,new Vector2(MathF.Sign(routeOffset.X)*20,-30),current:flow), PlannerMode.DetourBelow, -1);
        candidates[8] = new(RouteFollower.Command(model,state,new Vector2(0,30),current:flow), PlannerMode.DetourAbove, 1);
        candidates[9] = new(RouteFollower.Command(model,state,new Vector2(0,-30),current:flow), PlannerMode.DetourBelow, -1);
        candidates[10] = new(brake, PlannerMode.Brake, 0);
        var lateral=EscapeNormal(direction,side==0?direction:escapeHeading)*25;
        candidates[11] = new(RouteFollower.Command(model,state,lateral,current:flow),PlannerMode.DetourAbove,1);
        candidates[12] = new(RouteFollower.Command(model,state,-lateral,current:flow),PlannerMode.DetourBelow,-1);
        candidates[13] = new(RouteFollower.Command(model,state,routeOffset+lateral,current:flow),PlannerMode.DetourAbove,1);
        candidates[14] = new(RouteFollower.Command(model,state,routeOffset-lateral,current:flow),PlannerMode.DetourBelow,-1);
        // A reduced vertical correction may fit the corridor while the
        // corresponding speed scale reverses the engine. Compare that same
        // ballast demand at route thrust, with its own swept stopping path.
        int candidateCount=15;
        if(sustain)candidates[candidateCount++]=new(original,PlannerMode.Slow,0);
        if(tracking && !finalTarget && !approachStand && full.X*direction.X>0 && state.Velocity.X*direction.X>0)
        {
            for(int i=1;i<=3;i++)
                if(candidates[i].Command.X*full.X<0)
                    candidates[candidateCount++]=new(new(full.X,candidates[i].Command.Y),PlannerMode.Slow,0);
        }
        // Braking into a confined stand can require a small change of depth:
        // level braking reaches the structure, full lift reaches the ceiling.
        // Preserve the full reverse command and test the intermediate impulses
        // with exactly the same sweep and stopping proof as every other move.
        else if(approachStand && threats.IsEmpty && full.X==brake.X && Math.Abs(brake.X)==100 &&
            brake.X*state.Velocity.X<0)
            for(int i=1;i<=4;i++)
            {
                var up=new Vector2(brake.X,brake.Y+(100-brake.Y)*(i*.125f));
                var down=new Vector2(brake.X,brake.Y+(-100-brake.Y)*(i*.125f));
                candidates[candidateCount++]=new(up,PlannerMode.DetourAbove,1);
                candidates[candidateCount++]=new(down,PlannerMode.DetourBelow,-1);
            }
        // A conflict on the stopping tail can need a small change of depth
        // without any change of thrust. Full vertical detours can overshoot
        // the next planning cycle, then demand an opposite correction.
        int depthStart=candidateCount;
        if(tracking && !finalTarget && !approachStand && threats.IsEmpty && Math.Abs(direction.X)>Math.Abs(direction.Y))
            for(float fraction=.125f;fraction<=.5f;fraction*=2)
            {
                candidates[candidateCount++]=new(new(full.X,full.Y+(100-full.Y)*fraction),PlannerMode.DetourAbove,1);
                candidates[candidateCount++]=new(new(full.X,full.Y+(-100-full.Y)*fraction),PlannerMode.DetourBelow,-1);
            }
        candidates=candidates[..candidateCount];
        // Try the route/committed side first: a bounded slice must not spend its
        // budget on an upward diversion before checking the downward passage.
        int preferredSide=side!=0 && sideAge<3?side:Math.Sign(routeOffset.Y);
        if(preferredSide<0)
        {
            (candidates[6],candidates[7])=(candidates[7],candidates[6]);
            (candidates[8],candidates[9])=(candidates[9],candidates[8]);
        }
        Span<int> order=stackalloc int[candidates.Length];int orderCount=0;
        order[orderCount++]=0;
        // Compare optional alternatives in successive slices. Recheck the chosen
        // control first against the LIVE scene; a cached score is never a proof.
        int retainedIndex=-1;
        if(retained is Candidate previous && Vector2.Dot(retainedDirection,direction)>.95f)
        {
            float nearest=float.PositiveInfinity;
            for(int i=1;i<candidates.Length;i++)
                if(candidates[i].Mode==previous.Mode && candidates[i].Side==previous.Side)
                {
                    float difference=Vector2.DistanceSquared(previous.Command,candidates[i].Command);
                    if(difference<nearest){nearest=difference;retainedIndex=i;}
                }
            if(retainedIndex>=0)order[orderCount++]=retainedIndex;
        }
        for(int i=0;i<candidates.Length-1;i++)
        {
            int at=1+(nextCandidate-1+i)%(candidates.Length-1);
            if(at!=retainedIndex)order[orderCount++]=at;
        }
        // If only cruise and the retained escape fit, the same pair can
        // monopolize every update. Give the next alternative one comparison
        // with the freshly proven escape. Cruise leads again next update.
        bool rotate=compareAlternative && retainedIndex>0 && !threats.IsEmpty;
        compareAlternative=false;
        if(rotate)(order[0],order[1],order[2])=(order[1],order[2],order[0]);
        bool advanced=false;
        int checks = 0, evaluated = 0;
        bool limited = false;
        float bestScore = float.NegativeInfinity;
        Candidate best = candidates[10];
        Candidate committed = candidates[10];
        float committedScore = float.NegativeInfinity;
        bool committedSafe = false;
        bool found = false;
        float trackedExposure=float.PositiveInfinity;
        bool directClear = false, crossing = rotate;
        float clearWindow=tracking?.4f:1;
        var utility=new ManeuverUtility(direction,desired,
            tracking ? Math.Max(RouteFollower.EngineReaction,RouteFollower.BallastResponse(model)) : 0,side,sideAge);
        Span<Vector3> planes=stackalloc Vector3[threats.IsEmpty?0:hull.Length];
        var contacts=threats.IsEmpty?default:new PlannerContacts(hull,planes);
        // A small fixed candidate set is deliberately used instead of an unbounded local search.
        for(int position=0;position<orderCount;position++)
        {
            if(Stopwatch.GetTimestamp()>=deadline){limited=true;break;}
            int candidateIndex=order[position];
            var candidate=candidates[candidateIndex];
            if(candidateIndex>=depthStart && (DirectConflict.Seconds<CommandSeconds ||
                DirectConflict.Reason is not (ForecastFailure.MovingIce or ForecastFailure.Solid or ForecastFailure.MovingSolid)))continue;
            // Identical commands still retain their distinct side/commitment
            // semantics. Reuse only observations with the same side and mode.
            bool duplicate=false;
            for(int prior=0;prior<evaluated;prior++)
                if(candidates[order[prior]].Side==candidate.Side &&
                    (candidates[order[prior]].Mode==candidate.Mode||candidates[order[prior]].Mode==PlannerMode.Cruise&&candidate.Mode==PlannerMode.Slow)&&
                    Vector2.DistanceSquared(candidates[order[prior]].Command,candidate.Command)<1e-8f)
                {duplicate=true;break;}
            if(candidateIndex>0 && candidateIndex!=retainedIndex)
            {
                nextCandidate=candidateIndex%(candidates.Length-1)+1;
                advanced=true;
            }
            if(duplicate)continue;
            // Only the evaluated prefix is eligible for deduplication.
            // Never let a deferred command mask a later candidate.
            order[evaluated++]=candidateIndex;
            bool safe = Evaluate(model, state, hull, terrain, forecasts, hullMin, hullMax, candidate.Command, direction, distance,
                finalTarget, deadline, ref checks, threats, contacts, currents, out Vector2 advance, out Vector2 velocity, out float risk, out bool exhausted,
                out ForecastFailure reason,out int failedStep,out Vector2 rejectedAt);
            if(!safe)
            {
                Rejected++;
                if(candidateIndex==0)
                    DirectConflict=new(exhausted?ForecastFailure.Budget:reason,failedStep*StepSeconds,
                        Vector2.Distance(state.Position,rejectedAt));
            }
            limited |= exhausted;
            if (exhausted) break;
            if (!safe) continue;
            float preference=preferredClearance>0 || routePenalty!=null?
                RouteComfort.Penalty(hull,obstacles,state.Position,state.Position+advance,preferredClearance,routePenalty,geometry):0;
            if(!float.IsFinite(preference) || preference<0 || !float.IsFinite(risk) || risk<0)continue;
            // Inside a tracked corridor a soft cost can be common to every
            // course. Only leave a safe heading if the detour actually reduces
            // that exposure. A failed sweep or a crossing never takes this path.
            if(candidateIndex==0 && tracking && threats.IsEmpty && risk==0 && preference>=.01f)
                trackedExposure=preference;
            if(candidate.Side!=0 && preference>=trackedExposure-.01f)continue;
            if (candidate.Mode == PlannerMode.Cruise && risk == 0 && preference<.01f)
            {
                directClear = true;
                // A passed contact cannot justify another turn toward its
                // previous location once the full stopping path is clear.
                if (side == 0 || passing || clearAge + elapsed >= clearWindow)
                {
                    side = 0; sideAge = 0; passing=false;clearAge += elapsed;
                    retained=candidate;retainedDirection=direction;nextCandidate=1;
                    return new(candidate.Command, candidate.Mode, true, evaluated, checks, false);
                }
            }
            if(candidateIndex==0)crossing=risk>0;
            float score=utility.Score(candidate.Mode,candidate.Side,advance,velocity,risk,preference,crossing);
            if(!float.IsFinite(score))continue;
            if (candidate.Side != 0 && candidate.Side == side && risk==0 && score > committedScore)
            { committed = candidate; committedSafe = true; committedScore = score; }
            // Slow pumps can produce identical trajectories at several signal
            // levels. Prefer the least change from the original route command.
            if (!found || score > bestScore || candidateIndex>=depthStart && candidate.Side==best.Side &&
                score==bestScore && Vector2.DistanceSquared(candidate.Command,full)<Vector2.DistanceSquared(best.Command,full))
            { found = true; bestScore = score; best = candidate; }
        }
        clearAge = directClear ? clearAge + elapsed : 0;
        if (directClear && (side == 0 || clearAge >= clearWindow))
        {
            // A safe full-speed forecast takes priority over speculative detours.
            best = candidates[0]; found = true;
            side = 0; sideAge = 0;
        }
        else if (directClear && tracking && best.Side!=side)
        {
            // A clear corridor wins immediately if the previous detour no
            // longer competes or has become unsafe. Drop its stale commitment.
            best=candidates[0]; side = 0; sideAge = 0;
        }
        else if (directClear && !tracking && committedSafe && sideAge < 3)
        {
            // Debounce a brief view through the original obstruction. When the
            // route is still obstructed the scorer already charges for changing
            // sides. Never overrule a better verified escape a second time.
            best = committed; found = true;
        }
        if (!found) return new(brake, PlannerMode.Brake, false, evaluated, checks, limited);
        if (best.Side != 0 && best.Side != side)
        {
            side = best.Side;
            sideAge = 0;
            escapeHeading=direction;
        }
        passing=crossing;
        compareAlternative=limited && !rotate && crossing && !advanced && retainedIndex>0 && best==candidates[retainedIndex];
        retained=best;retainedDirection=direction;
        return new(best.Command, best.Mode, true, evaluated, checks, limited)
            { AvoidingCrossing=crossing && best.Mode!=PlannerMode.Cruise };
    }

    private static bool Evaluate(PhysicsModel model, PhysicsState initial, ReadOnlySpan<Vector2> hull,
        GeometryIndex geometry, ReadOnlySpan<IceForecast> forecasts, Vector2 hullMin, Vector2 hullMax,
        Vector2 command, Vector2 direction, float distance,
        bool finalTarget, long deadline, ref int checks, ReadOnlySpan<CreatureThreat> threats, PlannerContacts contacts, ReadOnlySpan<RouteFlow> currents,
        out Vector2 advance, out Vector2 velocity, out float risk, out bool exhausted,
        out ForecastFailure reason,out int failedStep,out Vector2 rejectedAt)
    {
        reason=ForecastFailure.Invalid;failedStep=0;rejectedAt=initial.Position;
        advance = velocity = Vector2.Zero; risk = 0; exhausted = false;
        Span<Vector2> path=stackalloc Vector2[threats.IsEmpty?0:1+(int)(PlannerContacts.Horizon/StepSeconds)];
        int points=1;
        bool stopping=false;
        var transit=initial;
        if(!path.IsEmpty)path[0]=initial.Position;
        PhysicsState current = initial;
        int quietSteps = 0;
        for (int step = 0; step < MaxForecastSteps; step++)
        {
            failedStep=step;
            rejectedAt=current.Position;
            if (Stopwatch.GetTimestamp() >= deadline) { exhausted = true; return false; }
            float time = step * StepSeconds;
            // Both the impulse and the stopping tail can enter or leave a current.
            Vector2 flow = RouteFlow.Sample(currents,current.Position);
            Vector2 action = time < CommandSeconds ? command : PhysicsPredictor.BrakeCommand(model, current,flow);
            PhysicsState next = PhysicsPredictor.Step(model, current, action, StepSeconds,flow);
            if (!next.IsFinite) return false;
            float margin=Clearance+(next.Velocity-current.Velocity).Length()*StepSeconds*.125f;
            foreach (ObstacleEdge obstacle in geometry.Query(hull,current.Position,next.Position,time,StepSeconds,margin))
            {
                if (++checks > MaxEdgeChecks) { exhausted = true; return false; }
                if (!GeometrySweep.SafeMotion(hull, current.Position, next.Position,
                        obstacle, time, StepSeconds,
                        margin))
                {
                    reason=obstacle.QueryBoundary?ForecastFailure.Boundary:obstacle.DockingFixture?ForecastFailure.Dock:
                        obstacle.ShipOnly?ForecastFailure.ShipOnly:obstacle.Velocity!=Vector2.Zero?ForecastFailure.MovingSolid:ForecastFailure.Solid;
                    return false;
                }
            }
            foreach(var ice in forecasts)
                if(!ice.ClearStep(hull,hullMin,hullMax,current.Position,next.Position,step,ref checks,MaxEdgeChecks))
                {
                    reason=ForecastFailure.MovingIce;
                    exhausted=checks>MaxEdgeChecks;
                    return false;
                }
            if (finalTarget && Vector2.Dot(next.Position - initial.Position, direction) > distance + .25f)
            {reason=ForecastFailure.Overshoot;return false;}
            current = next;
            if (time + StepSeconds <= CommandSeconds)
            {
                advance = current.Position - initial.Position;
                velocity = current.Velocity;
            }
            if(points<path.Length)
            {
                // Use the available stopping forecast for actual deceleration.
                // For a continuing manoeuvre predict its own thrust, keeping
                // this optional forecast separate from the hard braking proof.
                if(time==CommandSeconds)
                    stopping=Vector2.Dot(velocity,initial.Velocity)<initial.Velocity.LengthSquared() &&
                        Vector2.Dot(command,initial.Velocity)<0;
                transit=time<CommandSeconds || stopping ? current : PhysicsPredictor.Step(model,transit,command,StepSeconds,
                    RouteFlow.Sample(currents,transit.Position));
                if(!transit.IsFinite)transit=current;
                path[points++]=transit.Position;
            }
            if (time >= CommandSeconds)
            {
                quietSteps = current.Velocity.LengthSquared() < .0225f ? quietSteps + 1 : 0;
                if (quietSteps >= 5)
                {
                    if(!path.IsEmpty)risk=contacts.Risk(threats,path[..points],StepSeconds,transit.Velocity,initial.Velocity);
                    return true;
                }
            }
        }
        // A finite empty forecast is not evidence that an unarrestable trajectory is safe.
        reason=ForecastFailure.NoStop;
        return false;
    }

    private readonly record struct Candidate(Vector2 Command, PlannerMode Mode, int Side);
}
