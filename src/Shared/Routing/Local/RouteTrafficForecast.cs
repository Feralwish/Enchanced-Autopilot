using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Time-dependent route cost only. Live full-physics/ice checks still own safety.
internal sealed class RouteTrafficForecast
{
    private const float Step=.5f;
    private readonly int steps;
    internal float Horizon=>steps*Step;
    private readonly MovingIceBody[] bodies;
    private readonly IceForecast[] forecasts;
    private readonly RouteMetric metric;
    private readonly PhysicsState state;
    private readonly float brakingReaction;
    private readonly Vector2 low,high;
    private RouteTrafficForecast(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,MovingIceBody[] bodies)
    {
        metric=RouteLookahead.Metric(model);this.state=state;this.bodies=bodies;
        brakingReaction=.2f+model.SignalDelayX;
        // Observe roughly 100 m of travel, extending the window for slow
        // vessels. Predict lazily. Beyond a minute, new observations take over.
        float cruise=Math.Min(metric.Forward,metric.Reverse);
        float speed=Math.Max(.5f,.5f*(cruise+Math.Min(cruise,Math.Abs(state.Velocity.X))));
        steps=(int)MathF.Ceiling(Math.Clamp(100/speed+metric.BallastResponse,20,60)/Step);
        forecasts=new IceForecast[bodies.Length];
        for(int i=0;i<bodies.Length;i++)forecasts[i]=new IceForecast(bodies[i],steps,Step);
        low=new(float.PositiveInfinity);high=new(float.NegativeInfinity);
        foreach(var p in hull){low=Vector2.Min(low,p);high=Vector2.Max(high,p);}
    }
    internal static RouteTrafficForecast? Create(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,MovingIceBody[]? bodies)
    {
        if(bodies is not {Length:>0})return null;
        static bool Valid(MovingIceBody body)=>body.Edges is {Length:>0} &&
            GeometrySweep.Finite(body.Position) && GeometrySweep.Finite(body.Velocity) &&
            GeometrySweep.Finite(body.Origin) && GeometrySweep.Finite(body.Amplitude) &&
            float.IsFinite(body.Phase) && float.IsFinite(body.AngularSpeed) && float.IsFinite(body.Damping) &&
            !Array.Exists(body.Edges,e=>!GeometrySweep.Finite(e.A)||!GeometrySweep.Finite(e.B));
        if(Array.Exists(bodies,b=>!Valid(b)))bodies=Array.FindAll(bodies,Valid);
        return bodies.Length>0?new(model,state,hull,bodies):null;
    }

    // At a turn an ice face can also meet the static speed threshold.
    // Remove one exact copy from the corridor survey only. Any coincident
    // wall, ship restriction or survey boundary still constrains the hull.
    internal ReadOnlySpan<ObstacleEdge> CorridorEdges(ReadOnlySpan<ObstacleEdge> edges)
    {
        HashSet<ObstacleEdge>? turning=null;
        for(int i=0;i<bodies.Length;i++)
        {
            var body=bodies[i];
            if(forecasts[i].Stationary || body.Velocity.LengthSquared()>.000001f)continue;
            turning??=new();
            foreach(var edge in body.Edges)turning.Add(new(edge.A,edge.B,body.Velocity));
        }
        if(turning==null)return edges;
        ObstacleEdge[]? filtered=null;
        int count=0;
        foreach(var edge in edges)
        {
            if(turning.Remove(edge))filtered??=edges.ToArray();
            else
            {
                if(filtered!=null)filtered[count]=edge;
                count++;
            }
        }
        return filtered==null?edges:filtered.AsSpan(0,count);
    }
    internal float Seconds(Vector2 offset)
    {
        float length=offset.Length();if(length<.001f)return 0;
        var axis=offset/length;
        float speed=length/metric.Seconds(offset);
        speed=Math.Max(.5f,(speed+Math.Clamp(Vector2.Dot(state.Velocity,axis),0,speed))*.5f);
        return length/speed;
    }
    private Vector2 Position(int body,float seconds)
    {
        float step=Math.Clamp(seconds/Step,0,steps);int index=Math.Min((int)step,steps-1);
        return Vector2.Lerp(forecasts[body].At(index),forecasts[body].At(index+1),step-index);
    }
    internal float Risk(ReadOnlySpan<Vector2> hull,Vector2 from,Vector2 to,float arrival)
        =>Sweep(hull,from,to,arrival,Seconds(to-from));

    // Turn delays can put the ship and the obstacle in the same patch of
    // water while neither end of the following link is threatened.
    internal bool Conflicts(ReadOnlySpan<Vector2> hull,Vector2 from,Vector2 to,float arrival,float turn)
    {
        if(arrival>=Horizon)return false;
        if(turn>.1f && Sweep(hull,from,from,arrival,turn)>0)return true;
        return Risk(hull,from,to,arrival)>0 || turn>.1f && Risk(hull,from,to,arrival+turn)>0;
    }

    private readonly record struct BrakingRun(float Speed,float Target,float Deceleration,float Reaction)
    {
        internal float Duration=>Speed>Target?Reaction+(Speed-Target)/Deceleration:0;
        internal float DistanceAt(float seconds)
        {
            float active=Math.Max(0,seconds-Reaction);
            return Speed*seconds-.5f*Deceleration*active*active;
        }
    }

    private float Sweep(ReadOnlySpan<Vector2> hull,Vector2 from,Vector2 to,float arrival,float travel,
        BrakingRun braking=default)
    {
        if(arrival>=Horizon)return 0;
        float duration=Math.Min(Horizon-arrival,travel);
        float brakingLength=braking.DistanceAt(duration);
        if(duration<travel && travel>.001f)
            to=Vector2.Lerp(from,to,brakingLength>0?brakingLength/braking.DistanceAt(travel):duration/travel);
        var wholeMin=Vector2.Min(from,to)+low-new Vector2(8);
        var wholeMax=Vector2.Max(from,to)+high+new Vector2(8);
        for(int n=0;n<bodies.Length;n++)
        {
            var forecast=forecasts[n];
            if(!forecast.CouldMeet(wholeMin,wholeMax,(arrival+duration+6)*2))continue;
            var start=Position(n,arrival);
            float delay=Math.Clamp(1+arrival*.35f,1,6);
            float uncertainty=Vector2.Distance(start,Position(n,arrival+delay));
            // Follow the curve in the moving reference frame, not just
            // the chord between two samples many seconds apart.
            int parts=Math.Max(1,(int)MathF.Ceiling(duration));
            float dt=duration/parts;
            var a=from;
            for(int i=1;i<=parts;i++)
            {
                var b=i==parts?to:Vector2.Lerp(from,to,
                    brakingLength>0?braking.DistanceAt(dt*i)/brakingLength:(float)i/parts);
                var finish=Position(n,arrival+dt*i);
                var delta=finish-start;
                var velocity=dt>.001f?delta/dt:Vector2.Zero;
                var shift=start-bodies[n].Position;
                float margin=2+Math.Min(3,velocity.Length()*2)+uncertainty;
                var min=Vector2.Min(a,b)+low;
                var max=Vector2.Max(a,b)+high;
                if(forecast.SweptBoundsOverlap(min,max,shift,delta,margin))
                {
                    min-=new Vector2(margin);max+=new Vector2(margin);
                    foreach(var edge in bodies[n].Edges)
                    {
                        var x=edge.A+shift;var y=edge.B+shift;
                        var obstacleLow=Vector2.Min(Vector2.Min(x,y),Vector2.Min(x+delta,y+delta));
                        var obstacleHigh=Vector2.Max(Vector2.Max(x,y),Vector2.Max(x+delta,y+delta));
                        if(max.X<obstacleLow.X||min.X>obstacleHigh.X||max.Y<obstacleLow.Y||min.Y>obstacleHigh.Y)continue;
                        if(GeometrySweep.Intersects(hull,a,b,new(x,y,velocity),0,dt,margin))return 1;
                    }
                }
                start=finish;a=b;
            }
        }
        return 0;
    }
    // If a crossing is short, price staying in the channel at a slower
    // nonzero speed. Check both the nominal arrival and an earlier one.
    // The initial braking run cannot be slowed retroactively.
    internal float PassingFraction(ReadOnlySpan<Vector2> hull,Vector2 offset,Vector2 cruise,float alternative)
    {
        float length=offset.Length();
        if(!(length>1) || !GeometrySweep.Finite(cruise) || !float.IsFinite(brakingReaction) || brakingReaction<.2f)return 1;
        var direction=offset/length;
        float limit=Vector2.Dot(cruise,direction);
        float speed=Vector2.Dot(state.Velocity,direction);
        if(limit<.5f || limit<cruise.Length()*.97f || speed<-.1f ||
            (state.Velocity-direction*speed).LengthSquared()>1)return 1;
        var end=state.Position+offset;
        float baseTime=Seconds(offset);
        if(baseTime>=Horizon || baseTime>=alternative)return 1;
        float brake=direction.X>0 ? metric.BrakeForward : metric.BrakeReverse;
        if(Math.Abs(direction.Y)>.1f || !(brake>0))return 1;
        for(int i=1;i<=4;i++)
        {
            float ratio=1-.125f*i;
            float target=ratio*limit;
            var slowing=new BrakingRun(speed,target,brake,brakingReaction);
            float lead=slowing.Duration;
            float coast=slowing.DistanceAt(lead);
            if(coast>=length)break;
            float run=(length-coast)/(.5f*(target+Math.Clamp(speed,0,target)));
            if(lead+run>=Math.Min(Horizon,alternative))break;
            var pivot=state.Position+direction*coast;
            if(coast>0 && Sweep(hull,state.Position,pivot,0,lead,slowing)>0)break;
            if(Sweep(hull,pivot,end,lead,run)==0 && Sweep(hull,pivot,end,lead,run*.9f)==0)return ratio;
        }
        return 1;
    }

    internal int FirstConflict(ReadOnlySpan<Vector2> hull,Vector2 from,Vector2[] path,int cursor)
    {
        float arrival=0;
        Vector2 prior=default;
        for(int i=cursor;i<path.Length && arrival<Horizon;i++)
        {
            var leg=path[i]-from;
            float turn=i==cursor?metric.Entry(state.Velocity,leg):metric.Turn(prior,leg);
            if(Conflicts(hull,from,path[i],arrival,turn))return i;
            arrival+=turn+Seconds(leg);from=path[i];prior=leg;
        }
        return -1;
    }
}
