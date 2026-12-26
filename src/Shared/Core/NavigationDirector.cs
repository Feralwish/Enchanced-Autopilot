namespace EnhancedAutopilot.Prototype;

// The order describes the operator's destination. A temporary loss of control
// changes the phase, never the order. The order is read again on recovery.
internal enum NavigationOrder { None, Passage, Mission, Carrier }
internal enum NavigationPhase
{
    Released, Emergency, Attached, Calibration, ControlHold, PowerRecovery,
    SonarHold, Transit, Mission, Carrier, DescentHold
}

internal enum MotionPriority { Unverified, Descent, Protective, Precision, Travel }

// Per vessel. Only Core advances the decision, including on frames between
// surveys. Neither a candidate command nor a cached frame grants authority.
internal struct NavigationDirector
{
    internal NavigationOrder Order { get; private set; }
    internal NavigationPhase Phase { get; private set; }
    internal const float PlanPeriod=.2f;
    internal static bool ObservationInterrupted(double now,double previous)
    {
        double gap=now-previous;
        return !double.IsFinite(gap) || gap<0 || gap>PlanPeriod;
    }

    internal static NavigationOrder Destination(bool mission, bool carrier) =>
        mission ? NavigationOrder.Mission : carrier ? NavigationOrder.Carrier : NavigationOrder.Passage;

    internal NavigationPhase Decide(NavigationOrder requested, bool emergency, bool attached,
        PropulsionState control, bool sonarBlocked, bool descentHold=false)
    {
        Order = emergency ? NavigationOrder.None : requested;
        return Phase = (Order, control) switch
        {
            _ when emergency => NavigationPhase.Emergency,
            (NavigationOrder.None, _) => NavigationPhase.Released,
            _ when attached => NavigationPhase.Attached,
            (_, PropulsionState.Calibrating) => NavigationPhase.Calibration,
            (_, PropulsionState.NoPower) => NavigationPhase.PowerRecovery,
            (_, not PropulsionState.Ready) => NavigationPhase.ControlHold,
            _ when descentHold => NavigationPhase.DescentHold,
            _ when sonarBlocked => NavigationPhase.SonarHold,
            (NavigationOrder.Mission, _) => NavigationPhase.Mission,
            (NavigationOrder.Carrier, _) => NavigationPhase.Carrier,
            (NavigationOrder.Passage, _) => NavigationPhase.Transit,
            _ => NavigationPhase.Released
        };
    }

    internal readonly bool CanReuse(NavigationOrder requested, bool sonarBlocked)
    {
        if (requested != Order) return false;
        return Phase switch
        {
            NavigationPhase.ControlHold or NavigationPhase.PowerRecovery or NavigationPhase.DescentHold => true,
            NavigationPhase.SonarHold => sonarBlocked,
            NavigationPhase.Mission or NavigationPhase.Carrier or NavigationPhase.Transit => !sonarBlocked,
            _ => false
        };
    }

    internal readonly bool Drives => Phase is NavigationPhase.Transit or NavigationPhase.Mission
        or NavigationPhase.Carrier or NavigationPhase.SonarHold or NavigationPhase.DescentHold;
    internal readonly bool OwnsOutput => Drives || Phase is NavigationPhase.ControlHold
        or NavigationPhase.PowerRecovery or NavigationPhase.Attached;

    // A lower tier may only optimise an ordinary travel demand. The final
    // collision check remains mandatory for every verified demand.
    internal static MotionPriority Motion(bool verified, bool landing, bool protective, bool precision) =>
        !verified ? MotionPriority.Unverified : landing ? MotionPriority.Descent :
        protective ? MotionPriority.Protective : precision ? MotionPriority.Precision : MotionPriority.Travel;
}
