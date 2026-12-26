using System.Diagnostics;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal readonly record struct IceCorridorDecision(bool HasPassage, Vector2 Command, int[] PassableWalls,
    bool BudgetLimited, bool ComparisonComplete, int BlockerId)
{
    // A clearance proof for a wall astern is not a reason to take over steering.
    internal bool GuidesCourse=>HasPassage && BlockerId!=0;
    internal Vector2 IntendedCommand { get; init; }
}

// Only an active local turn can contest the first long-range decision.
// On the second consecutive proof let the navigator take over the turn.
internal readonly record struct IceTurn(Vector2 Leg, Vector2 Demand, Vector2 LastOutput, IceCorridorDecision Previous)
{
    internal bool Continues(Vector2 velocity,Vector2 proposal,int blocker)
    {
        if(blocker==0 || !PhysicsPredictor.Finite(Leg) || Leg.LengthSquared()<1 ||
            Vector2.Dot(Leg,velocity)<=0 || !PhysicsPredictor.Finite(Demand) ||
            Math.Abs(Demand.X)>100 || Math.Abs(Demand.Y)>100)return false;
        var prior=Previous.GuidesCourse && Previous.BlockerId==blocker?Previous.IntendedCommand:default;
        static bool Changes(float next,float demand,float last,float prior)=>
            next*demand<0 && demand*last>0 && prior*next<=0;
        return Changes(proposal.X,Demand.X,LastOutput.X,prior.X) ||
               Changes(proposal.Y,Demand.Y,LastOutput.Y,prior.Y);
    }
}

// A passage is a feedback trajectory past the trailing edge, followed by a complete
// stop. A safe short pulse is deliberately insufficient evidence to cancel gunfire.
// Comparisons can span frames; the selected trajectory and its first command are
// checked against the current scene before they can be used.
internal sealed class IceCorridorNavigator
{
    private const float Step = .25f;
    private const int Steps = 240;
    private sealed record Lane(int Side, float Offset, Vector2[]? Points = null, Vector2 Start = default);
    private readonly record struct Proof(bool Safe, bool Unknown, float Cost, Vector2 Command, int[] Passed);
    private Lane[] lanes = [];
    private Proof[] proofs = [];
    private int candidate, tick, hash, blocker;
    private int horizon=Steps;
    private float age, length, end, distance, travelled;
    private Vector2 origin, axis, tangent;
    private PhysicsSnapshot snapshot;
    private PhysicsState predicted;
    private Vector2[] hull = [];
    private Vector2[] returnRoute = [];
    private ObstacleEdge[] terrain = [];
    private MovingIceBody[] ice = [];
    private IceForecast[] forecast = [];
    private GeometryIndex terrainGeometry=GeometryIndex.Get([]);
    private IEnumerator<int>? preparation;
    private int[] required = [];
    private bool braking, evidenceLimited;
    private Lane? committed;
    private bool Complete => candidate >= lanes.Length;
    internal int SelectedSide=>committed?.Side??0;

    internal void Reset()
    {
        preparation?.Dispose();preparation=null;
        lanes = []; proofs = []; candidate = tick = blocker = 0; age = 0;
        committed = null; evidenceLimited = false;
    }

    // Centre-based query radius. The front support is included so the minimum
    // preview is 100 metres from the bow, rather than 100 metres from the helm.
    internal static float RequiredDistance(PhysicsSnapshot current, Vector2[] shape, Vector2 route)
    {
        if (!current.Model.CanPredict || !PhysicsPredictor.Finite(route)) return 120;
        var forward = route.LengthSquared() > .01f ? Vector2.Normalize(route) : Vector2.UnitX;
        float front = 0;
        foreach (var p in shape) front = Math.Max(front, Vector2.Dot(p, forward));
        float speed = Math.Max(current.State.Velocity.Length(), current.Model.MaximumHorizontalSpeed * .75f);
        float lag = Math.Clamp(current.Model.FillSeconds * .5f, 1, 12);
        float acceleration = current.Model.HorizontalForce / current.Model.Mass;
        float stopping = speed * speed / Math.Max(.2f, acceleration * 2);
        return Math.Clamp(front + Math.Max(100, speed * (lag + 6) + stopping), 100, 320);
    }

    internal IceCorridorDecision Update(PhysicsSnapshot current, Vector2[] shape, ReadOnlySpan<ObstacleEdge> obstacles,
        MovingIceBody[] bodies, Vector2 route, float elapsed, float budgetMilliseconds = 2, Vector2[]? routePath = null,
        Vector2[]? localPath = null, Func<Vector2,Vector2>? currentAt=null, IceTurn turn=default)
    {
        var brake = PhysicsPredictor.BrakeCommand(current.Model, current.State);
        if (!current.Model.CanPredict || !current.State.IsFinite || shape.Length < 3 ||
            !PhysicsPredictor.Finite(route) || route.LengthSquared() < 25 || !(budgetMilliseconds > 0))
            return new(false, brake, [], true, false, 0);
        if (bodies.Length == 0) { Reset(); return new(false, brake, [], false, true, 0); }
        long deadline = float.IsFinite(budgetMilliseconds)
            ? Stopwatch.GetTimestamp() + (long)(budgetMilliseconds * Stopwatch.Frequency / 1000) : long.MaxValue;
        age += Math.Clamp(elapsed, 0, .5f);
        var forward = Vector2.Normalize(route);
        int scene = SceneHash(shape, obstacles, bodies,out bool moving);
        bool shifted = shape.Length!=hull.Length || shape.Where((p,i)=>i<hull.Length&&Vector2.DistanceSquared(p,hull[i])>.01f).Any();
        if (lanes.Length > 0)
            foreach (var body in bodies)
            {
                int old = Array.FindIndex(ice, b => b.Id == body.Id);
                int at = Math.Clamp((int)(age / Step), 0, horizon);
                if (old < 0 || Vector2.DistanceSquared(body.Position, forecast[old].At(at)) > 4 || body.Edges.Length!=ice[old].Edges.Length) { shifted = true; break; }
                for(int i=0;i<body.Edges.Length;i++)
                    if(Vector2.DistanceSquared(body.Edges[i].A-body.Position,ice[old].Edges[i].A-ice[old].Position)>.01f ||
                        Vector2.DistanceSquared(body.Edges[i].B-body.Position,ice[old].Edges[i].B-ice[old].Position)>.01f){shifted=true;break;}
            }
        if (lanes.Length == 0 && preparation==null || scene != hash || shifted || RouteTurnsChanged(routePath) || current.Model.ForecastChanged(snapshot.Model) || age > (preparation!=null?8:Complete ? 1 : 4) ||
            preparation==null && Complete&&!proofs.Any(p=>p.Safe) ||
            Vector2.Dot(axis, forward) < .97f || Vector2.Distance(current.State.Position, origin) > Math.Max(15, current.Model.MaximumHorizontalSpeed * 4) ||
            Math.Abs(route.Length() - (length - Vector2.Dot(current.State.Position - origin, axis))) > 10)
            Prepare(current, shape, obstacles.ToArray(), bodies, route, scene, routePath, localPath);
        long comparisonDeadline=deadline==long.MaxValue?deadline:deadline-(long)(Math.Min(1.3f,budgetMilliseconds*.6f)*Stopwatch.Frequency/1000);
        while(preparation!=null && Stopwatch.GetTimestamp()<comparisonDeadline)
        {
            if(!preparation.MoveNext()){preparation.Dispose();preparation=null;break;}
        }
        if(preparation!=null)return new(false,brake,[],true,false,blocker);
        if (lanes.Length == 0) return new(false, brake, [], evidenceLimited, !evidenceLimited, blocker);
        int work = 0;
        // Fixed work cap in addition to the wall-clock budget keeps a cheap scene
        // from doing unbounded optional work in one native update.
        while (!Complete && work++ < 128 && Stopwatch.GetTimestamp() < comparisonDeadline) Advance(currentAt);
        int best = -1;
        for (int i = 0; i < candidate; ++i)
            if (proofs[i].Safe && (best < 0 || proofs[i].Cost < proofs[best].Cost)) best = i;
        bool stale=Vector2.DistanceSquared(current.State.Position,snapshot.State.Position)>.0025f || Vector2.DistanceSquared(current.State.Velocity,snapshot.State.Velocity)>.0025f ||
            age>.001f&&moving;
        if (best < 0) return new(false, brake, [], !Complete || evidenceLimited || stale, Complete && !evidenceLimited && !stale, blocker);
        int same = committed == null ? -1 : Array.FindIndex(lanes, l => SameLane(l, committed));
        if (same >= 0 && same < candidate && proofs[same].Safe && proofs[same].Cost <= proofs[best].Cost * 1.18f + .5f) best = same;
        // Never apply stale comparison scores as a physical proof. Re-run the
        // complete chosen corridor from the actual state and current ice transforms.
        var liveForecast = new IceForecast[bodies.Length];
        for(int i=0;i<bodies.Length;i++)
        {
            if(Stopwatch.GetTimestamp()>=deadline)return new(false,brake,[],true,false,blocker);
            liveForecast[i]=Forecast(bodies[i],horizon);
        }
        int selected=best;
        ReadOnlySpan<Vector2> liveRoute = routePath is { Length: >0 }
            ? routePath.AsSpan(0,Math.Min(routePath.Length,IceRouteContinuation.MaximumPoints)) : [current.State.Position + route];
        var live = Validate(current, shape, obstacles, bodies, liveForecast, lanes[selected], liveRoute, deadline,currentAt);
        if (!live.Safe && !live.Unknown)
        {
            // A stale attractive comparison must not survive a failed live proof.
            proofs[selected]=proofs[selected] with{Safe=false};
            if(same>=0 && same!=selected)
            {
                selected=same;
                live=Validate(current,shape,obstacles,bodies,liveForecast,lanes[selected],liveRoute,deadline,currentAt);
            }
        }
        if (!live.Safe)
        {
            if(!live.Unknown)proofs[selected]=proofs[selected] with{Safe=false};
            return new(false, brake, [], true, false, blocker);
        }
        // Independent fail-safe: if the next update never arrives, one second of
        // this exact command followed by braking still has to be safe and stop.
        var pulse = Pulse(current, shape, obstacles, bodies, liveForecast, live.Command, deadline,currentAt);
        if (!pulse.Safe) return new(false, brake, [], true, false, blocker);
        var proposal=live.Command;
        if(turn.Continues(current.State.Velocity,proposal,blocker))
        {
            // A comparison can restart on every power fluctuation. Avoid
            // a single reversed pulse only after proving the whole turn,
            // rejoin and stop with the local command as its first step.
            // Keep the original proof on any conflict or deadline.
            var alternative=Validate(current,shape,obstacles,bodies,liveForecast,lanes[selected],liveRoute,deadline,currentAt,turn.Demand);
            if(alternative.Safe && alternative.Command==turn.Demand &&
                Pulse(current,shape,obstacles,bodies,liveForecast,turn.Demand,deadline,currentAt).Safe)
                live=alternative;
        }
        committed = lanes[selected];
        return new IceCorridorDecision(true, live.Command, live.Passed, !Complete || evidenceLimited, Complete && !evidenceLimited, blocker)
            { IntendedCommand=proposal };
    }

    private bool RouteTurnsChanged(Vector2[]? path)
    {
        int count = Math.Min(path?.Length ?? 0,IceRouteContinuation.MaximumPoints);
        if (Math.Max(1,count) != returnRoute.Length) return true;
        // Interior waypoints identify the branch. The clipped final point
        // normally advances each update while the submarine follows it.
        for (int i=0;i<count-1;i++)
            if (Vector2.DistanceSquared(path![i],returnRoute[i])>1) return true;
        return false;
    }

    private static int SceneHash(Vector2[] shape, ReadOnlySpan<ObstacleEdge> obstacles, MovingIceBody[] bodies,out bool moving)
    {
        int result = shape.Length, edges = 0;
        // Translating vessels are validated against their live positions below.
        // Their world transform is not a reason to abandon every unfinished ice
        // comparison. Static geometry and dynamic edge count still invalidate it.
        int dynamicEdges=0;
        foreach (var e in obstacles)
            if(!e.QueryBoundary)
            {
                if(e.Velocity.LengthSquared()>.000001f)dynamicEdges++;
                else edges=unchecked(edges+e.GetHashCode());
            }
        result = unchecked(result * 31 + edges);
        result = unchecked(result * 31 + dynamicEdges);
        moving=dynamicEdges!=0;
        foreach (var b in bodies.OrderBy(b => b.Id))
        {
            result = unchecked(result * 31 + b.Id);
            // Local vertices are compared with a physical tolerance in Update;
            // float32 subtraction at large world positions must not restart work.
            result=unchecked(result*31+b.Edges.Length);
        }
        return result;
    }

    private void Prepare(PhysicsSnapshot current, Vector2[] shape, ObstacleEdge[] obstacles, MovingIceBody[] bodies, Vector2 route, int scene, Vector2[]? routePath, Vector2[]? localPath)
    {
        preparation?.Dispose();lanes=[];proofs=[];candidate=0;
        preparation=PrepareSteps(current,shape,obstacles,bodies,route,scene,routePath,localPath);
        // Establish the snapshot before yielding. Otherwise a short update may
        // expire before MoveNext and invalidate the same unstarted job forever.
        if(!preparation.MoveNext()){preparation.Dispose();preparation=null;}
    }

    private IEnumerator<int> PrepareSteps(PhysicsSnapshot current, Vector2[] shape, ObstacleEdge[] obstacles, MovingIceBody[] bodies, Vector2 route, int scene, Vector2[]? routePath, Vector2[]? localPath)
    {
        var prior = committed;
        var oldAxis = axis;
        var priorLanePoint = origin + tangent * (prior?.Offset ?? 0);
        snapshot = current; hull = shape.ToArray(); terrain = obstacles; terrainGeometry=GeometryIndex.Get(obstacles); ice = bodies;
        hash = scene; age = 0; candidate = 0; evidenceLimited = false;
        origin = current.State.Position; axis = Vector2.Normalize(route); tangent = new(-axis.Y, axis.X);
        returnRoute = routePath is { Length: >0 } ? routePath.Take(IceRouteContinuation.MaximumPoints).ToArray() : [origin + route];
        length = route.Length(); distance = Math.Min(length, RequiredDistance(current, hull, route));
        float response=Math.Clamp(current.Model.FillSeconds,1,12);
        float acceleration=current.Model.HorizontalForce/current.Model.Mass;
        float maximum=current.Model.MaximumHorizontalSpeed;
        float kinetic=Math.Max(Math.Max(0,maximum-Math.Abs(current.State.Velocity.X)),maximum*.5f)/Math.Max(.01f,acceleration);
        float hullLength=shape.Max(p=>Vector2.Dot(p,axis))-shape.Min(p=>Vector2.Dot(p,axis));
        // Forecast only the time needed for this bounded preview and its stopping
        // tail. The 60-second hard limit is not 60 seconds of work for every body.
        horizon=Math.Clamp((int)MathF.Ceiling(((distance+hullLength)/Math.Max(1,maximum*.8f)+response*1.5f+kinetic+8)/Step),80,Steps);
        // A bent route covers more distance than its endpoint chord. Keep the
        // same hard forecast cap, but give curved candidates their full time
        // envelope instead of timing them as a straight 100m pulse.
        float Arc(Vector2[]? points)
        {
            float total=0;var from=origin;
            if(points!=null)foreach(var point in points){total+=Vector2.Distance(from,point);from=point;}
            return total;
        }
        if(Math.Max(Arc(routePath),Arc(localPath))>length*1.05f)horizon=Steps;
        forecast=bodies.Select(b=>Forecast(b,horizon)).ToArray();
        float front = float.NegativeInfinity, rear = float.PositiveInfinity;
        float sideLow = float.PositiveInfinity, sideHigh = float.NegativeInfinity;
        foreach (var p in hull)
        {
            front = Math.Max(front, Vector2.Dot(p, axis)); rear = Math.Min(rear, Vector2.Dot(p, axis));
            sideLow = Math.Min(sideLow, Vector2.Dot(p, tangent)); sideHigh = Math.Max(sideHigh, Vector2.Dot(p, tangent));
        }
        float above = float.NegativeInfinity, below = float.PositiveInfinity, groupAbove = above, groupBelow = below;
        float farthest = 0, first = float.PositiveInfinity, optionalEnd=0;
        int optionalId=0;
        var targets = new List<int>();
        blocker = 0;
        for (int n = 0; n < bodies.Length; ++n)
        {
            yield return 0; // One body seed per resumable unit of optional work.
            var body = bodies[n];
            float min = float.PositiveInfinity, max = float.NegativeInfinity, top = float.NegativeInfinity, bottom = float.PositiveInfinity;
            float estimate = Math.Clamp(Vector2.Dot(body.Position - origin, axis) / Math.Max(3, current.Model.MaximumHorizontalSpeed * .8f), 0, 45);
            int begin = Math.Clamp((int)((estimate - 2) / Step), 0, horizon), finish = Math.Clamp((int)((estimate + 2) / Step), 0, horizon);
            for (int at = begin; at <= finish; at += 4)
                foreach (var edge in body.Edges) for(int vertexIndex=0;vertexIndex<2;vertexIndex++)
                {
                    var vertex=vertexIndex==0?edge.A:edge.B;
                    var p = vertex + forecast[n].At(at) - body.Position - origin;
                    min = Math.Min(min, Vector2.Dot(p, axis)); max = Math.Max(max, Vector2.Dot(p, axis));
                    top = Math.Max(top, Vector2.Dot(p, tangent)); bottom = Math.Min(bottom, Vector2.Dot(p, tangent));
                }
            // Retained fire tasks can remain in range behind or far to the side.
            // They still need a fresh whole-scene proof, but must not disappear
            // merely because the forward preview radius became smaller.
            bool behind=max<rear-2;
            if (!behind && min > distance) continue;
            bool crossesRoute=bottom <= sideHigh + 3 && top >= sideLow - 3;
            // Only nearby forward neighbours can enlarge a bypass. All bodies
            // (including the ones astern) still participate in every sweep.
            float span=sideHigh-sideLow+5;
            if(!behind && bottom<=sideHigh+span && top>=sideLow-span)
            {
                groupAbove=Math.Max(groupAbove,top);groupBelow=Math.Min(groupBelow,bottom);
            }
            if(crossesRoute || behind)
            {
                targets.Add(body.Id);farthest=Math.Max(farthest,max);
            }
            else if(max-rear+5<length-1 && max>optionalEnd){optionalEnd=max;optionalId=body.Id;}
            if (crossesRoute && max>=rear-2)
            {
                above = Math.Max(above, top); below = Math.Min(below, bottom);
                // Tied faces have identical urgency; retain one owner across
                // native collection reordering and cooperative search slices.
                if (min < first || min == first && body.Id < blocker) { first = min; blocker = body.Id; }
            }
        }
        if(targets.Count==0 && optionalId!=0){targets.Add(optionalId);farthest=optionalEnd;}
        if(targets.Count==0){lanes=[];proofs=[];yield break;}
        end = farthest - rear + 5;
        required=targets.ToArray();
        if (end >= length - 1) { lanes = []; proofs = []; evidenceLimited = true; yield break; }
        var choices = new List<Lane> { new(0, 0) };
        // Actual route/local geometry supplies bends. It is only a candidate:
        // Advance/Validate still simulate every edge of the whole hull in time.
        if (localPath is { Length: >0 }) choices.Add(new(3,0,localPath.Take(24).ToArray(),origin));
        if (routePath is { Length: >0 }) choices.Add(new(2,0,routePath.Take(24).ToArray(),origin));
        void Add(int side, float offset)
        {
            if (float.IsFinite(offset) && !choices.Any(l => l.Points==null && Math.Abs(l.Offset - offset) < 1)) choices.Add(new(side, offset));
        }
        // Close lanes precede the large envelopes of a dispersed group.
        // A failed narrow candidate does not waive the exact live proof.
        foreach(float offset in new[]{5f,10f,15f,25f,40f}) { Add(1,offset);Add(-1,-offset); }
        if (float.IsFinite(above))
        {
            Add(1, above - sideLow + 5); Add(-1, below - sideHigh - 5);
            Add(1, above - sideLow + 11); Add(-1, below - sideHigh - 11);
        }
        Add(1, groupAbove - sideLow + 5); Add(-1, groupBelow - sideHigh - 5);
        Add(1, groupAbove - sideLow + 15); Add(-1, groupBelow - sideHigh - 15);
        // Absolute lane is carried across a refresh, rather than re-anchored to
        // the ship and drifting farther sideways at each planning update.
        if (prior != null && blocker!=0 && Vector2.Dot(oldAxis, axis) > .97f)
        {
            committed=prior.Points!=null?choices.Find(l=>l.Side==prior.Side):new(prior.Side,Vector2.Dot(priorLanePoint-origin,tangent));
            // Budgeted comparisons may span several updates. Give the previous lane
            // the first fresh proof before considering a change of side.
            if (committed != null)
            {
                choices.RemoveAll(l => SameLane(l,committed));
                choices.Insert(0,committed);
            }
        }
        else committed=null;
        lanes = choices.ToArray(); proofs = new Proof[lanes.Length]; Begin();
    }

    private void Begin() { predicted = snapshot.State; tick = 0; travelled = 0; braking = false; }
    private Vector2 Command(PhysicsSnapshot current, PhysicsState state, Lane lane,Vector2 flow)
    {
        var goal = lane.Points is {Length:>0} points ? FollowPoint(points, lane.Start, state.Position, current.Model.MaximumHorizontalSpeed) : origin + axis * length + tangent * lane.Offset;
        var offset = goal - state.Position;
        // The ordinary follower settles gently at a waypoint. Here the vertical
        // lane must be reached before a fast-moving bow gets to the obstacle;
        // stronger vertical feedback starts that preparation while X cruises on.
        return RouteFollower.Command(current.Model, state, new(offset.X,offset.Y * 3),current:flow);
    }
    private static bool SameLane(Lane a,Lane b)=>a.Side==b.Side&&Math.Abs(a.Offset-b.Offset)<.01f&&
        (a.Points==null&&b.Points==null || a.Points!=null&&b.Points!=null&&a.Start==b.Start&&a.Points.SequenceEqual(b.Points));

    private Vector2 FollowPoint(Vector2[] points,Vector2 start,Vector2 position,float speed)
    {
        float best=float.PositiveInfinity;int segment=0;
        var from=start;
        for(int i=0;i<points.Length;i++)
        {
            var delta=points[i]-from;
            float t=delta.LengthSquared()>.0001f?Math.Clamp(Vector2.Dot(position-from,delta)/delta.LengthSquared(),0,1):1;
            var at=from+delta*t;float gap=Vector2.DistanceSquared(at,position);
            if(gap<=best){best=gap;segment=i;}
            from=points[i];
        }
        // Reuse the hull-aware route follower: a lookahead across a bend is
        // clipped to visible space instead of steering a chord through its wall.
        return RouteLookahead.Select(points,segment,position,hull,terrain,
            Math.Clamp(speed*8,20,50)).Target;
    }

    // A lateral lane can clear the ice and still stop behind a rock shelf which
    // separates it from the route. Check the connection to the forward route
    // with the same whole hull. Moving obstacles remain time-tested by Safe.
    private static bool CanRejoin(Vector2 position, Vector2 start, ReadOnlySpan<Vector2> path,
        ReadOnlySpan<Vector2> shape, GeometryIndex geometry, float lookahead, out float extraTravel)
    {
        float nearestSquared = float.PositiveInfinity;
        Vector2 closest = start, from = start;
        int segment = 0;
        for (int i = 0; i < path.Length; i++)
        {
            Vector2 delta = path[i] - from;
            float square = delta.LengthSquared();
            float t = square > .0001f ? Math.Clamp(Vector2.Dot(position - from, delta) / square, 0, 1) : 1;
            Vector2 point = from + t * delta;
            float gap = Vector2.DistanceSquared(point, position);
            if (gap < nearestSquared)
            {
                nearestSquared = gap;
                closest = point;
                segment = i;
            }
            from = path[i];
        }
        extraTravel = 0;
        if (nearestSquared < 1) return true;
        // Prefer rejoining on the move. Near a bend the nearest point on the
        // actual route may be reachable even if the longer chord cuts rock.
        Vector2 ahead = closest;
        float remaining = lookahead;
        for (int i = segment; i < path.Length && remaining > 0; i++)
        {
            Vector2 delta = path[i] - ahead;
            float length = delta.Length();
            if (length > remaining) { ahead += delta * (remaining / length); break; }
            ahead = path[i];
            remaining -= length;
        }
        if (ClearConnection(position, ahead, shape, geometry))
        {
            extraTravel = Math.Max(0,Vector2.Distance(position,ahead)-Vector2.Distance(closest,ahead));
            return true;
        }
        extraTravel = MathF.Sqrt(nearestSquared);
        return ahead != closest && ClearConnection(position, closest, shape, geometry);
    }

    private static bool ClearConnection(Vector2 from, Vector2 to, ReadOnlySpan<Vector2> shape, GeometryIndex geometry)
    {
        foreach (var edge in geometry.Query(shape, from, to, clearance: .8f))
            if (edge.Velocity.LengthSquared() <= .000001f && !GeometrySweep.SafeMotion(shape, from, to, edge, 0, 0, .8f))
                return false;
        return true;
    }

    private void Advance(Func<Vector2,Vector2>? currentAt)
    {
        var lane = lanes[candidate];
        if (Vector2.Dot(predicted.Position - origin, axis) >= end) braking = true;
        var flow=currentAt?.Invoke(predicted.Position)??default;
        var command = braking ? PhysicsPredictor.BrakeCommand(snapshot.Model, predicted,flow) : Command(snapshot, predicted, lane,flow);
        var next = PhysicsPredictor.Step(snapshot.Model, predicted, command, Step,flow);
        bool unknown = false;
        bool beyond=Vector2.Dot(next.Position-origin,axis)>length;
        bool safe = next.IsFinite && !beyond && Safe(hull, terrainGeometry, ice, forecast, predicted.Position, next.Position, tick, out unknown);
        travelled += Vector2.Distance(predicted.Position, next.Position); predicted = next; tick++;
        bool stopped = braking && next.Velocity.LengthSquared() < .0225f;
        if (safe && !stopped && tick < horizon) return;
        bool allPassed=stopped&&PassedAll(hull,ice,forecast,next.Position,tick);
        float extraTravel = 0;
        bool connected = safe && allPassed && CanRejoin(next.Position,origin,returnRoute,hull,terrainGeometry,
            Math.Clamp(snapshot.Model.MaximumHorizontalSpeed*4,15,50),out extraTravel);
        bool limited = safe && (!stopped||!allPassed||!connected) || !safe && (unknown||beyond);
        evidenceLimited |= limited;
        proofs[candidate] = new(connected, limited, tick * Step + travelled * .01f + extraTravel / Math.Max(1,snapshot.Model.MaximumHorizontalSpeed),
            Command(snapshot,snapshot.State,lane,currentAt?.Invoke(snapshot.State.Position)??default), []);
        candidate++; if (!Complete) Begin();
    }

    private Proof Validate(PhysicsSnapshot current, Vector2[] shape, ReadOnlySpan<ObstacleEdge> obstacles, MovingIceBody[] bodies,
        IceForecast[] positions, Lane lane, ReadOnlySpan<Vector2> liveRoute, long deadline,Func<Vector2,Vector2>? currentAt,
        Vector2? firstCommand=null)
    {
        var geometry=GeometryIndex.Get(obstacles);
        var state = current.State; bool stop = false; float cost = 0;
        var passed = new HashSet<int>(); Vector2 command=default;
        float rear = shape.Min(p => Vector2.Dot(p, axis));
        for (int i = 0; i < horizon; ++i)
        {
            if (Stopwatch.GetTimestamp() >= deadline) return new(false, true, 0, command, []);
            if (Vector2.Dot(state.Position - origin, axis) >= end) stop = true;
            var flow=currentAt?.Invoke(state.Position)??default;
            var control=stop?PhysicsPredictor.BrakeCommand(current.Model,state,flow):
                i==0 && firstCommand is {} first ? first : Command(current,state,lane,flow);
            if(i==0)command=control;
            var next = PhysicsPredictor.Step(current.Model,state,control,Step,flow);
            bool unknown = false;
            if (Vector2.Dot(next.Position-origin,axis)>length) return new(false,true,0,command,[]);
            if (!next.IsFinite || !Safe(shape, geometry, bodies, positions, state.Position, next.Position, i, out unknown))
                return new(false, unknown, 0, command, []);
            float tail = Vector2.Dot(next.Position - origin, axis) + rear;
            for (int n = 0; n < bodies.Length; ++n)
            {
                if(passed.Contains(bodies[n].Id))continue;
                // All endpoints of a translating body share a forecast. One
                // point still ahead of the tail disproves passage for this step.
                var at=positions[n].At(i+1);
                bool behind=true,inside=false;
                foreach(var edge in bodies[n].Edges)
                {
                    float a=Vector2.Dot(edge.A+at-bodies[n].Position-origin,axis);
                    float b=Vector2.Dot(edge.B+at-bodies[n].Position-origin,axis);
                    if(!(tail>Math.Max(a,b)+2)){behind=false;break;}
                    inside|=Math.Min(a,b)<=distance;
                }
                if(behind && inside)passed.Add(bodies[n].Id);
            }
            cost += Step + Vector2.Distance(state.Position, next.Position) * .01f;
            state = next;
            if (stop && state.Velocity.LengthSquared() < .0225f)
                {
                if (!CanRejoin(state.Position,current.State.Position,liveRoute,shape,geometry,Math.Clamp(current.Model.MaximumHorizontalSpeed*4,15,50),out _))
                    return new(false,true,0,command,[]);
                return new(passed.Count > 0&&PassedAll(shape,bodies,positions,state.Position,i+1), false, cost, command, passed.OrderBy(id => id).ToArray());
            }
        }
        return new(false, true, 0, command, []);
    }

    private static Proof Pulse(PhysicsSnapshot current, Vector2[] shape, ReadOnlySpan<ObstacleEdge> obstacles, MovingIceBody[] bodies,
        IceForecast[] positions, Vector2 command, long deadline,Func<Vector2,Vector2>? currentAt)
    {
        var geometry=GeometryIndex.Get(obstacles);
        var state = current.State;
        int count=positions.Length>0?positions[0].Steps:Steps;
        for (int i = 0; i < count; ++i)
        {
            if (Stopwatch.GetTimestamp() >= deadline) return new(false, true, 0, command, []);
            var flow=currentAt?.Invoke(state.Position)??default;
            var next = PhysicsPredictor.Step(current.Model, state, i < 4 ? command : PhysicsPredictor.BrakeCommand(current.Model, state,flow), Step,flow);
            bool unknown = false;
            if (!next.IsFinite || !Safe(shape, geometry, bodies, positions, state.Position, next.Position, i, out unknown))
                return new(false, unknown, 0, command, []);
            state = next;
            if (i >= 4 && state.Velocity.LengthSquared() < .0225f) return new(true, false, 0, command, []);
        }
        return new(false, true, 0, command, []);
    }

    private static bool Safe(Vector2[] shape, GeometryIndex geometry, MovingIceBody[] bodies, IceForecast[] positions,
        Vector2 from, Vector2 to, int tick, out bool unknown)
    {
        unknown = false;
        Vector2 low=new(float.PositiveInfinity),high=new(float.NegativeInfinity);
        foreach(var vertex in shape){low=Vector2.Min(low,vertex);high=Vector2.Max(high,vertex);}
        var vesselLow=Vector2.Min(from,to)+low;
        var vesselHigh=Vector2.Max(from,to)+high;
        bool Near(ObstacleEdge edge,float time,float margin)
        {
            var a=edge.A+edge.Velocity*time;var b=edge.B+edge.Velocity*time;var move=edge.Velocity*Step;
            var edgeLow=Vector2.Min(Vector2.Min(a,b),Vector2.Min(a+move,b+move))-new Vector2(margin);
            var edgeHigh=Vector2.Max(Vector2.Max(a,b),Vector2.Max(a+move,b+move))+new Vector2(margin);
            return vesselLow.X<=edgeHigh.X&&vesselHigh.X>=edgeLow.X&&vesselLow.Y<=edgeHigh.Y&&vesselHigh.Y>=edgeLow.Y;
        }
        foreach (var edge in geometry.Query(shape,from,to,tick*Step,Step,.8f))
            if (Near(edge,tick*Step,.8f)&&!GeometrySweep.SafeMotion(shape, from, to, edge, tick * Step, Step, .8f))
            { unknown = edge.QueryBoundary; return false; }
        float margin=1+Math.Min(2,tick*Step*.05f);
        var expandedLow=vesselLow-new Vector2(margin);
        var expandedHigh=vesselHigh+new Vector2(margin);
        for (int n = 0; n < bodies.Length; ++n)
        {
            var forecast=positions[n];
            if(!forecast.CouldMeet(expandedLow,expandedHigh,(tick+1)*Step))continue;
            var start=forecast.At(tick);
            var offset=start-bodies[n].Position;
            var velocity=(forecast.At(tick+1)-start)/Step;
            if(!forecast.SweptBoundsOverlap(vesselLow,vesselHigh,offset,velocity*Step,margin))continue;
            foreach (var edge in bodies[n].Edges)
            {
                var moving=new ObstacleEdge(edge.A+offset,edge.B+offset,velocity);
                if (Near(moving,0,margin)&&!GeometrySweep.SafeMotion(shape, from, to, moving, 0, Step, margin)) return false;
            }
        }
        return true;
    }

    private bool PassedAll(Vector2[] shape,MovingIceBody[] bodies,IceForecast[] positions,Vector2 position,int at)
    {
        float tail=Vector2.Dot(position-origin,axis)+shape.Min(p=>Vector2.Dot(p,axis));
        foreach(int id in required)
        {
            int n=Array.FindIndex(bodies,b=>b.Id==id);
            if(n<0)return false;
            foreach(var edge in bodies[n].Edges)
            {
                var offset=positions[n].At(Math.Clamp(at,0,positions[n].Steps))-bodies[n].Position-origin;
                if(tail<=Math.Max(Vector2.Dot(edge.A+offset,axis),Vector2.Dot(edge.B+offset,axis))+2)return false;
            }
        }
        return true;
    }

    private static IceForecast Forecast(MovingIceBody body,int count)=>new(body,count,Step);
}
