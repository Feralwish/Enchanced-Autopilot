using System.Numerics;
using System.Diagnostics;
namespace EnhancedAutopilot.Prototype;

// Commands are virtual [-100,100]; the profile's force cap is applied once on publication.
internal sealed class CommandSmoother
{
    internal Vector2 Value {get;private set;}
    internal Vector2 Goal {get;private set;}
    internal bool Running {get;private set;}
    private bool detourHeld;
    internal void Reset(Vector2 command=default)
    {Value=Goal=GeometrySweep.Finite(command)?Vector2.Clamp(command,new(-100),new(100)):Vector2.Zero;Running=false;}
    // The final arbiter operates in virtual coordinates, before the flight profile
    // and the measured wiring each convert the demand exactly once.
    internal static bool AllowAdjustments(PhysicsSnapshot snapshot, bool complete, Vector2 command) =>
        complete && snapshot.Model.CanPredict && snapshot.State.IsFinite && GeometrySweep.Finite(command);

    // A load change can move the attainable speed either side of the current
    // speed on successive plans. Filter only the travel demand, never the force
    // available to the predictor, and prove that the ship can still stop in time.
    internal Vector2 CruiseDemand(PhysicsSnapshot snapshot,Vector2[] hull,IReadOnlyList<ObstacleEdge> edges,
        Vector2 planned,float offsetX,float elapsed,bool detour=false,ReadOnlySpan<RouteFlow> currents=default)
    {
        bool repeated=detourHeld;
        detourHeld=false;
        float velocity=snapshot.State.Velocity.X;
        // Keep the four-second closing response used by the final approach.
        if(!float.IsFinite(offsetX) || !float.IsFinite(elapsed) || elapsed<=0 ||
            Math.Abs(velocity)<.5f || velocity*offsetX<=0 || Math.Abs(offsetX)<=4*Math.Abs(velocity) ||
            (Value.X==0 && planned.X*velocity<=0) || (Math.Abs(planned.X-Value.X)<5 && planned.X*Value.X>=0))return planned;
        // A short time constant spans adjacent planning intervals. Do not keep
        // commanding reverse once the route has released a braking demand.
        float next=Value.X+(planned.X-Value.X)*(elapsed/(.35f+elapsed));
        if(next*velocity<0 && planned.X*velocity>=0)next=0;
        var proposed=new Vector2(next,planned.Y);
        if(detour)
        {
            // A lateral candidate may reverse both controls for a single
            // interval. Never change the side on a full braking demand.
            var brake=PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State,RouteFlow.Sample(currents,snapshot.State.Position));
            if(repeated || planned.X*velocity>=0 || next*velocity<=0 || planned==brake ||
                planned.Y!=Value.Y && (planned.Y*Value.Y>=0 || planned.X==brake.X))return planned;
            proposed.Y=Value.Y;
            if(!Safe(snapshot,hull,edges,[],proposed,proposed,stopBeforeX:offsetX,detourPulse:true,currents:currents))return planned;
        }
        if(!Safe(snapshot,hull,edges,[],proposed,proposed,stopBeforeX:offsetX,currents:currents))return planned;
        detourHeld=detour;
        return proposed;
    }

    // A newly available lane may disagree with a brake already in progress.
    // While moving into the obstacle, ask for a second live acceleration proof.
    // The short-range moving-body policy still runs during that first interval.
    internal bool ConfirmAcceleration(float velocityX,float previewX,bool repeated,bool escaping=false)
    {
        if(repeated || previewX==0 || velocityX*previewX<0)return true;
        // A vertical escape can deliberately bring horizontal speed almost
        // to zero. A single forward preview must not undo it on every other
        // tick. The active ice policy still rechecks the escape this tick.
        if(escaping && Value.X*previewX<=0)return false;
        return Math.Abs(velocityX)<.5f || Value.X*velocityX>0;
    }

    // A lower supply cap can put the ship above its new sustainable speed.
    // On the straight part of a through leg, drag alone can shed the excess.
    // Never infer that a turn or a stopping target is just a supply change.
    internal static bool CanCoast(PhysicsSnapshot snapshot,Vector2[] hull,IReadOnlyList<ObstacleEdge> edges,
        Vector2 command,Vector2 route,ReadOnlySpan<Vector2> continuation)
    {
        var (model,state)=snapshot;
        var velocity=state.Velocity;
        if(continuation.IsEmpty || !GeometrySweep.Finite(route) || !GeometrySweep.Finite(command) ||
            !GeometrySweep.Finite(continuation[0]) || !state.IsFinite || !model.CanControlDepth() ||
            command.X*velocity.X>=0 || route.X*velocity.X<=0 || Math.Abs(route.X)<Math.Abs(route.Y) ||
            Math.Abs(route.X)<=4*Math.Abs(velocity.X) || Math.Abs(velocity.X)<=model.HorizontalSpeedFor(route.X) ||
            command==PhysicsPredictor.BrakeCommand(model,state))return false;
        var heading=Vector2.Normalize(route);
        var next=continuation[0]-state.Position;
        if(Vector2.Dot(heading,velocity)<.99f*velocity.Length() ||
            Vector2.Dot(heading,next)<=route.Length()+.1f || Math.Abs(heading.X*next.Y-heading.Y*next.X)>.1f)return false;
        // Both pulses must prove a full stop. Safe enforces the shared
        // deadline before each obstacle check. Scheduling delays after
        // a complete proof cannot change its result in open water.
        var coast=new Vector2(0,command.Y);
        long deadline=Stopwatch.GetTimestamp()+(long)(Stopwatch.Frequency*.0015);
        return Safe(snapshot,hull,edges,[],coast,coast,stopBeforeX:route.X,coastDeadline:deadline) &&
            Safe(snapshot,hull,edges,[],coast,coast,stopBeforeX:route.X,detourPulse:true,coastDeadline:deadline);
    }

    internal static Vector2 ValidateDetour(PhysicsSnapshot snapshot,Vector2[] hull,IReadOnlyList<ObstacleEdge> edges,
        bool complete,Vector2 planned,Vector2 proposed,bool ballastRecovery=false,ReadOnlySpan<RouteFlow> currents=default)
    {
        if(!AllowAdjustments(snapshot,complete,planned))
            return PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State);
        if(planned==proposed)return planned;
        // A quiet deviation needs its own stopping proof. If the check times out,
        // retain the command that the physical planner already validated.
        return GeometrySweep.Finite(proposed) && Safe(snapshot,hull,edges,Array.Empty<CreatureThreat>(),proposed,proposed,ballastRecovery,currents:currents)
            ? proposed : planned;
    }

    internal static Vector2 Advance(Vector2 value,Vector2 goal,float dt)
    {
        if(!GeometrySweep.Finite(value) || !GeometrySweep.Finite(goal) || !float.IsFinite(dt) || dt<0)return Vector2.Zero;
        var distance=new Vector2(400,500)*Math.Min(dt,.5f);
        return Vector2.Clamp(value+Vector2.Clamp(goal-value,-distance,distance),new(-100),new(100));
    }
    internal Vector2 Step(float dt)
    {
        if(Running)
        {
            Value=Advance(Value,Goal,dt);
            Running=Value!=Goal;
        }
        return Value;
    }
    internal bool Prepare(PhysicsSnapshot snapshot,Vector2[] hull,IReadOnlyList<ObstacleEdge> edges,
        IReadOnlyList<CreatureThreat> creatures,Vector2 goal,bool permitted,float stopBeforeX=0,ReadOnlySpan<RouteFlow> currents=default)
    {
        goal=GeometrySweep.Finite(goal)?Vector2.Clamp(goal,new(-100),new(100)):Vector2.Zero;
        if(Vector2.DistanceSquared(Value,goal)<.000001f){Reset(goal);return false;}
        if(!permitted || !Safe(snapshot,hull,edges,creatures,Value,goal,stopBeforeX:stopBeforeX,currents:currents))
        {Reset(goal);return false;}
        Goal=goal;Running=true;return true;
    }
    internal static bool Safe(PhysicsSnapshot snapshot,Vector2[] hull,IReadOnlyList<ObstacleEdge> edges,
        IReadOnlyList<CreatureThreat> creatures,Vector2 initial,Vector2 goal,bool ballastRecovery=false,float stopBeforeX=0,
        bool detourPulse=false,long coastDeadline=0,ReadOnlySpan<RouteFlow> currents=default)
    {
        if(!snapshot.Model.CanPredict || !snapshot.State.IsFinite || hull.Length<3 ||
            !GeometrySweep.Finite(initial) || !GeometrySweep.Finite(goal))return false;
        var state=snapshot.State;var command=initial;
        float minX=stopBeforeX<0?state.Position.X+stopBeforeX:float.NegativeInfinity;
        float maxX=stopBeforeX>0?state.Position.X+stopBeforeX:float.PositiveInfinity;
        var geometry=edges is List<ObstacleEdge> list?GeometryIndex.Get(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list)):
            GeometryIndex.Get(edges is ObstacleEdge[] array?array:edges.ToArray());
        long deadline=coastDeadline!=0?coastDeadline:Stopwatch.GetTimestamp()+(long)(Stopwatch.Frequency*.0015);
        int checks=0;
        // Cover the entire next planning interval at native granularity, with two spare frames;
        // after that prove a stop without assuming that any future route command is issued.
        // The last sliver of buoyancy can take longer than 25 s to stop a
        // flooded hull. Keep the same clearance, deadline and stop criterion.
        // In addition to the native-interval check, a changed detour must
        // survive the planner's one-second pulse and five settled steps.
        int pulse=detourPulse?4:14,quiet=0;
        int steps=detourPulse || coastDeadline!=0?4*60:pulse+4*(ballastRecovery?100:25);
        for(int step=0;step<steps;step++)
        {
            float dt=!detourPulse && step<pulse?1f/60:.25f;
            float time=detourPulse?step*.25f:step<14?step/60f:14f/60+(step-14)*.25f;
            var flow=RouteFlow.Sample(currents,state.Position);
            if(step<pulse)command=Advance(command,goal,dt);
            else command=PhysicsPredictor.BrakeCommand(snapshot.Model,state,flow);
            var next=PhysicsPredictor.Step(snapshot.Model,state,command,dt,flow);
            if(!next.IsFinite || next.Position.X<=minX || next.Position.X>=maxX)return false;
            float margin=detourPulse?.75f+(next.Velocity-state.Velocity).Length()*dt*.125f:.75f;
            foreach(var edge in geometry.Query(hull,state.Position,next.Position,time,dt,margin))
            {
                if(++checks>90000 || Stopwatch.GetTimestamp()>deadline)return false;
                if(!GeometrySweep.SafeMotion(hull,state.Position,next.Position,edge,time,dt,margin))return false;
            }
            state=next;
            if(time>1 && state.Velocity.LengthSquared()<.01f)
            {
                if(!detourPulse || ++quiet>=5)return true;
            }
            else quiet=0;
        }
        return false;
    }
}
