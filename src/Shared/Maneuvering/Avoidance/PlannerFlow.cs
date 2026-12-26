using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Live acceleration and the peak envelope use the same spatial falloff.
internal readonly record struct RouteFlow(Vector2 Center,float Radius,Vector2 Acceleration)
{
    internal static bool Include(bool enabled,bool forecast,float fluctuation,bool independent)=>
        enabled || forecast && independent && fluctuation>0;

    internal static Vector2 Guide(PhysicsSnapshot snapshot,Vector2 offset,Vector2 desired,
        ReadOnlySpan<RouteFlow> fields,ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges)
    {
        float speed=desired.Length(),distance=offset.Length();
        if(fields.IsEmpty || !(speed>.5f) || !(distance>12) || !snapshot.Model.CanPredict ||
            !float.IsFinite(speed) || !float.IsFinite(distance) || Vector2.Dot(desired,offset)<=0)return desired;
        var (model,state)=snapshot;
        Vector2 start=state.Position,heading=desired/speed;
        // Look up to one manoeuvre ahead. Combine overlapping currents before
        // comparing their acceleration with the loaded vessel's authority.
        float lead=Math.Min(distance,Math.Clamp(speed*14,12,90));
        // A strong engine cannot make up for a weak ballast system (or
        // vice versa). Select the most constrained direction of travel.
        float tank=heading.Y>0?model.MinimumBallastTarget:model.MaximumBallastTarget;
        float lift=PhysicsPredictor.Buoyancy(model,model.FixedWaterVolume+tank*model.BallastVolume);
        if(!model.LiftFollowsFlow)lift+=(heading.Y>0?model.UpForce:-model.DownForce)/model.Mass;
        float horizontal=model.ForceFor(heading.X)/model.Mass;
        float vertical=heading.Y>0?lift:-lift;
        Vector2 entryFlow=Sample(fields,start);
        float lossX=0,lossY=0;
        for(int i=0;i<=4;i++)
        {
            Vector2 force=i==0?entryFlow:Sample(fields,start+heading*(lead*.25f*i));
            lossX=Math.Max(lossX,-heading.X*force.X);
            lossY=Math.Max(lossY,-heading.Y*force.Y);
        }
        if(!(horizontal>.01f && vertical>.01f))return desired;
        bool sideways=lossX*vertical>lossY*horizontal;
        float opposition=sideways?lossX:lossY;
        float authority=sideways?horizontal:vertical;
        if(!(opposition>.02f) || opposition<authority*.55f)return desired;
        var upstream=sideways?new Vector2(Math.Sign(heading.X),0):new Vector2(0,Math.Sign(heading.Y));
        Vector2 normal=new(-upstream.Y,upstream.X);
        // Keep making headway, but move across the flow before it cancels
        // forward speed. A side that ends in a wall is not an escape.
        // A vessel already being swept back needs a way out of the local
        // flow, even if a more distant bend prevents a straight crossing.
        if(Vector2.Dot(upstream,state.Velocity)<speed*.25f &&
            -Vector2.Dot(upstream,entryFlow)>authority)
            lead=Math.Min(lead,Math.Max(12,speed*5));
        var scene=GeometryIndex.Get(edges);
        float duration=lead/speed;
        // Preserve the along-flow component. A weak reverse drive or a
        // partially flooded tank may only allow part of a transverse turn.
        float negative=RouteLookahead.SpeedAlong(model,-normal);
        float positive=RouteLookahead.SpeedAlong(model, normal);
        float transverseSpeed=Vector2.Dot(desired,normal);
        float drag=sideways?model.DragY:model.DragX;
        float reserve=authority*.65f;
        Vector2 guide=desired;
        float best=float.PositiveInfinity;
        for(int i=-8;i<=8;i++)
        {
            float limit=i<0?negative+transverseSpeed:positive-transverseSpeed;
            float lateral=Math.Clamp(limit,0,speed)*i*.125f;
            Vector2 candidate=desired+normal*lateral;
            Vector2 travel=candidate*duration;
            if(Vector2.Dot(travel,offset)<=0 || Vector2.Dot(travel,heading)<=0)continue;
            Vector2 end=start+travel;
            float transverse=Vector2.Dot(offset,normal);
            if(Math.Abs(transverse)>.2f*distance && Vector2.Dot(travel,normal)*transverse<transverse*transverse*lead/distance*.85f)continue;
            float cost=Math.Abs(lateral)*.32f/speed;
            // A diversion must also be sustainable across the original course.
            // SpeedAlong is the directional terminal speed in still water, so
            // drag*v² is the available drive, including asymmetric thrust/lift.
            float across=Vector2.Dot(candidate,normal);
            float terminal=across<0?negative:positive;
            float available=drag*terminal*terminal;
            float margin=available-drag*across*across;
            Vector2 side=normal*Math.Sign(across);
            for(int j=0;j<=4;j++)
            {
                var field=j==0?entryFlow:Sample(fields,start+travel*(.25f*j));
                if(j>0)cost+=Math.Max(0,-Vector2.Dot(upstream,field)-reserve)/authority;
                float against=-Vector2.Dot(side,field);
                if(against<=0)continue;
                if(against>margin){cost=float.PositiveInfinity;break;}
                cost+=against/available*(Math.Abs(lateral)/speed);
            }
            if(cost>=best)continue;
            bool clear=true;
            foreach(var e in scene.Query(hull,start,end,duration:duration,clearance:2))
                if(!GeometrySweep.SafeMotion(hull,start,end,e,0,duration,2)){clear=false;break;}
            if(!clear)continue;
            best=cost;guide=candidate;
        }
        return guide;
    }

    // At a stand-off objective the last point is flexible. Shorten only the
    // surveyed end of the route, without a new turn or a shortcut. Opposing
    // currents need not peak together, so do not rely on cancellation.
    internal static Vector2[] StandOff(PhysicsSnapshot snapshot,Vector2[] path,Vector2 signal,float radius,
        ReadOnlySpan<RouteFlow> peaks)
    {
        var model=snapshot.Model;
        if(peaks.IsEmpty || path.Length==0 || !model.CanControlDepth() || !(radius>0))return path;
        float rise=PhysicsPredictor.Buoyancy(model,model.FixedWaterVolume+model.MinimumBallastTarget*model.BallastVolume);
        float sink=-PhysicsPredictor.Buoyancy(model,model.FixedWaterVolume+model.MaximumBallastTarget*model.BallastVolume);
        if(!model.LiftFollowsFlow){rise+=model.UpForce/model.Mass;sink+=model.DownForce/model.Mass;}
        var positive=new Vector2(model.ForceFor(-1)/model.Mass,sink);
        var negative=new Vector2(model.ForceFor(1)/model.Mass,rise);
        if(Load(peaks,path[^1],positive,negative)<1)return path;
        float remaining=Math.Min(60,radius*.35f);
        for(int i=path.Length-1;i>=0 && remaining>0;i--)
        {
            var next=i>0?path[i-1]:snapshot.State.Position;
            var back=next-path[i];
            float length=back.Length();
            if(!(length>.01f))continue;
            float limit=Math.Min(remaining,length);
            for(float travel=0;travel<limit;)
            {
                travel=Math.Min(limit,travel+2);
                var point=path[i]+back*(travel/length);
                if(Vector2.DistanceSquared(point,signal)<radius*radius ||
                    Load(peaks,point,positive,negative)>.6f)continue;
                var shortened=path[..(i+1)];
                shortened[i]=point;
                return shortened;
            }
            remaining-=length;
        }
        return path;
    }

    private static float Load(ReadOnlySpan<RouteFlow> fields,Vector2 point,Vector2 positive,Vector2 negative)
    {
        Vector2 up=default,down=default;
        foreach(var f in fields)
        {
            float distance=Vector2.Distance(point,f.Center);
            if(distance>=f.Radius)continue;
            var a=f.Acceleration*(1-distance/f.Radius);
            up+=Vector2.Max(a,Vector2.Zero);down+=Vector2.Max(-a,Vector2.Zero);
        }
        var ratio=Vector2.Max(up/positive,down/negative);
        return Math.Max(ratio.X,ratio.Y);
    }

    internal static Vector2 Sample(ReadOnlySpan<RouteFlow> fields,Vector2 point)
    {
        Vector2 sum=default;
        foreach(var f in fields)
        {
            float distance=Vector2.Distance(point,f.Center);
            if(distance<f.Radius)sum+=f.Acceleration*(1-distance/f.Radius);
        }
        return sum;
    }
}
