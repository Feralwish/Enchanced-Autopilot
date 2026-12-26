using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal readonly record struct RouteAim(Vector2 Target, int NodeIndex);
internal static class RouteLookahead
{
    // Freeze the same directional performance for global planning, local A*
    // and shortcuts. A temporary loss of lift is handled by live control;
    // it must not delete all rising links from the static map.
    internal static RouteMetric Metric(PhysicsModel model)
    {
        if(!model.CanPredict)return default;
        static float Cruise(float speed)=>float.IsFinite(speed)?Math.Max(.5f,speed):.5f;
        return new(Cruise(model.HorizontalSpeedFor(1)),Cruise(model.HorizontalSpeedFor(-1)),
            Cruise(model.VerticalSpeedFor(1)),Cruise(model.VerticalSpeedFor(-1)),
            Math.Max(.05f,model.ForceFor(-1)/model.Mass),Math.Max(.05f,model.ForceFor(1)/model.Mass),
            model.DirectVertical?0:Math.Min(30,RouteFollower.BallastResponse(model)));
    }

    // Start the local survey one braking manoeuvre earlier if closing fast.
    // Only motion towards the objective spends the remaining approach room.
    internal static float SurveyLead(PhysicsSnapshot snapshot,Vector2 destination)
    {
        var (model,state)=snapshot;
        var delta=destination-state.Position;
        float distance=delta.Length();
        if(!model.CanPredict || !state.IsFinite || !(distance>.01f) || !float.IsFinite(distance))return 0;
        var direction=delta/distance;
        var v=state.Velocity;
        float closing=Vector2.Dot(v,direction);
        if(!(closing>0))return 0;
        float lead=closing*RouteFollower.EngineReaction;
        if(v.X*direction.X>0)
            lead+=(model.BrakingReserveX(state)+Math.Abs(v.X)*model.SignalDelayX)*Math.Abs(direction.X);
        if(v.Y*direction.Y>0)
            lead+=v.Y*direction.Y*Math.Max(0,RouteFollower.VerticalReaction(model,state)-RouteFollower.EngineReaction);
        return lead;
    }

    // A cached bypass can still be active while it points straight to the
    // verified berth. Its final link needs the same speed limit as a direct leg.
    internal static bool FollowingDetour(bool active,bool berth,Vector2 requested,Vector2 selected)=>
        active && (!berth || Vector2.DistanceSquared(requested,selected)>.0001f);

    // A passing waypoint is not a stopping target. See far enough ahead to avoid
    // braking toward a nearby graph vertex on a long, physically clear descent.
    public static float CruiseDistance(PhysicsModel model,PhysicsState state,bool advance=false)
    {
        if(!model.CanPredict || !state.IsFinite)return 60;
        float braking=Math.Max(model.BrakingReserveX(state),
            Math.Abs(state.Velocity.Y)*model.BallastReversalDelay(state));
        float speed=Math.Abs(state.Velocity.X)>.1f ? model.HorizontalSpeedFor(state.Velocity.X) : model.MaximumHorizontalSpeed;
        return Math.Clamp(Math.Max(speed,state.Velocity.Length())*14+braking,advance?100:60,advance?320:180);
    }

    // Keep the geometric preview for obstacle and traffic queries. The controller
    // tracks the corridor with a feasible velocity, since independently saturating
    // the engine and the ballast sends the boat off a long diagonal leg.
    internal static Vector2? CorridorVelocity(PhysicsSnapshot snapshot,ReadOnlySpan<Vector2> nodes,int index,RouteAim aim)
    {
        var (model,state)=snapshot;
        Vector2 offset=aim.Target-state.Position;
        float distance=offset.Length();
        if(!model.CanPredict||!state.IsFinite||!(distance>.01f))return null;
        Vector2 heading=offset/distance;
        float response=Math.Max(4,2*RouteFollower.BallastResponse(model));
        float depthScale=1,alongY=0;
        if(index>0 && index<nodes.Length && aim.NodeIndex>=index && aim.NodeIndex<nodes.Length)
        {
            Vector2 toNode=nodes[index]-state.Position;
            Vector2 leg=nodes[index]-nodes[index-1];
            if(leg.LengthSquared()>1)
            {
                Vector2 tangent=Vector2.Normalize(leg);
                Vector2 normal=new(-tangent.Y,tangent.X);
                // A short preview can end between the boat and its next node.
                // Longer ones can span several straight links. Keep the same
                // correction through these links, but never undo a shortcut.
                float along=Vector2.Dot(offset,tangent);
                bool partial=aim.NodeIndex==index && Vector2.Dot(toNode,heading)>0 &&
                    (toNode-heading*Vector2.Dot(toNode,heading)).LengthSquared()<.01f;
                bool straight=Math.Abs(Vector2.Dot(aim.Target-nodes[index],normal))<.1f;
                for(int node=index+1;straight && node<=aim.NodeIndex;node++)
                    straight=Math.Abs(Vector2.Dot(nodes[node]-nodes[index],normal))<.1f &&
                        Vector2.Dot(nodes[node]-nodes[node-1],tangent)>=0;
                if(along>0 && (partial || straight))
                {
                    // The ballast cannot track a surge in the theoretical
                    // terminal speed of the motor on every power sample.
                    // Project only horizontal speed attainable in one tank
                    // response. Keep full longitudinal acceleration available.
                    float cruise=SpeedAlong(model,tangent);
                    float alongX=Math.Abs(cruise*tangent.X);
                    float scale=1;
                    if(alongX>.01f && tangent.X*state.Velocity.X>=0)
                    {
                        float vx=Math.Abs(state.Velocity.X);
                        float drive=model.ForceFor(tangent.X)/model.Mass;
                        float reachable=vx+Math.Max(0,drive-model.DragX*vx*vx)*response*.5f;
                        scale=Math.Min(1,reachable/alongX);
                    }
                    float lead=Math.Max(5,Math.Max(cruise,state.Velocity.Length())*response);
                    float remaining=partial?Math.Max(along,Vector2.Dot(toNode,tangent)):along;
                    float error=Vector2.Dot(state.Position-nodes[index-1],normal);
                    float drift=Vector2.Dot(state.Velocity,normal);
                    var correction=tangent-normal*Math.Clamp((error+drift*response*.5f)/lead,-1,1);
                    float blend=Math.Clamp(remaining/lead-1,0,1);
                    if(blend>0)
                    {
                        heading=Vector2.Normalize(Vector2.Lerp(heading,correction,blend));
                        depthScale=1-(1-scale)*blend;
                        alongY=cruise*tangent.Y;
                    }
                }
            }
        }
        float speed=SpeedAlong(model,heading);
        if(!(speed>0))return null;
        bool end=!nodes.IsEmpty && aim.NodeIndex==nodes.Length-1 && aim.Target==nodes[^1];
        if(!nodes.IsEmpty && aim.NodeIndex>=index && aim.NodeIndex<nodes.Length-1)
            speed=Math.Min(speed,TurnLimit(model,state,nodes,aim,out distance,out end));
        if(end && Math.Abs(heading.X)>.0001f)
            speed=Math.Min(speed,RouteFollower.ApproachSpeedX(model,distance*heading.X)/Math.Abs(heading.X));
        var velocity=heading*Math.Min(speed,distance/Math.Max(4,3*RouteFollower.BallastResponse(model)*Math.Abs(heading.Y)));
        // Only the component following the leg depends on forward thrust.
        // Restore depth at full authority when drifting off a level corridor.
        if(velocity.Y*alongY>0)
            velocity.Y-=MathF.CopySign(Math.Min(Math.Abs(velocity.Y),Math.Abs(alongY))*(1-depthScale),alongY);
        return velocity;
    }

    // Work backwards from upcoming bends. Only the remaining connected
    // corridor matters. A visible shortcut has already bypassed earlier nodes.
    private static float TurnLimit(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> nodes,RouteAim aim,
        out float straightDistance,out bool reachesEnd)
    {
        Span<Vector2> legs=stackalloc Vector2[25];
        legs[0]=aim.Target-state.Position;
        int count=1, first=aim.NodeIndex+1;
        // A truncated preview may still be on the way to its first vertex.
        Vector2 tail=nodes[aim.NodeIndex]-aim.Target;
        if(Vector2.Dot(tail,legs[0])>0) first--;
        for(int i=first;i<nodes.Length && i<first+24;i++)
        {
            Vector2 leg=nodes[i]-(i==first?aim.Target:nodes[i-1]);
            if(leg.LengthSquared()<.0001f)continue;
            var prior=legs[count-1];
            float dot=Vector2.Dot(prior,leg);
            if(dot>0 && dot*dot>=.9999f*prior.LengthSquared()*leg.LengthSquared())
                legs[count-1]+=leg;
            else legs[count++]=leg;
        }
        // An intermediate sample on a straight leg is not a stopping target.
        straightDistance=legs[0].Length();
        reachesEnd=count==1 && first+24>=nodes.Length;
        if(count==1)return float.PositiveInfinity;
        // A shortcut to the next vertex can flicker at the soft clearance
        // threshold. If that vertex is still inside the current sweep margin,
        // carry its forward distance into the speed reference only. Keep both
        // turns in the braking calculation and retain the actual steering aim.
        if(count>2)
        {
            var axis=legs[0]/straightDistance;
            float along=Vector2.Dot(axis,legs[1]);
            float across=Math.Abs(axis.X*legs[1].Y-axis.Y*legs[1].X);
            if(along>0 && across<.75f && across<along*.1f)straightDistance+=along;
        }
        Vector2 next=Vector2.Normalize(legs[count-1]);
        float limit=SpeedAlong(model,next);
        float responseY=RouteFollower.VerticalReaction(model,state);
        for(int i=count-2;i>=0;i--)
        {
            var length=legs[i].Length();
            var direction=legs[i]/length;
            float cruise=SpeedAlong(model,direction);
            float exit=Math.Min(cruise,limit*Math.Clamp(Vector2.Dot(next,direction),0,1));
            float acceleration=float.PositiveInfinity, reaction=0;
            if(Math.Abs(direction.X)>.001f)
            {
                acceleration=model.ForceFor(-direction.X)/model.Mass/Math.Abs(direction.X);
                reaction=RouteFollower.EngineReaction+model.SignalDelayX;
            }
            if(Math.Abs(direction.Y)>.001f)
            {
                float vertical=model.VerticalSpeedFor(-direction.Y);
                if(vertical>0)acceleration=Math.Min(acceleration,vertical*vertical*model.DragY/Math.Abs(direction.Y));
                reaction=Math.Max(reaction,responseY*Math.Abs(direction.Y));
            }
            // d = (v-u)*reaction + (v²-u²)/(2*a), u is the velocity
            // that can be carried through the turn instead of stopping.
            limit=float.IsFinite(acceleration) && acceleration>0
                ?Math.Min(cruise,exit+RouteFollower.ApproachSpeed(length,acceleration,reaction+exit/acceleration)):cruise;
            next=direction;
        }
        return limit;
    }

    internal static float SpeedAlong(PhysicsModel model,Vector2 heading)
    {
        float speed=Math.Abs(heading.X)>.0001f?model.HorizontalSpeedFor(heading.X)/Math.Abs(heading.X):float.PositiveInfinity;
        if(Math.Abs(heading.Y)<.0001f)return speed;
        float verticalSpeed=model.VerticalSpeedFor(heading.Y);
        return Math.Min(speed,verticalSpeed/Math.Abs(heading.Y));
    }

    public static RouteAim Select(ReadOnlySpan<Vector2> nodes, int index, Vector2 position,
        ReadOnlySpan<Vector2> hull, ReadOnlySpan<ObstacleEdge> edges, float distance, bool planAroundCorners=false,
        float preferredClearance=0,Func<Vector2,Vector2,float>? routePenalty=null, RouteMetric metric=default)
    {
        if(nodes.IsEmpty)return new(position,0);
        index=Math.Clamp(index,0,nodes.Length-1);
        var geometry=GeometryIndex.Get(edges);
        var best=new RouteAim(nodes[index],index);
        Vector2 from=position;
        float limit=Math.Clamp(distance,10,320),remaining=limit,corridorCost=0;
        // A rounded bend can leave the physical cursor behind the boat. Keep
        // that cursor until actual entry, but do not spend the steering horizon
        // on a return to a vertex we can already bypass with the whole hull.
        bool past=planAroundCorners && index+1<nodes.Length && hull.Length>=3 &&
            Vector2.Dot(position-nodes[index],index>0?nodes[index]-nodes[index-1]:nodes[index+1]-nodes[index])>0;
        // A skipped bend is still a valid fallback. Before charging the trip
        // back to it, try the forward intersection of the outgoing segment
        // with the preview circle centred on the actual vessel.
        int first=index;
        if(past)
        {
            float skipped=0;
            Vector2 previous=position;
            for(int j=index;j+1<nodes.Length && j<index+23;j++)
            {
                var bend=nodes[j];
                var leg=nodes[j+1]-bend;
                float squared=leg.LengthSquared();
                if(squared<=.0001f)continue;
                if(j>index && Vector2.Dot(leg,nodes[j]-nodes[j-1])<=0)break;
                float projection=Vector2.Dot(position-bend,leg);
                if(projection<=0)break;
                bool compare=preferredClearance>0 || routePenalty!=null;
                if(compare)skipped+=RouteComfort.Cost(hull,edges,previous,bend,preferredClearance,routePenalty,geometry,metric);
                previous=bend;
                if(projection>=squared)continue;
                float t=projection/squared;
                float room=limit*limit-Vector2.DistanceSquared(position,bend+leg*t);
                if(!(room>0))break;
                float reach=t+MathF.Sqrt(room/squared);
                Vector2 aim=reach>=1?nodes[j+1]:bend+leg*reach;
                if(!Clear(hull,geometry,position,aim))break;
                if(compare)
                {
                    float direct=RouteComfort.Cost(hull,edges,position,aim,preferredClearance,routePenalty,geometry,metric);
                    skipped+=RouteComfort.Cost(hull,edges,bend,aim,preferredClearance,routePenalty,geometry,metric);
                    if(!(direct<=skipped*1.03f+.1f))break;
                    corridorCost=direct;
                }
                if(reach<1)return new(aim,j);
                best=new(aim,j+1);
                remaining=limit-Vector2.Distance(position,aim);
                if(remaining<=0)return best;
                from=aim;
                first=j+2;
                break;
            }
        }
        // A bounded number of graph segments. Only static geometry constrains the
        // shortcut; moving obstacles are evaluated by the time-based planner.
        for(int i=first;i<nodes.Length && i<index+24;i++)
        {
            Vector2 delta=nodes[i]-from;
            float length=delta.Length();
            Vector2 point=length>remaining && length>0?from+delta*(remaining/length):nodes[i];
            if(!Clear(hull,geometry,position,point))
            {
                // A corridor search needs the point beyond the obstruction, not a
                // stopping point just before it. Do not skip the obstructed native node.
                if(planAroundCorners)
                {
                    // Preserve a useful proven waypoint before the bend instead
                    // of asking the local search to reach through an obstruction
                    // toward a later point outside its search horizon.
                    if(i>index && Vector2.DistanceSquared(position,best.Target)>9)return best;
                    // Native waypoints may themselves lie in newly spawned ice.
                    // Search toward a free continuation beyond it; the caller may
                    // skip nodes only once a complete corridor to this point exists.
                    for(int j=i+1;j<nodes.Length&&j<i+5;j++)
                        if(Vector2.Distance(position,nodes[j])<=distance&&Clear(hull,geometry,nodes[j],nodes[j]))return new(nodes[j],j);
                    return new(point,length>remaining?Math.Max(index,i-1):i);
                }
                // Keep the furthest visible point before a corner rather than aiming
                // through its wall or stopping at every graph vertex.
                Vector2 low=best.Target;
                if(!Clear(hull,geometry,position,low))return best;
                float a=0,b=1;
                for(int j=0;j<6;j++)
                {
                    float t=(a+b)*.5f;
                    var candidate=Vector2.Lerp(low,point,t);
                    bool affordable=preferredClearance<=0&&routePenalty==null||
                        RouteComfort.Cost(hull,edges,position,candidate,preferredClearance,routePenalty,geometry,metric)<=
                        (corridorCost+RouteComfort.Cost(hull,edges,from,candidate,preferredClearance,routePenalty,geometry,metric))*1.03f+.1f;
                    if(Clear(hull,geometry,position,candidate)&&affordable)a=t;else b=t;
                }
                // Do not discard the last visible graph vertex at a blocked corner.
                // The interpolated aim is not proof that the next vertex is reachable.
                return new(Vector2.Lerp(low,point,a),best.NodeIndex);
            }
            corridorCost+=RouteComfort.Cost(hull,edges,from,point,preferredClearance,routePenalty,geometry,metric);
            // Visibility alone must not cut back across a spacious graph corridor.
            if(i>index&&(preferredClearance>0||routePenalty!=null))
            {
                float direct=RouteComfort.Cost(hull,edges,position,point,preferredClearance,routePenalty,geometry,metric);
                if(direct>corridorCost*1.03f+.1f)return best;
                if(past)corridorCost=direct;
            }
            // An interpolated aim is not the next waypoint. In particular a short
            // valid link just past a corner cannot prove the following long leg.
            best=new(point,length>remaining?Math.Max(index,i-1):i);
            if(length>=remaining)return best;
            remaining=past && i>index?limit-Vector2.Distance(position,point):remaining-length;
            if(remaining<=0)return best;
            from=nodes[i];
        }
        return best;
    }
    private static bool Clear(ReadOnlySpan<Vector2> hull,GeometryIndex geometry,Vector2 from,Vector2 to)
    {
        foreach(var edge in geometry.Query(hull,from,to,clearance:.75f))
        {
            if(edge.Velocity.LengthSquared()>.000001f)continue;
            if(!GeometrySweep.SafeMotion(hull,from,to,edge,0,0,.75f))return false;
        }
        return true;
    }
}
