namespace EnhancedAutopilot.Prototype;

internal sealed class DescentMonitor
{
    private const float RecoverySeconds=2;
    private PhysicsModel? previous;
    private float lastWater,lastInflow;
    private bool falling,settled;
    private double fallSeconds,settledSeconds;

    internal bool Warning {get;private set;}
    internal bool Confirmed {get;private set;}
    internal bool Ready {get;private set;}

    internal void Reset()
    {
        Interrupt();
        Confirmed=false;
    }

    internal void Interrupt()
    {
        previous=null;
        lastWater=lastInflow=0;
        fallSeconds=settledSeconds=0;
        falling=settled=Warning=Ready=false;
    }

    // risingCommand describes the interval that just ended. The caller also
    // interrupts on rewiring or a change of helm, even for equal tank sizes.
    internal void Observe(PhysicsSnapshot snapshot,float elapsed,bool risingCommand,bool reliable,bool anticipate=true)
    {
        var (model,state)=snapshot;
        if(!reliable || model==null || !model.CanPredict || !state.IsFinite ||
            state.WaterVolume<model.FixedWaterVolume)
        {
            Interrupt();
            return;
        }
        if(!(elapsed is >0 and <=.5f) || previous!=null && !SameLayout(previous,model))
            Interrupt();

        float rate=0;
        if(previous!=null)
        {
            // Transfers between rooms can raise the fixed counter alone.
            // Once drainage has started it can hide a previously observed leak.
            float increase=model.FixedWaterVolume-previous.FixedWaterVolume;
            if(!Warning || !risingCommand)increase=Math.Min(increase,state.WaterVolume-lastWater);
            rate=Math.Max(0,increase)/elapsed;
        }
        float inflow=Math.Min(lastInflow,rate);
        bool lost=model.CannotArrestDescent(state.Velocity.Y);
        Warning=lost;
        bool relapse=false;
        if(inflow>0)
        {
            // Retain overpressure and the calibrated tank floor. A flow-linked
            // motor stops providing lift when that floor is reached.
            float minimum=model.FixedWaterVolume+model.BallastVolume*model.MinimumBallastTarget;
            float lift=model.LiftFollowsFlow ? 0 : model.UpForce/model.Mass;
            bool Depleted(float seconds) => seconds>0 &&
                PhysicsPredictor.Buoyancy(model,minimum+inflow*seconds)+lift<=0;
            Warning|=anticipate && state.Velocity.Y<.04f && model.HasBallast &&
                Depleted((state.WaterVolume-minimum)/model.PumpFlowPerSecond);
            // Even with empty tanks, do not report recovery while the same
            // observed leak will consume the restored lift within this window.
            relapse=Confirmed && Depleted(RecoverySeconds);
        }

        // A current, a deliberate dive or a brief hit cannot establish loss
        // of control. Count only complete intervals with supporting samples.
        bool sinking=lost && state.Velocity.Y<-.15f;
        fallSeconds=sinking && falling && risingCommand ? fallSeconds+elapsed : 0;
        falling=sinking;
        if(fallSeconds>=2)Confirmed=true;

        bool stable=Confirmed && !Warning && !relapse && state.Velocity.LengthSquared()<=.04f && model.CanControlDepth();
        settledSeconds=stable && settled ? settledSeconds+elapsed : 0;
        settled=stable;
        Ready=settledSeconds>=RecoverySeconds;
        lastInflow=rate;
        lastWater=state.WaterVolume;
        previous=model;
    }

    private static bool SameLayout(PhysicsModel a,PhysicsModel b) =>
        a.TotalHullVolume==b.TotalHullVolume && a.BallastVolume==b.BallastVolume &&
        a.NeutralBallastLevel==b.NeutralBallastLevel && a.MinimumBallastTarget==b.MinimumBallastTarget &&
        a.MaximumBallastTarget==b.MaximumBallastTarget && a.LiftFollowsFlow==b.LiftFollowsFlow &&
        (a.UpForce>0)==(b.UpForce>0) && (a.DownForce>0)==(b.DownForce>0);
}
