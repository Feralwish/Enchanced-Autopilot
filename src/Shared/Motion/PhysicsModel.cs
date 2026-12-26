using System;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Immutable response snapshots. No live engine or pump references are used by forecasts.
internal interface ICoupledDrive
{
    float Force(float command,float limit,float targetLevel,float flow);
    bool UsesFlow { get; }
}

internal interface ILiftResponse
{
    float Force(float levelOrFlow);
}

/// <summary>Snapshot of native forces. Positions/velocities are simulation units; water uses native hull-volume units.</summary>
internal sealed record PhysicsModel
{
    public float Mass { get; init; }
    public float HorizontalForce { get; init; }
    // The grid, rather than the selected cruising profile, limits this forecast.
    public bool SupplyLimited { get; init; }
    // HorizontalForce remains the conservative bound for direction-agnostic checks.
    public float? ForwardForce { get; init; }
    public float? ReverseForce { get; init; }
    public bool LiftFollowsFlow { get; init; }
    public float UpForce { get; init; }
    public float DownForce { get; init; }
    // Scale for measured force while a booster is winding down. It never
    // contributes to the authority used to plan a turn or a stop.
    internal float ResidualLiftScale { get; init; }
    internal float MeasuredLiftScale(float force)
    {
        float authority=force<0?DownForce:UpForce;
        return authority>0?authority:ResidualLiftScale;
    }
    internal ICoupledDrive? CoupledDrive { get; init; }
    internal ILiftResponse? LiftResponse { get; init; }
    public float ForceFor(float command) => (command < 0 ? ReverseForce : ForwardForce) ?? HorizontalForce;
    public float HorizontalSpeedFor(float command) => CanPredict ? MathF.Sqrt(ForceFor(command) / Mass / DragX) : 0;
    internal float VerticalSpeedFor(float direction)
    {
        if(!CanPredict)return 0;
        // Flow-linked drives stop at the tank target and cannot sustain speed.
        float water=FixedWaterVolume+BallastVolume*(direction>0?MinimumBallastTarget:MaximumBallastTarget);
        float acceleration=PhysicsPredictor.Buoyancy(this,water)*(direction>0?1:-1);
        if(!LiftFollowsFlow)acceleration+=(direction>0?UpForce:DownForce)/Mass;
        return MathF.Sqrt(Math.Max(0,acceleration)/DragY);
    }
    public float StoppingDistanceX(float velocity) => velocity * velocity * Mass / (2 * Math.Max(1,ForceFor(-velocity)));
    internal float SignalDelayX { get; init; }
    internal float SignalDelayY { get; init; }
    internal const float DriveResponseRate=10;
    internal float BrakingReserveX(PhysicsState state)
    {
        float speed=Math.Abs(state.Velocity.X);
        if(speed==0)return 0;
        // Account for residual drive above the new limit during a reversal.
        // Integrate the excess impulse of the first-order drive conservatively,
        // without relying on drag or assuming forward and reverse are alike.
        float brake=ForceFor(-state.Velocity.X);
        float force=state.EngineFraction*ForceFor(state.EngineFraction)*Math.Sign(state.Velocity.X);
        float excess=Math.Max(0,force+brake)/(Mass*DriveResponseRate);
        return (speed+excess)*(speed+excess)*Mass/(2*brake);
    }

    internal float BallastReversalDelay(PhysicsState state)
    {
        if(!HasBallast || !float.IsFinite(state.Velocity.Y) || state.Velocity.Y==0)return 0;
        // Only water on the wrong side of physical neutral delays braking.
        // Include excess water in pressurised tanks, but never pump out leaks.
        float brake=-Math.Sign(state.Velocity.Y);
        float neutral=.07f*TotalHullVolume;
        float difference=(state.WaterVolume-Math.Max(FixedWaterVolume,neutral))*brake;
        float unassisted=Math.Max(0,difference)/PumpFlowPerSecond;
        if(!float.IsFinite(unassisted))return 0;
        if(!DirectVertical || !CanPredict || !state.IsFinite || (state.WaterVolume-neutral)*brake<=0)return unassisted;
        return AssistedReversalDelay(state,brake,unassisted);
    }

    private float AssistedReversalDelay(PhysicsState state,float brake,float unassisted)
    {
        float target=brake>0?MinimumBallastTarget:MaximumBallastTarget;
        float water=Math.Max(0,state.WaterVolume-FixedWaterVolume);
        float force=state.VerticalEngineFraction*MeasuredLiftScale(state.VerticalEngineFraction);
        float elapsedTicks=0;
        // Step rounds the pump request to whole percentages. Advance each
        // constant-flow interval in one operation, independent of tank size.
        // A normal reversal ends in the first interval at full pump speed.
        for(int band=0;band<=100;band++)
        {
            float error=(target-water/BallastVolume)*1000;
            float percent=MathF.Round(Math.Clamp(error,-100,100));
            float flow=percent/100;
            float demand=LiftFollowsFlow?-flow:brake;
            float lift=LiftResponse?.Force(LiftFollowsFlow?flow:target)??demand*(demand>0?UpForce:DownForce);
            if(!float.IsFinite(lift))return unassisted;
            float delta=flow*PumpFlowPerSecond/60;
            // Advance until the request rounds to the next percentage.
            // At zero flow allow two seconds for residual thrust to settle.
            float span=(Math.Abs(error)-Math.Abs(percent)+.5f)*BallastVolume/1000;
            float ticks=delta==0?120:Math.Max(1,MathF.Ceiling(span/Math.Abs(delta)));
            if(!float.IsFinite(ticks))break;
            // Closed form of Step's 60 Hz drive response. Ignore drag and
            // currents when checking whether the vessel can actively brake.
            float Water(float n)=>Math.Clamp(water+delta*n,0,Math.Max(BallastVolume,water));
            float Force(float n)=>lift+(force-lift)*MathF.Pow(1-DriveResponseRate/60,n);
            bool Brakes(float n)
            {
                float actual=Force(n);
                float cap=actual>0?UpForce:DownForce;
                float motor=cap>0 && Math.Abs(actual/cap)>.01f?actual/Mass:0;
                return brake*(PhysicsPredictor.Buoyancy(this,FixedWaterVolume+Water(n))+motor)>0;
            }
            // Residual lift can brake immediately even as the pump stops.
            if(band==0 && Brakes(1))return 0;
            if(Brakes(ticks))
            {
                float low=0,high=ticks;
                for(int i=0;i<16 && high-low>1;i++)
                {
                    float middle=MathF.Floor((low+high)*.5f);
                    if(Brakes(middle))high=middle;else low=middle;
                }
                return (elapsedTicks+high)/60;
            }
            if(delta==0)break;
            force=Force(ticks);
            water=Water(ticks);
            elapsedTicks+=ticks;
        }
        // No demonstrated reversal. Keep a finite reserve for routing even
        // when the reachable tank limit leaves the vessel unable to brake.
        return float.IsFinite(FillSeconds)?Math.Max(unassisted,FillSeconds):unassisted;
    }
    public float FillSeconds => PumpFlowPerSecond > 0 ? BallastVolume / PumpFlowPerSecond : 0;
    public bool DirectVertical => UpForce > 0 || DownForce > 0;
    public bool HasBallast => BallastVolume > 0 && PumpFlowPerSecond > 0;
    public float EngineDeadzone { get; init; } = .01f;
    public float DragX { get; init; } = .01f;
    public float DragY { get; init; } = .05f;
    public float TotalHullVolume { get; init; }
    public float FixedWaterVolume { get; init; }
    public float BallastVolume { get; init; }
    public float PumpFlowPerSecond { get; init; }
    public float NeutralBallastLevel { get; init; } = .5f;
    public float MinimumBallastTarget { get; init; }
    public float MaximumBallastTarget { get; init; } = 1;
    // Route and ice forecasts must expire even when only the stronger
    // direction changed and the conservative force stayed the same.
    internal bool ForecastChanged(PhysicsModel? old)
    {
        if(old==null)return true;
        static bool Changed(float a,float b,float tolerance)=>Math.Abs(a-b)>Math.Max(.0001f,Math.Abs(b)*tolerance);
        return Changed(Mass,old.Mass,.05f)||Changed(ForceFor(1),old.ForceFor(1),.05f)||
            Changed(ForceFor(-1),old.ForceFor(-1),.05f)||Changed(UpForce,old.UpForce,.05f)||
            Changed(DownForce,old.DownForce,.05f)||LiftFollowsFlow!=old.LiftFollowsFlow||SupplyLimited!=old.SupplyLimited||
            (LiftResponse==null)!=(old.LiftResponse==null)||(CoupledDrive==null)!=(old.CoupledDrive==null)||
            Changed(PumpFlowPerSecond,old.PumpFlowPerSecond,.1f)||Changed(BallastVolume,old.BallastVolume,.01f)||
            Changed(TotalHullVolume,old.TotalHullVolume,.01f)||Changed(DragX,old.DragX,.1f)||
            Changed(DragY,old.DragY,.1f)||Changed(FixedWaterVolume,old.FixedWaterVolume,.01f)||
            Math.Abs(SignalDelayX-old.SignalDelayX)>.05f||Math.Abs(SignalDelayY-old.SignalDelayY)>.05f||
            Math.Abs(NeutralBallastLevel-old.NeutralBallastLevel)>.01f||
            Math.Abs(MinimumBallastTarget-old.MinimumBallastTarget)>.01f||
            Math.Abs(MaximumBallastTarget-old.MaximumBallastTarget)>.01f;
    }
    public bool CanPredict => float.IsFinite(Mass) && Mass > 0 &&
        float.IsFinite(HorizontalForce) && HorizontalForce > 0 &&
        float.IsFinite(TotalHullVolume) && TotalHullVolume > 0 &&
        float.IsFinite(ForceFor(1)) && ForceFor(1) > 0 && float.IsFinite(ForceFor(-1)) && ForceFor(-1) > 0 &&
        float.IsFinite(UpForce) && UpForce >= 0 && float.IsFinite(DownForce) && DownForce >= 0 &&
        float.IsFinite(ResidualLiftScale) && ResidualLiftScale>=0 &&
        float.IsFinite(BallastVolume) && float.IsFinite(PumpFlowPerSecond) &&
        (HasBallast || BallastVolume == 0 && PumpFlowPerSecond == 0 && UpForce > 0 && DownForce > 0) &&
        float.IsFinite(FixedWaterVolume) && FixedWaterVolume >= 0 &&
        float.IsFinite(DragX) && DragX > 0 && float.IsFinite(DragY) && DragY > 0 &&
        float.IsFinite(NeutralBallastLevel) && MinimumBallastTarget >= 0 && MaximumBallastTarget <= 1 &&
        NeutralBallastLevel >= MinimumBallastTarget && NeutralBallastLevel <= MaximumBallastTarget;
    // A surviving pump is useful only if its reachable tank volume can
    // counter the fixed water in the other compartments in both directions.
    // Check vertical authority with the tanks at their attainable minimum.
    // Flood water outside the tanks is not removed by a steering command.
    // Bottom support and solver jitter around zero do not restore lift.
    // Use the same small drift band as the position keeper.
    internal bool CannotArrestDescent(float velocityY) =>
        CanPredict && velocityY<.04f && MaximumRiseAcceleration()<0;

    private float MaximumRiseAcceleration() =>
        PhysicsPredictor.Buoyancy(this,FixedWaterVolume+BallastVolume*MinimumBallastTarget)
        + (LiftFollowsFlow?0:UpForce/Mass);

    internal bool CanControlDepth()
    {
        if(!CanPredict)return false;
        float rise=MaximumRiseAcceleration();
        float sink=PhysicsPredictor.Buoyancy(this,FixedWaterVolume+BallastVolume*MaximumBallastTarget);
        // Flow-linked thrust vanishes as its tank target is reached.
        if(!LiftFollowsFlow)sink-=DownForce/Mass;
        return rise>0 && sink<0;
    }
    public float MaximumHorizontalSpeed => CanPredict ? MathF.Sqrt(HorizontalForce / Mass / DragX) : 0;
}

internal readonly record struct PhysicsState(Vector2 Position, Vector2 Velocity, float WaterVolume, float EngineFraction = 0, float VerticalEngineFraction = 0)
{
    public bool IsFinite => PhysicsPredictor.Finite(Position) && PhysicsPredictor.Finite(Velocity) &&
        float.IsFinite(WaterVolume) && float.IsFinite(EngineFraction) && float.IsFinite(VerticalEngineFraction);
}

internal readonly record struct PhysicsSnapshot(PhysicsModel Model, PhysicsState State);

// Compare consecutive observations, never a forecast. A change of ballast
// coverage can transfer water between the two counters without a leak.
internal sealed class BallastInflow
{
    private PhysicsModel? previous;
    private float lastWater,lastRate;
    private double lastTime,drainUntil;
    private float minimumCommand=-100;
    private bool draining;

    internal void Reset(){previous=null;lastRate=0;minimumCommand=-100;draining=false;}
    internal void Observe(PhysicsSnapshot snapshot,double now,bool sameLayout,bool pumpingOut=false)
    {
        var m=snapshot.Model;
        if(!m.CanPredict || !m.HasBallast || m.DirectVertical || !snapshot.State.IsFinite || !double.IsFinite(now))
        {Reset();return;}
        float water=snapshot.State.WaterVolume;
        bool sinking=snapshot.State.Velocity.Y<-.04f;
        float dt=(float)(now-lastTime);
        float rate=0,externalRate=0;
        if(sameLayout && previous is {} old && dt is >=.1f and <=.35f &&
            old.TotalHullVolume==m.TotalHullVolume && old.BallastVolume==m.BallastVolume &&
            old.NeutralBallastLevel==m.NeutralBallastLevel && old.MinimumBallastTarget==m.MinimumBallastTarget &&
            old.MaximumBallastTarget==m.MaximumBallastTarget)
        {
            externalRate=(m.FixedWaterVolume-old.FixedWaterVolume)/dt;
            rate=Math.Min(externalRate,(water-lastWater)/dt);
            if(pumpingOut && sinking && water-m.FixedWaterVolume<lastWater-old.FixedWaterVolume)
                rate=externalRate;
        }
        else draining=false;
        // A fast pump can hide a leak from the total-water counter. If the
        // vessel is already sinking, do not refill the just-drained tanks when
        // two consecutive observations predict loss of the remaining lift.
        float confirmed=Math.Min(rate,lastRate);
        // A pressurised tank may contain more water than its nominal volume.
        // Bound its attainable target without discarding the measured excess.
        float tank=Math.Max(water-m.FixedWaterVolume,0);
        float floor=m.BallastVolume*m.MinimumBallastTarget;
        float reserve=.07f*m.TotalHullVolume-m.FixedWaterVolume-floor;
        float seconds=Math.Min(5,(tank-floor)/m.PumpFlowPerSecond);
        bool excess=water>.07f*m.TotalHullVolume && tank>floor && reserve>0;
        // Even a smaller leak can consume the last reserve before emptying.
        bool risk=excess && confirmed>0 && confirmed*seconds>=reserve;
        // A brief lull in the leak is not proof that the tanks are empty.
        // Bridge it for the time the pumps need to remove the measured excess.
        // Never extend that window from re-filling the tanks themselves.
        bool inflow=risk || draining && externalRate>0;
        draining=excess && sinking && (inflow || draining && now<drainUntil);
        if(draining && inflow)
            drainUntil=now+Math.Min(seconds,(water-.07f*m.TotalHullVolume)/m.PumpFlowPerSecond);
        minimumCommand=draining ? PhysicsPredictor.VerticalCommand(m,0) :
            risk ? PhysicsPredictor.CommandForTank(m,Math.Min(1,tank/m.BallastVolume)) : -100;
        previous=m;lastWater=water;lastTime=now;lastRate=rate;
    }

    // At most request neutral buoyancy. Preserve lateral control and stronger drainage.
    internal Vector2 LimitFill(Vector2 command)=>new(command.X,Math.Max(command.Y,minimumCommand));
}

internal static class PhysicsPredictor
{
    public static bool Finite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);

    // All callers solve for the same equilibrium, including a vertical motor on the
    // ballast channel. Preserve the exact inverse on ordinary pump-only vessels.
    internal static float Buoyancy(PhysicsModel m, float water)
    {
        float b = .07f - water / m.TotalHullVolume;
        return (b > 0 ? 2 * b : Math.Max(b, -.5f)) * 10;
    }
    private static float TankTarget(PhysicsModel m, float y)
        => Math.Clamp(m.NeutralBallastLevel - y * (y >= 0 ? m.NeutralBallastLevel : 1 - m.NeutralBallastLevel),
            m.MinimumBallastTarget,m.MaximumBallastTarget);

    // A pump curve may saturate before the stick reaches its end stop. The
    // calibrated lift is measured at that same limit, not at an extrapolated 100%.
    private static float Lift(PhysicsModel m,float y)
    {
        if(!m.DirectVertical)return 0;
        if(m.LiftResponse is {} lift)return lift.Force(TankTarget(m,y));
        float neutral=m.NeutralBallastLevel;
        float span=y>=0 ? (neutral-m.MinimumBallastTarget)/Math.Max(.0001f,neutral)
                        : (m.MaximumBallastTarget-neutral)/Math.Max(.0001f,1-neutral);
        return Math.Clamp(y/Math.Max(.0001f,span),-1,1)*(y>=0 ? m.UpForce : m.DownForce);
    }

    internal static float VerticalCommand(PhysicsModel model, float acceleration)
    {
        if(model.DirectVertical && !model.LiftFollowsFlow && model.Mass > 0)
        {
            float low=-1,high=1;
            for(int i=0;i<13;i++)
            {
                float y=(low+high)*.5f;
                float water=model.FixedWaterVolume + model.BallastVolume*TankTarget(model,y);
                float predicted=Buoyancy(model,water) + Lift(model,y)/model.Mass;
                if(Math.Abs(predicted-acceleration)<.00001f)return y*100;
                if(predicted<acceleration)low=y;else high=y;
            }
            return (low+high)*50;
        }
        if(!model.HasBallast)return 0;
        float fraction=.07f - acceleration / (acceleration > 0 ? 20 : 10);
        float tank=Math.Clamp((fraction*model.TotalHullVolume - model.FixedWaterVolume)/model.BallastVolume,0,1);
        return CommandForTank(model,tank);
    }
    internal static float CommandForTank(PhysicsModel model,float tank)
    {
        float neutral=model.NeutralBallastLevel;
        return tank <= neutral ? (neutral > 0 ? (1 - tank / neutral) * 100 : 0)
            : (neutral < 1 ? -(tank - neutral) / (1 - neutral) * 100 : 0);
    }

    /// <summary>Native 60Hz force and ballast response, substepped to avoid large-step instability.</summary>
    public static PhysicsState Step(PhysicsModel model, PhysicsState state, Vector2 command, float dt) =>
        Step(model,state,command,dt,Vector2.Zero);
    internal static PhysicsState Step(PhysicsModel model,PhysicsState state,Vector2 command,float dt,Vector2 current)
    {
        if (!model.CanPredict || !state.IsFinite || !Finite(command) || !float.IsFinite(dt) || dt < 0 || dt > 1)
            return new PhysicsState(new Vector2(float.NaN), new Vector2(float.NaN), float.NaN);
        command = Vector2.Clamp(command, new Vector2(-100), new Vector2(100));
        int steps = Math.Max(1, (int)MathF.Ceiling(dt * 60));
        float h = dt / steps;
        float response=Math.Min(h*PhysicsModel.DriveResponseRate,1);
        float target=TankTarget(model,command.Y/100);
        float limit=model.ForceFor(command.X);
        float drive=model.CoupledDrive is {UsesFlow:false} coupled
            ? coupled.Force(command.X,limit,target,0) : command.X/100*limit;
        float lift=model.LiftFollowsFlow ? 0 : Lift(model,command.Y/100);
        float force=state.EngineFraction*model.ForceFor(state.EngineFraction);
        float vertical=state.VerticalEngineFraction*model.MeasuredLiftScale(state.VerticalEngineFraction);
        for (int i = 0; i < steps; ++i)
        {
            float water=model.FixedWaterVolume;
            if(model.HasBallast)
            {
                // Pressure can put a native tank over 100%. The target stays
                // bounded, but excess water must still take time to pump out.
                float ballastWater=Math.Max(0,state.WaterVolume-model.FixedWaterVolume);
                float flow=MathF.Round(Math.Clamp((target-ballastWater/model.BallastVolume)*1000,-100,100))/100;
                if(model.LiftFollowsFlow)lift=model.LiftResponse?.Force(flow)??-flow*(flow<0 ? model.UpForce : model.DownForce);
                if(model.CoupledDrive is {UsesFlow:true} linked)drive=linked.Force(command.X,limit,target,flow);
                water+=Math.Clamp(ballastWater+flow*model.PumpFlowPerSecond*h,0,Math.Max(model.BallastVolume,ballastWater));
            }
            // Interpolate actual force through zero, even when reverse thrust is weaker.
            force += (drive-force)*response;
            float engine=force/model.ForceFor(force);
            vertical += (lift-vertical)*response;
            float cap=model.MeasuredLiftScale(vertical);
            float vEngine=cap>0 ? vertical/cap : 0;
            var acceleration = new Vector2(
                (Math.Abs(engine) > model.EngineDeadzone ? force/model.Mass : 0) - model.DragX * state.Velocity.X * Math.Abs(state.Velocity.X),
                Buoyancy(model,water) + (Math.Abs(vEngine)>.01f ? vertical/model.Mass : 0) - model.DragY * state.Velocity.Y * Math.Abs(state.Velocity.Y));
            Vector2 velocity = state.Velocity + (acceleration+current) * h;
            state = new PhysicsState(state.Position + velocity * h, velocity, water, engine, vEngine);
        }
        return state;
    }

    public static Vector2 BrakeCommand(PhysicsModel model, PhysicsState state)=>BrakeCommand(model,state,default);
    internal static Vector2 BrakeCommand(PhysicsModel model, PhysicsState state,Vector2 current)
    {
        if (!state.IsFinite || !Finite(current)) return Vector2.Zero;
        // Preserve surviving braking axes when another actuator has failed.
        // The stopping tail must counter the acceleration sampled by the
        // same forecast. Select the motor direction after adding the load.
        float closing=state.Velocity.X+current.X*.5f;
        float braking=model.ForceFor(-closing);
        bool horizontal=float.IsFinite(model.Mass) && model.Mass>0 && float.IsFinite(braking) && braking>0;
        float x=horizontal ? Math.Clamp(-closing*model.Mass/(braking*.5f),-1,1)*100 : 0;
        bool vertical=float.IsFinite(model.TotalHullVolume) && model.TotalHullVolume>0 && float.IsFinite(model.BallastVolume) &&
            float.IsFinite(model.PumpFlowPerSecond) && (model.HasBallast || model.DirectVertical) && float.IsFinite(model.FixedWaterVolume) &&
            float.IsFinite(model.DragY) && model.DragY>=0 && float.IsFinite(model.NeutralBallastLevel) && model.NeutralBallastLevel>=0 && model.NeutralBallastLevel<=1;
        if(!vertical)return new Vector2(x,0);
        float response=model.FillSeconds*.5f;
        if(model.HasBallast && !model.DirectVertical && state.Velocity.Y<0 && float.IsFinite(model.MinimumBallastTarget))
        {
            // Stopping a descent uses the water below neutral. A tank with
            // shallow neutral cannot spend half a fill cycle draining it.
            // Filling on ascent has a different buoyancy gain and keeps
            // the damped response used to stay below moving ice.
            float neutral=.07f*model.TotalHullVolume-model.FixedWaterVolume;
            float reserve=neutral-model.BallastVolume*model.MinimumBallastTarget;
            response=Math.Min(response,reserve/model.PumpFlowPerSecond);
        }
        response=Math.Max(1,response);
        float y=VerticalCommand(model,-state.Velocity.Y/response+model.DragY*state.Velocity.Y*Math.Abs(state.Velocity.Y)-current.Y);
        return new Vector2(x, y);
    }
}
