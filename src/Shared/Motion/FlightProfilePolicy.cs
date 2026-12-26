using System.Numerics;
namespace EnhancedAutopilot.Prototype;

// Pure authority-side encounter memory. All distances are simulation metres.
internal sealed class FlightProfileState
{
    private readonly Dictionary<int, float> pursuit = new(), damageAge = new();
    private readonly HashSet<int> engage = new();
    public FlightProfile Profile { get; private set; } = FlightProfile.Full;
    public bool SilentBattle { get; private set; }
    private float powerFraction = 1;
    private float ProfileFraction => Profile == FlightProfile.Full ? 1 : Profile == FlightProfile.Cruise || SilentBattle ? .75f : .2f;
    public float Fraction => Math.Min(powerFraction,ProfileFraction);
    internal void UpdatePowerFraction(float observed, float elapsed)
    {
        // A recovering grid needs time to pick up load. Use this same limit in the
        // physical forecast and in the terminal command, including braking.
        if(!float.IsFinite(observed) || observed<=0)return;
        float seconds=float.IsFinite(elapsed)?Math.Clamp(elapsed,0,.5f):0;
        powerFraction = Math.Min(Math.Min(observed,1), powerFraction + .25f*seconds);
    }
    public string Reason { get; private set; } = "full-route";
    public bool CanEngage(int id) => engage.Contains(id);
    public void RecordDamage(int id) => damageAge[id] = 0;
    public void Reset()
    { pursuit.Clear();damageAge.Clear();engage.Clear();powerFraction=1;Profile=FlightProfile.Full;SilentBattle=false;Reason="full-route"; }

    internal void ResetForPowerLoss()
    {
        // The helm lost power, so release all decisions and equipment settings.
        // Its last supply limit still applies while the same grid recovers.
        float priorLimit = powerFraction;
        Reset();
        powerFraction = priorLimit;
    }

    // Change the profile before any power/sonar gate can stop the planning tick.
    // The sonar patch reads Profile while the previous mode is being restored.
    public bool Select(FlightProfile profile)
    {
        if(Profile==profile)return false;
        Profile=profile;
        SilentBattle=false;
        return true;
    }

    public void Update(FlightProfile profile, PhysicsModel model, PhysicsState state,
        ReadOnlySpan<Vector2> hull, ReadOnlySpan<ObstacleEdge> edges,
        ReadOnlySpan<CreatureThreat> threats, Vector2 route, float elapsed)
    {
        var previouslyEngaged=engage.ToHashSet();
        Select(profile); SilentBattle = false; engage.Clear();
        elapsed = float.IsFinite(elapsed) ? Math.Clamp(elapsed, 0, .5f) : 0;
        foreach (int id in damageAge.Keys.ToArray())
        { damageAge[id] += elapsed; if (damageAge[id] > 8) damageAge.Remove(id); }
        var seen = new HashSet<int>();
        Reason = profile == FlightProfile.Silent ? "silent-undetected" : profile == FlightProfile.Cruise ? "cruise-route" : "full-route";
        foreach (var threat in threats)
        {
            if (threat.Kind==ThreatKind.Ignored) continue;
            if (!GeometrySweep.Finite(threat.Position) || !GeometrySweep.Finite(threat.Velocity)) continue;
            seen.Add(threat.Id);
            float gap = ThreatClearance.Distance(hull, threat.Position - state.Position) - Math.Max(.5f, threat.Radius - 5);
            // An AI attack target is evidence of detection, but distant targets are not a present danger.
            float closing = Vector2.Dot(threat.Velocity - state.Velocity,
                state.Position == threat.Position ? Vector2.Zero : Vector2.Normalize(state.Position - threat.Position));
            bool damaged = damageAge.ContainsKey(threat.Id);
            // Once detected, matching our speed does not make an attacking pursuer harmless.
            // Retain it across a wider exit boundary so cruise acceleration cannot repeatedly
            // flip the same encounter back into concealment and brake/accelerate the boat.
            bool retained = previouslyEngaged.Contains(threat.Id) && gap < 60 && (closing > -1 || gap < 20);
            bool dangerous = threat.Aggressive && (gap < 12 || gap < 40 && closing > .25f || damaged && gap < 60 || retained);
            bool follows = threat.Aggressive && gap < 40 && (closing > -.5f || gap < 5);
            pursuit[threat.Id] = follows ? pursuit.GetValueOrDefault(threat.Id) + elapsed : 0;
            bool mission = threat.MissionTarget && profile != FlightProfile.Silent;
            bool blocked = dangerous && gap < 8 && BlocksPassage(model, state, hull, edges, threat, route);
            bool fight = mission || profile != FlightProfile.Full && dangerous ||
                profile == FlightProfile.Full && dangerous && (blocked || damaged && pursuit[threat.Id] >= 4);
            if (!fight) continue;
            engage.Add(threat.Id);
            if (profile == FlightProfile.Silent) SilentBattle = true;
            Reason = mission ? "mission-target" : blocked ? "hostile-blocks-passage" :
                profile == FlightProfile.Full ? "damaging-pursuit" : "detected-hostile-threat";
        }
        foreach (int id in pursuit.Keys.ToArray()) if (!seen.Contains(id)) pursuit.Remove(id);
    }

    private static bool BlocksPassage(PhysicsModel model, PhysicsState state, ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges, CreatureThreat threat, Vector2 route)
    {
        if (route.LengthSquared() < .01f || hull.Length < 3) return false;
        Vector2 axis = Vector2.Normalize(route), side = new(-axis.Y, axis.X);
        float distance = Math.Min(route.Length(), Math.Max(10, Math.Min(35, model.MaximumHorizontalSpeed * 3)));
        float radius = Math.Max(.5f, threat.Radius - 5) + 1;
        var point = new ObstacleEdge(threat.Position, threat.Position, threat.Velocity);
        if (!GeometrySweep.Intersects(hull, state.Position, state.Position + axis * distance, point, 0, 3, radius)) return false;
        float width = radius + 2;
        foreach (var vertex in hull) width = Math.Max(width, Math.Abs(Vector2.Dot(vertex, side)) + radius + 2);
        foreach (float direction in new[] { -1f, 1f })
        {
            // A diagonal aimed through a close enemy does not prove a corridor is blocked.
            // First clear laterally, then advance beside it, using the same continuous sweeps.
            Vector2 lateral = state.Position + side * width * direction;
            Vector2 end = lateral + axis * distance;
            bool safe = !GeometrySweep.Intersects(hull, state.Position, lateral, point, 0, 1, radius) &&
                !GeometrySweep.Intersects(hull, lateral, end, point, 1, 2, radius);
            if (safe) foreach (var edge in edges)
                if (!GeometrySweep.SafeMotion(hull, state.Position, lateral, edge, 0, 1, 1) ||
                    !GeometrySweep.SafeMotion(hull, lateral, end, edge, 1, 2, 1)) { safe = false; break; }
            if (safe) return false;
        }
        return true;
    }

    public PhysicsSnapshot Limit(PhysicsSnapshot snapshot)
    {
        if (Fraction == 1) return snapshot;
        return new(snapshot.Model with { SupplyLimited=powerFraction<ProfileFraction,
                HorizontalForce = snapshot.Model.HorizontalForce * Fraction,
                ForwardForce = snapshot.Model.ForwardForce * Fraction, ReverseForce = snapshot.Model.ReverseForce * Fraction,
                EngineDeadzone = snapshot.Model.EngineDeadzone / Fraction },
            // Preserve the actual current force during spool-down, even above the new target cap.
            snapshot.State with { EngineFraction = snapshot.State.EngineFraction / Fraction });
    }
    public Vector2 ToCommand(Vector2 command) => new(Math.Clamp(command.X, -100, 100) * Fraction, command.Y);
}
