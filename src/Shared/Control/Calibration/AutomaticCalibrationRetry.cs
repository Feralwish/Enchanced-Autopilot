using Barotrauma;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

// Silence must be observable at the actuator. A missing wire, zero voltage,
// or a flat nonzero setpoint alone cannot establish that a branch is idle.
internal static class ControlStandby
{
    internal static bool Supplied(Connection pin) => pin.Item.GetComponent<Engine>() is {} engine
        ? engine.HasPower : pin.Item.GetComponent<Pump>() is {} pump && BallastCoverage.Voltage(pump,pump.Voltage)>0;
    internal static bool Idle(Engine e) =>
        Math.Abs(e.Force)<=.5f && (!e.HasPower || Math.Abs(e.lastReceivedTargetForce??0)<=.5f);
    internal static bool Idle(Pump p) =>
        Math.Abs(p.CurrFlow)<=.01f && (BallastCoverage.Voltage(p,p.Voltage)==0 || Math.Abs(p.FlowPercentage)<=.5f);
    // A disconnected receiver may retain its last setpoint. Wait for residual
    // force or flow to settle, not for a wire message that can no longer arrive.
    internal static bool Settled(Connection pin) => pin.Name=="set_force"
        ? pin.Item.GetComponent<Engine>() is {} engine && Math.Abs(engine.Force)<=.5f
        : pin.Item.GetComponent<Pump>() is {} pump && Math.Abs(pump.CurrFlow)<=.01f;
    internal static bool Idle(Connection pin) => pin.Name=="set_force"
        ? pin.Item.GetComponent<Engine>() is {} engine && Idle(engine)
        : pin.Item.GetComponent<Pump>() is {} pump && Idle(pump);
}

// Manual trials and a request to stop have no automatic order. Losing
// supply counts against the retry limit only while that same order owns
// the helm, including the distinction between an outpost and a carrier.
internal readonly record struct CalibrationOrder(Steering Helm,bool MissionMode,int? MissionId,Submarine? Carrier)
{
    internal static bool LostSupply(CalibrationOrder? started,CalibrationOrder? current,bool hasPower) =>
        !hasPower && started.HasValue && started==current;

    internal static (ControlAnalysisState State,string Detail) Interruption(
        CalibrationOrder? started,CalibrationOrder? current,bool hasPower,bool manualOperatorRetained)
    {
        if(LostSupply(started,current,hasPower))
            return (ControlAnalysisState.Failed,"AnalysisActuatorNoPower");
        // A manual trial always needs another click, even when power returns.
        return (ControlAnalysisState.Interrupted,
            !hasPower && manualOperatorRetained ? "AnalysisTrialNoPower" : "AnalysisTrialControlLost");
    }
}

// A failed automatic test stays attached to the same helm and wiring.
// Only an actual launch consumes a retry. Unsafe water and the power
// checks in BeginControlTrial can defer it without restarting the budget.
internal sealed class AutomaticCalibrationRetry
{
    // Inform the operator after a sustained wait without spending a retry
    // or denying a later automatic recovery from drift / noisy feedback.
    internal const double PollSeconds = 2;
    private const double NoticeDelay = 18;
    private double? waitingSince;
    private int retries;
    private double earliest;
    private bool pending;
    private Connection[] cold=[];
    private enum Input { Cold, NoTarget, Drive, Level, Flow }
    private readonly record struct Reading(Input Source,float Value);
    private Reading[]? previous;
    private double sampledAt;
    private Connection[] receivers=[];

    private static Reading Observe(Connection pin)
    {
        // A cold helper can still receive arbitrary wire data. Its return to
        // service, residual physical output or a new pump mode breaks the pair.
        if(!ControlStandby.Supplied(pin))return new(Input.Cold,ControlStandby.Settled(pin)?0:float.NaN);
        if(pin.Item.GetComponent<Engine>() is {} motor)
            return motor.lastReceivedTargetForce is float drive ? new(Input.Drive,drive) : new(Input.NoTarget,0);
        var pump=pin.Item.GetComponent<Pump>()!;
        return pump.TargetLevel is float level ? new(Input.Level,level) : new(Input.Flow,pump.FlowPercentage);
    }

    internal void Failed(string detail,IEnumerable<Connection> pins,double now)
    {
        waitingSince=null;
        pending=detail is "AnalysisCalibrationUnstable" or "AnalysisActuatorNoPower" or "AnalysisActuatorUnresponsive";
        previous=null;
        if(!pending)return;
        receivers=pins.ToArray();
        cold=detail=="AnalysisActuatorNoPower" ? receivers.Where(p=>!ControlStandby.Supplied(p)).ToArray() : [];
        earliest=now+(retries==0?6:18);
    }

    internal bool Exhausted=>!pending || retries>=3 || retries>=2 && !cold.Any(ControlStandby.Supplied);
    internal bool WaitingForStability(double now) =>
        pending && waitingSince is double since && now-since>=NoticeDelay;

    internal bool Ready(bool failed,double now,NVector velocity)
    {
        if(!pending)return !failed;
        // After two ordinary retries allow one last attempt only on a real
        // return of power. A flickering supply cannot re-arm this indefinitely.
        if(now<earliest || Exhausted)
        {
            previous=null;
            waitingSince=null;
            return false;
        }
        waitingSince??=now;
        if(!PhysicsPredictor.Finite(velocity) || velocity.LengthSquared()>.25f)
        {
            previous=null;
            return false;
        }
        // Interrupted observations (for example during a loss of sonar)
        // cannot be combined into one consecutive settling interval.
        bool stable=previous!=null && now>sampledAt && now-sampledAt<=PollSeconds*1.5;
        sampledAt=now;
        previous??=new Reading[receivers.Length];
        for(int i=0;i<receivers.Length;i++)
        {
            var current=Observe(receivers[i]);
            var last=previous[i];
            if(current.Source!=last.Source || !float.IsFinite(current.Value) || !float.IsFinite(last.Value) ||
                Math.Abs(current.Value-last.Value)>1.5f)stable=false;
            previous[i]=current;
        }
        if(stable)waitingSince=null;
        return stable;
    }

    internal void Started()
    {
        if(pending)retries++;
        waitingSince=null;
        pending=false;
        previous=null;
    }

    internal void Rearm(IEnumerable<Connection> pins,double now)
    {
        retries=0;
        Failed("AnalysisCalibrationUnstable",pins,now);
        earliest=now;
    }
}
