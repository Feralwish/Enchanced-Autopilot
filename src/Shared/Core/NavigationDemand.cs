using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Each planner offers a virtual demand for this survey only. Commands
// already encoded for calibration or startup must never enter this contest.
internal enum DemandSource { None, Travel, Station, BerthCorrection, Alignment, Maneuver, Safety }

internal struct NavigationDemand
{
    internal DemandSource Source { get; private set; }
    internal Vector2 Value { get; private set; }
    internal bool Invalid { get; private set; }
    internal readonly bool Available => Source!=DemandSource.None && !Invalid;

    // When a port is abandoned during this tick its proposal must not suppress a hold.
    internal void WithdrawAlignment()
    {
        if (Source == DemandSource.Alignment) this = default;
    }

    // A refinement from the same source replaces its provisional forecast.
    // A rejected higher-priority proposal cannot revive lower-priority thrust.
    internal void Offer(DemandSource source,Vector2 command)
    {
        if(source<=DemandSource.None || source<Source)return;
        Source=source;
        Invalid=!float.IsFinite(command.X) || !float.IsFinite(command.Y);
        Value=Invalid ? default : command;
    }

    internal void Course(Vector2 command,bool avoiding,bool emergencyBrake) =>
        Offer(emergencyBrake ? DemandSource.Safety : avoiding ? DemandSource.Maneuver : DemandSource.Travel,command);
}
