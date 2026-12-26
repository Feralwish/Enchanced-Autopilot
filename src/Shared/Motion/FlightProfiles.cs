using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using System.Reflection;
using Vector2 = System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

// Owned by a navigation context; never changes engines, lights, ballast, or player controls.
internal sealed class FlightProfiles : IDisposable
{
    private static readonly Dictionary<Submarine, FlightProfiles> active = new();
    private readonly FlightProfileEquipment equipment=new();
    private readonly HashSet<Submarine> vessels = new();
    private readonly SilentRoutePolicy silentRoute=new();
    private double equipmentCheckedAt=double.NaN;
    public string RouteMotion {get;private set;}="";
    public FlightProfileState State { get; } = new();
    public PhysicsSnapshot Update(Submarine vessel, FlightProfile profile, PhysicsSnapshot snapshot,
        ReadOnlySpan<Vector2> hull, ReadOnlySpan<ObstacleEdge> edges,
        ReadOnlySpan<CreatureThreat> threats, Vector2 route, float elapsed)
    {
        if (!AutopilotScope.Allows(vessel)) { Dispose(); return snapshot; }
        ApplyEquipment(vessel,profile);
        State.Update(profile, snapshot.Model, snapshot.State, hull, edges, threats, route, elapsed);
        return State.Limit(snapshot);
    }
    internal void ApplyEquipment(Submarine vessel,FlightProfile profile)
    {
        if(equipmentCheckedAt==Timing.TotalTime && State.Profile==profile && vessels.Contains(vessel))return;
        State.Select(profile);
        foreach (var old in vessels) if (active.GetValueOrDefault(old)==this)active.Remove(old);
        vessels.Clear();
        foreach(var sub in vessel.GetConnectedSubs().Append(vessel))
            if(AutopilotScope.Allows(sub)){vessels.Add(sub);active[sub]=this;}
        equipment.Update(vessels,profile);
        equipmentCheckedAt=Timing.TotalTime;
    }

    public Vector2 ToCommand(Vector2 command) => State.ToCommand(command);
    internal void ResetRoute(){silentRoute.Reset();RouteMotion="";}
    internal SilentRouteDecision PlanSilentRoute(Submarine vessel,PhysicsSnapshot limitedSnapshot,Vector2[] hull,
        IReadOnlyList<ObstacleEdge> edges,IReadOnlyList<CreatureThreat> threats,Vector2 route,Vector2 plannedVirtual,float elapsed,bool eligible)
    {
        if(!AutopilotScope.Allows(vessel)||!eligible||State.Profile!=FlightProfile.Silent||State.SilentBattle)
        {silentRoute.Reset();RouteMotion="";return new(SilentRouteMode.Inactive,plannedVirtual,"",0);}
        var scene=SilentRouteCapture.Capture(vessel,vessels.ToArray());
        var decision=silentRoute.Plan(limitedSnapshot,hull,edges.ToArray(),threats.Take(16).ToArray(),scene.Sources,scene.Listeners,route,plannedVirtual,elapsed);
        RouteMotion=decision.Reason;return decision;
    }
    public static bool IsSilent(Submarine vessel) => AutopilotScope.Allows(vessel) && active.TryGetValue(vessel, out var context) && context.State.Profile == FlightProfile.Silent;
    public static bool CanFire(Submarine vessel, int characterId) => !AutopilotScope.Allows(vessel) || !active.TryGetValue(vessel, out var context) ||
        context.State.Profile != FlightProfile.Silent || context.State.CanEngage(characterId);
    public static void RecordDamage(Submarine? vessel, Character attacker)
    {
#if CLIENT
        if (GameMain.Client != null) return;
#endif
        if (AutopilotScope.Allows(vessel) && vessel != null && !attacker.Removed && !attacker.IsDead && active.TryGetValue(vessel, out var context))
            context.State.RecordDamage(attacker.ID);
    }
    internal static void Install(Harmony harmony)
    {
        var target = AccessTools.Method(typeof(Structure), nameof(Structure.AddDamage),
            new[] { typeof(int), typeof(float), typeof(Character), typeof(bool), typeof(bool) });
        if (target == null) throw new MissingMethodException("Structure.AddDamage section overload");
        harmony.Patch(target,
            prefix: new HarmonyMethod(typeof(FlightProfiles), nameof(BeforeDamage)),
            postfix: new HarmonyMethod(typeof(FlightProfiles), nameof(AfterDamage)));
        harmony.Patch(AccessTools.PropertySetter(typeof(Sonar), nameof(Sonar.CurrentMode)),
            prefix: new HarmonyMethod(typeof(FlightProfiles), nameof(BeforeSonarMode)));
    }
    private static void BeforeSonarMode(Sonar __instance, ref Sonar.Mode value)
    {
#if CLIENT
        if (GameMain.Client != null) return;
#endif
        // Prevent a remote mode packet from emitting one active ping between planning ticks.
        if (__instance.Item.Submarine is { } vessel && IsSilent(vessel)) value = Sonar.Mode.Passive;
    }
    private static void BeforeDamage(Structure __instance, int sectionIndex, out float __state)
        => __state = AutopilotScope.Allows(__instance.Submarine) ? __instance.SectionDamage(sectionIndex) : float.NaN;
    private static void AfterDamage(Structure __instance, int sectionIndex, Character? attacker, float __state)
    {
        if (AutopilotScope.Allows(__instance.Submarine) && attacker != null && __instance.SectionDamage(sectionIndex) > __state + .001f)
            RecordDamage(__instance.Submarine, attacker);
    }
    public void Dispose() => Release(false);
    internal void SuspendForPowerLoss() => Release(true);
    private void Release(bool preservePowerLimit)
    {
        foreach (var sub in vessels) if (active.GetValueOrDefault(sub) == this) active.Remove(sub);
        vessels.Clear();
        equipment.Dispose();
        if (preservePowerLimit) State.ResetForPowerLoss();
        else State.Reset();
        ResetRoute();
    }
}
