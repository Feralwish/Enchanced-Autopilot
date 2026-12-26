namespace EnhancedAutopilot.Prototype;

// Leave continuous quantities (velocity, timers, distances) out of the comparison key.
internal readonly record struct DecisionChange(ushort Helm,NavigationOrder Order,NavigationPhase Phase,
    DemandSource Source,MotionPriority? Priority,PlannerMode? Planner,SonarNavigationProblem Sonar,
    bool PowerCheck,bool PowerHold,bool Emergency,bool Waiting,bool DockReady,bool Settled,int Objective,
    int Retry,bool CarrierLimit,string Control)
{
    internal CommandReason Reason {get;init;}
    internal ForecastFailure DirectConflict {get;init;}
}

internal enum CommandReason : byte
{
    None, Released, EmergencyHold, Attached, Calibrating, ControlHold, PowerRecovery,
    MissingDemandBrake, InvalidBrake, SurveyBrake, ModelBrake, DescentHold, Landing, LandingBrake,
    SonarHold, Station, BerthCorrection, Alignment, Maneuver, SafetyStop, PendingBrake, BlockedBrake,
    UnavailableBrake, PlannerBrake, Crossing, Recovery, DetourAbove, DetourBelow,
    LocalBypass, Slow, Arrived, Travel, SilentWait, SilentBypass, IceWait, IceSweep, BallastLimit
}

internal static class CommandReasons
{
    internal static CommandReason Ice(CommandReason prior,bool changed,bool waiting) =>
        !changed ? prior : waiting ? CommandReason.IceWait : CommandReason.IceSweep;

    internal static CommandReason Committed(NavigationPhase phase,bool driving,bool paused,CommandReason chosen) =>
        phase switch
        {
            NavigationPhase.Emergency=>CommandReason.EmergencyHold,
            NavigationPhase.Attached=>CommandReason.Attached,
            NavigationPhase.Calibration=>CommandReason.Calibrating,
            NavigationPhase.PowerRecovery=>CommandReason.PowerRecovery,
            NavigationPhase.ControlHold=>CommandReason.ControlHold,
            _ when !driving=>CommandReason.Released,
            _ when paused=>CommandReason.ControlHold,
            _=>chosen
        };

    internal static CommandReason Planned(NavigationPhase phase,DemandSource source,PlannerMode? planner,
        bool pending,bool crossing,bool recovery,bool local) => source switch
    {
        _ when phase==NavigationPhase.DescentHold=>CommandReason.DescentHold,
        DemandSource.Station when phase==NavigationPhase.SonarHold=>CommandReason.SonarHold,
        DemandSource.Station=>CommandReason.Station,
        DemandSource.BerthCorrection=>CommandReason.BerthCorrection,
        DemandSource.Alignment=>CommandReason.Alignment,
        _ when pending=>CommandReason.PendingBrake,
        DemandSource.Safety when planner==PlannerMode.Unavailable=>CommandReason.UnavailableBrake,
        DemandSource.Safety when planner==PlannerMode.Brake=>CommandReason.BlockedBrake,
        DemandSource.Safety=>CommandReason.SafetyStop,
        _ when crossing=>CommandReason.Crossing,
        DemandSource.Maneuver=>CommandReason.Maneuver,
        _ when planner==PlannerMode.Brake=>CommandReason.PlannerBrake,
        _ when recovery=>CommandReason.Recovery,
        _ when planner==PlannerMode.DetourAbove=>CommandReason.DetourAbove,
        _ when planner==PlannerMode.DetourBelow=>CommandReason.DetourBelow,
        _ when planner==PlannerMode.Arrived=>CommandReason.Arrived,
        _ when local=>CommandReason.LocalBypass,
        _ when planner==PlannerMode.Slow=>CommandReason.Slow,
        _=>CommandReason.Travel
    };
}
