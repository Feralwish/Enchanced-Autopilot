using System.Numerics;
namespace EnhancedAutopilot.Prototype;
internal readonly record struct DockingGeometry(Vector2 Offset,Vector2 Port,Vector2 Normal,Vector2 Tolerance,float Gap)
{
    internal Vector2 PortVelocity {get;init;}
    internal float StagingLimitX {get;init;}=float.PositiveInfinity;
    // At a variable supply voltage the estimated stopping speed can rise and
    // fall much faster than the hull can accelerate. Apply losses immediately.
    // During recovery let the approach speed rise at the actual drive rate.
    internal static float StageLimit(PhysicsModel model,float displacement,float previous,float elapsed)
    {
        if(!model.CanPredict || !float.IsFinite(displacement) || !(elapsed>0) ||
            !float.IsFinite(elapsed))return float.PositiveInfinity;
        float allowed=RouteFollower.ApproachSpeedX(model,displacement);
        float step=model.ForceFor(displacement)/model.Mass*Math.Min(elapsed,.5f);
        return Math.Min(allowed,previous+step);
    }
    internal DockingGeometry After(float seconds)=>this with {Port=Port+PortVelocity*seconds};
    internal Vector2 FinalAdjustment {get;init;}
    private Vector2 NominalFinal=>Port-Offset-Normal*Gap;
    public Vector2 Final=>NominalFinal+FinalAdjustment;
    internal Vector2 LockedPosition(float gap)=>Port-Offset-Normal*gap;
    // The game centres the hatches when the joint locks. Reaching the edge
    // of the signal tolerance alone does not prove that the hull fits there.
    internal bool TryMissionPose(float gap,Func<Vector2,Vector2,bool> clear,out DockingGeometry pose)
    {
        var stage=Staging;
        var locked=LockedPosition(gap);
        pose=this;
        if(!float.IsFinite(gap) || gap<0 || !clear(locked,locked))return false;
        return TryClosingPose(end=>clear(stage,end) && clear(end,locked),out pose);
    }
    // Port orientation determines the final gap. The open approach to a
    // recessed port can run across that orientation instead of along it.
    internal Vector2? EntryDirection {get;init;}
    internal Vector2 ApproachNormal=>EntryDirection??Normal;
    internal float StagingDistance {get;init;}=10;
    public Vector2 Staging=>NominalFinal-ApproachNormal*StagingDistance;

    // A sweep may legitimately leave initial contact. A proposed stand, unlike
    // the craft's actual starting point, must also be clear while stationary.
    // In a shallow channel shorten only the approach leg, never the port gap.
    private bool TryCarrierStand(Func<Vector2,Vector2,bool> clear,out DockingGeometry result)
    {
        for(float distance=10;distance>=2.5f;distance-=2.5f)
        {
            var pose=this with {StagingDistance=distance};
            if(!clear(pose.Staging,pose.Staging) || !clear(pose.Staging,pose.Final))continue;
            result=pose;
            return true;
        }
        result=default;
        return false;
    }
    // A lateral entry uses the free width of the port, not the longitudinal
    // standoff chosen for open approaches. Keep the centre line constant from
    // staging to capture so the craft does not turn inside a narrow berth.
    internal bool TryCarrierEntry(Vector2 position,float coupledGap,
        Func<Vector2,Vector2,bool> clear,out DockingGeometry result)
    {
        var normal=Normal;
        var side=new Vector2(-normal.Y,normal.X);
        if(Vector2.Dot(side,position-Final)>0)side=-side;
        var primary=this with{EntryDirection=normal};
        if(primary.TryCarrierStand(clear,out result))return true;
        float along=Vector2.Dot(Tolerance,Vector2.Abs(normal));
        float across=Vector2.Dot(Tolerance,Vector2.Abs(side));
        float gap=Math.Clamp(float.IsFinite(coupledGap)?coupledGap:Gap,0,along*.95f);
        foreach(var axis in new[]{side,-side})
        {
            foreach(float distance in new[]{gap*.85f,gap,along*.35f,along*.6f,along*.85f,along*.15f})
            {
                var candidate=this with{EntryDirection=axis,Gap=distance,FinalAdjustment=-axis*(across*.75f)};
                if(candidate.InRange(candidate.Final) && candidate.TryCarrierStand(clear,out result))return true;
            }
        }
        var reverse=this with{EntryDirection=-normal,Gap=gap};
        if(reverse.TryCarrierStand(clear,out result))return true;
        // Fine variations are only needed after testing the direct faces.
        return clear(primary.Staging,primary.Staging) && primary.TryClosingPose(end=>clear(primary.Staging,end),out result);
    }

    internal bool TryClosingPose(Func<Vector2,bool> clear,out DockingGeometry result)
    {
        Vector2 tangent=new(-Normal.Y,Normal.X);
        float normalTolerance=Vector2.Dot(Vector2.Abs(Normal),Tolerance);
        float tangentTolerance=Vector2.Dot(Vector2.Abs(tangent),Tolerance);
        float slack=Math.Max(0,normalTolerance-Gap);
        if(Normal.Y>0)
        {
            // Enter the native docking range without lifting the roof farther
            // under the station. Leave a small reserve against vertical drift.
            float retreat=Math.Max(0,slack-Math.Clamp(slack*.1f,.01f,.04f));
            var first=this with{FinalAdjustment=-Normal*retreat};
            if(InRange(first.Final) && clear(first.Final)){result=first;return true;}
        }
        if(clear(Final)){result=this;return true;}
        float extra=slack*.98f;
        float outer=Math.Max(0,slack-.005f);
        foreach(float retreat in new[]{extra*.5f,extra,outer,0})
        foreach(float side in new[]{0f,.45f,-.45f,.9f,-.9f})
        {
            var candidate=this with{FinalAdjustment=-Normal*retreat+tangent*(side*tangentTolerance)};
            if(candidate.Final==Final || !candidate.InRange(candidate.Final) || !clear(candidate.Final))continue;
            result=candidate;
            return true;
        }
        result=this;return false;
    }
    internal float CollisionClearance(ObstacleEdge edge,bool closing,bool joint=false)=>
        edge.DockingFixture && closing && (Normal.Y>0 || joint) ? 0f : .01f;

    public Vector2 Error(Vector2 vessel)=>Port-(vessel+Offset);
    public bool InRange(Vector2 vessel)=>Math.Abs(Error(vessel).X)<=Tolerance.X && Math.Abs(Error(vessel).Y)<=Tolerance.Y;
    internal DockingGeometry WaitingAt(Vector2 position)
    {
        var center=Port-Offset;
        var reserve=Vector2.Min(Tolerance*.2f,new(.12f));
        var limits=Tolerance-reserve;
        var target=Vector2.Clamp(position,center-limits,center+limits);
        return this with{FinalAdjustment=target-NominalFinal};
    }

    internal float UpdateWaitingTrim(PhysicsState state,float trim,float elapsed)
    {
        float error=Final.Y-state.Position.Y;
        float rate=Math.Clamp(error*.8f-(state.Velocity.Y-PortVelocity.Y)*2f,-1.5f,1.5f);
        return Math.Clamp(trim+rate*elapsed,-14f,14f);
    }

    internal Vector2 WaitingCommand(PhysicsModel model,PhysicsState state,float trim)
    {
        var command=CommandTo(model,state,Final,PortVelocity);
        command.Y=Math.Clamp(command.Y+trim,-100,100);
        return command;
    }

    public Vector2 Goal(bool final)=>final?Final:Staging;
    // Commit near the selected port; a monster or subsequent push must not restart a chase.
    public bool ShouldCommit(Vector2 position,bool committed)
        =>committed || InRange(position) || Vector2.DistanceSquared(position,Final)<=25*25;
    internal bool ShouldCommit(PhysicsSnapshot snapshot,bool closing,bool transiting)
    {
        var state=snapshot.State;
        if(ShouldCommit(state.Position,closing))return true;
        if(transiting || !snapshot.Model.CanPredict)return false;
        // Once the entry is clear, the same braking envelope that governs
        // staging must also prevent competing manoeuvres from reaccelerating
        // through it. Keep the normal capture radius for a distant parallel pass.
        var toStage=Staging-state.Position;
        float vx=state.Velocity.X-PortVelocity.X;
        return Math.Abs(toStage.Y)<=25 && NeedsBrakingX(snapshot.Model,toStage.X,vx);
    }
    public bool CanClose(Vector2 position,Vector2 velocity)
    {
        velocity-=PortVelocity;
        var delta=position-Staging;
        var axis=ApproachNormal;
        Vector2 tangent=new(-axis.Y,axis.X);
        return Math.Abs(Vector2.Dot(delta,tangent))<Math.Min(.25f,Math.Max(.08f,Vector2.Dot(Vector2.Abs(tangent),Tolerance)*.6f)) &&
            Math.Abs(Vector2.Dot(delta,axis))<2 && Math.Abs(Vector2.Dot(velocity,tangent))<.12f && Math.Abs(Vector2.Dot(velocity,axis))<.3f;
    }
    // At a vertical berth, pumps can start responding while the engine is
    // already arresting the last lateral drift. Require the whole forecast
    // inside the port width and a settled lateral position before leaving
    // staging. The caller still checks the corridor and swept hull.
    internal bool CanBeginClosing(PhysicsSnapshot snapshot)
    {
        var state=snapshot.State;
        if(CanClose(state.Position,state.Velocity))return true;
        if(Normal.Y==0 || ApproachNormal!=Normal || !snapshot.Model.CanPredict ||
            Math.Abs(state.Position.Y-Staging.Y)>=2 || Math.Abs(state.Velocity.Y-PortVelocity.Y)>=.3f ||
            Math.Abs(Error(state.Position).X)>=Tolerance.X ||
            (Final.X-state.Position.X)*(state.Velocity.X-PortVelocity.X)<=0)return false;
        float band=Math.Min(.25f,Math.Max(.08f,Tolerance.X*.6f));
        bool settled=false;
        for(int i=1;i<=12;i++)
        {
            var pose=After((i-1)*.25f);
            state=PhysicsPredictor.Step(snapshot.Model,state,pose.Command(snapshot.Model,state,true),.25f);
            var projected=After(i*.25f);
            if(!state.IsFinite || Math.Abs(projected.Error(state.Position).X)>=Tolerance.X)return false;
            bool aligned=Math.Abs(state.Position.X-projected.Final.X)<band && Math.Abs(state.Velocity.X-PortVelocity.X)<.12f;
            if(!settled && Math.Abs(state.Position.Y-projected.Staging.Y)>=2 || settled && !aligned)return false;
            settled=aligned;
        }
        return settled;
    }
    private float SpeedTowardPort(PhysicsState state)=>(state.Velocity.Y-PortVelocity.Y)*Normal.Y;

    private float VerticalClosingSpeed(PhysicsState state)
    {
        if(Normal.Y==0)return 0;
        var error=Error(state.Position);
        float remaining=(Final.Y-state.Position.Y)*Normal.Y;
        return remaining>0 && Math.Abs(error.X)<=Tolerance.X?Math.Clamp(remaining*.5f,.06f,.25f):0;
    }

    // Learn the extra trim needed from actual motion. A boat can reach almost
    // neutral buoyancy a short way outside the native coupling range.
    internal float UpdateClosingTrim(PhysicsState observed,float trim,float elapsed)
    {
        float speed=VerticalClosingSpeed(observed);
        if(speed<=0 || InRange(observed.Position))return trim;
        float rate=Math.Clamp((speed-SpeedTowardPort(observed))*5f,-1.5f,1.5f);
        return Math.Clamp(trim+rate*elapsed,0,14f);
    }

    public Vector2 Command(PhysicsModel model,PhysicsState state,bool final,float closingTrim=0)
    {
        Vector2 target=Goal(final),error=target-state.Position;
        if(final)
        {
            Vector2 slack=Tolerance-Vector2.Abs(Error(Final));
            Vector2 deadband=Vector2.Min(new(.03f),Vector2.Max(new(.005f),slack*.2f));
            if(Math.Abs(error.X)<deadband.X)target.X=state.Position.X;
            if(Math.Abs(error.Y)<deadband.Y)target.Y=state.Position.Y;
        }
        var command=CommandTo(model,state,target,PortVelocity,final?float.PositiveInfinity:StagingLimitX);
        float speed=final?VerticalClosingSpeed(state):0;
        // Water entering during the last rise can stop the vessel short while
        // the pumps are still chasing a braking target. Lead by at most the
        // unserved drain request, never past neutral or into the capture band.
        if(speed>0 && Normal.Y>0 && command.Y>0 && error.Y<=Tolerance.Y && !InRange(state.Position) &&
            model.CanPredict && model.HasBallast && !model.DirectVertical && model.FixedWaterVolume>0)
        {
            float rise=SpeedTowardPort(state);
            float deceleration=-PhysicsPredictor.Buoyancy(model,state.WaterVolume);
            if(rise>0 && rise*rise<2*deceleration*error.Y)
            {
                float neutral=PhysicsPredictor.VerticalCommand(model,0);
                float tank=model.BallastVolume*model.NeutralBallastLevel;
                if(neutral>command.Y && tank>0)
                {
                    float excess=(state.WaterVolume-model.FixedWaterVolume)/tank-(1-command.Y*.01f);
                    command.Y=Math.Min(neutral,command.Y+Math.Clamp(excess*100,0,5));
                }
            }
        }
        if(speed>0 && closingTrim>0)
        {
            // Fade through the coupling band. Dropping trim at the first
            // qualifying frame can make a biased boat drift back out of range.
            float remaining=(Final.Y-state.Position.Y)*Normal.Y;
            float depth=Math.Max(.01f,Tolerance.Y-Math.Abs(Error(Final).Y));
            float scale=Math.Clamp((speed-SpeedTowardPort(state))/speed,0,1)*Math.Clamp(remaining/depth,0,1);
            command.Y=Math.Clamp(command.Y+Normal.Y*closingTrim*scale,-100,100);
        }
        return command;
    }
    // At rest on a shelf, a neutral fill target can make the less flooded
    // tanks take in water while the other pumps are already at full drain.
    // Use the pump response band only while ballast alone keeps the boat
    // negatively buoyant, even if all other compartments drain immediately.
    internal static Vector2 BlockedBrake(PhysicsModel model,PhysicsState state,Vector2 aim)
    {
        var brake=PhysicsPredictor.BrakeCommand(model,state);
        if(!model.CanPredict || !model.HasBallast || model.DirectVertical || !state.IsFinite ||
            !(aim.Y>state.Position.Y) || state.Velocity.Y>0 || !float.IsFinite(aim.Y))return brake;
        float tank=state.WaterVolume-model.FixedWaterVolume;
        float excess=tank-.07f*model.TotalHullVolume;
        // Planning normally runs every 0.2 s. Reserve more than two full
        // updates of pump capacity and never override a stronger brake.
        float spare=excess-model.PumpFlowPerSecond*.5f;
        if(spare<=0 || tank>model.BallastVolume)return brake;
        float neutral=Math.Clamp((.07f*model.TotalHullVolume-model.FixedWaterVolume)/model.BallastVolume,0,1);
        float lead=Math.Min(.1f,spare/model.BallastVolume);
        float target=Math.Max(model.MinimumBallastTarget,neutral-lead);
        brake.Y=Math.Max(brake.Y,PhysicsPredictor.CommandForTank(model,target));
        return brake;
    }

    internal static Vector2 CommandTo(PhysicsModel model,PhysicsState state,Vector2 target,Vector2 portVelocity=default,
        float closingLimitX=float.PositiveInfinity)
    {
        float? approachSpeed=null;
        if(model.CanPredict)
        {
            float dy=target.Y-state.Position.Y;
            float vy=SafeApproachSpeedY(model,dy,out float reaction);
            approachSpeed=Math.Clamp(dy/reaction,-vy,vy);
        }
        return PositionKeeper.Command(model,state,target,approach:true,targetVelocity:portVelocity,verticalClosingSpeed:approachSpeed,
            closingLimitX:closingLimitX);
    }
    // Keep correcting the distance from the port face while arresting lateral drift.
    // At an upper port this lets a rising vessel dive beneath the station overhang.
    internal Vector2 ApproachCommand(PhysicsModel model,PhysicsState state,Vector2 aim,bool brakeAcross,bool brakeNormal=false)
    {
        var command=CommandTo(model,state,aim,PortVelocity,StagingLimitX);
        if(!brakeAcross&&!brakeNormal)return command;
        var brake=PhysicsPredictor.BrakeCommand(model,state);
        if(brakeAcross&&brakeNormal)return brake;
        bool brakeHorizontal=ApproachNormal.Y!=0?brakeAcross:brakeNormal;
        return brakeHorizontal?new(brake.X,command.Y):new(command.X,brake.Y);
    }

    internal bool TangentialApproach(Vector2 offset,out bool preferred)
    {
        var tangent=new Vector2(-ApproachNormal.Y,ApproachNormal.X);
        float error=Math.Abs(Vector2.Dot(offset,tangent));
        bool misaligned=error>Vector2.Dot(Tolerance,Vector2.Abs(tangent));
        preferred=misaligned&&error>Math.Abs(Vector2.Dot(offset,ApproachNormal));
        return misaligned;
    }

    internal float? ApproachConflict(PhysicsSnapshot snapshot,Vector2 aim,bool brakeAcross,
        Func<Vector2,Vector2,float,float,bool> clear,bool brakeNormal=false)
    {
        var state=snapshot.State;
        // Test the steering command for three seconds, then its lateral braking
        // trajectory. Both passes keep the real ballast lag and engine inertia.
        for(float t=0;t<25;)
        {
            bool braking=t>=3;
            float dt=braking?.5f:.25f;
            var command=ApproachCommand(snapshot.Model,state,aim+PortVelocity*Math.Min(t,3),brakeAcross || braking,brakeNormal);
            var next=PhysicsPredictor.Step(snapshot.Model,state,command,dt);
            if(!next.IsFinite || !clear(state.Position,next.Position,t,dt))return t;
            float across=ApproachNormal.Y!=0?next.Velocity.X:next.Velocity.Y;
            if(braking && (brakeNormal?next.Velocity.LengthSquared()<.01f:Math.Abs(across)<.10f))break;
            state=next;t+=dt;
        }
        return null;
    }
    internal const float EngineReaction=RouteFollower.EngineReaction;
    internal static bool NeedsBrakingX(PhysicsModel model,float distance,float velocity) =>
        velocity*distance>0 && Math.Abs(velocity)>=RouteFollower.ApproachSpeedX(model,distance);
    internal static float SafeApproachSpeedY(PhysicsModel model,float distance,out float reaction)
    {
        reaction=Math.Max(2,model.FillSeconds*.3f)*2;
        float buoyancy=distance>=0?(model.FixedWaterVolume+model.BallastVolume)/model.TotalHullVolume-.07f:
            .07f-model.FixedWaterVolume/model.TotalHullVolume;
        float stopAcceleration=Math.Max(.05f,buoyancy*(distance>=0?10:20)*.8f);
        return RouteFollower.ApproachSpeed(Math.Abs(distance),stopAcceleration,reaction);
    }
}

// Per port pair. Prefer a verified slide along a shelf while the direct
// approach flickers clear. Never cache clearance or a command between frames.
internal struct StagingPassage
{
    private double slideUntil;

    internal float? Select(DockingGeometry pose,PhysicsSnapshot snapshot,Vector2 aim,
        Func<Vector2,Vector2,float,float,bool> clear,double now,bool staging,
        out bool brakeAcross,out bool brakeNormal,Func<bool>? movingConflict=null)
    {
        brakeAcross=brakeNormal=false;
        if(!staging)slideUntil=0;
        var direct=pose.ApproachConflict(snapshot,aim,false,clear);
        if(direct==null && now>=slideUntil)return null;

        bool misaligned=pose.TangentialApproach(aim-snapshot.State.Position,out var tangentFirst);
        if(direct==null)
        {
            // Release immediately when aligned or if the slide itself becomes
            // unsafe. The direct command was verified in this very update.
            if(tangentFirst && pose.ApproachConflict(snapshot,aim,false,clear,true)==null)
                brakeNormal=true;
            else slideUntil=0;
            return null;
        }

        brakeNormal=tangentFirst;
        brakeAcross=!brakeNormal;
        var conflict=pose.ApproachConflict(snapshot,aim,brakeAcross,clear,brakeNormal);
        if(conflict!=null && misaligned)
        {
            (brakeAcross,brakeNormal)=(brakeNormal,brakeAcross);
            conflict=pose.ApproachConflict(snapshot,aim,brakeAcross,clear,brakeNormal);
        }
        // A shelf can flicker at the edge of a survey. A moving obstruction
        // can actually depart between frames, so keep no preference for it.
        slideUntil=staging && tangentFirst && brakeNormal && conflict==null && movingConflict?.Invoke()!=true
            ? now+DockingGeometry.EngineReaction*.5 : 0;
        return conflict;
    }
}
