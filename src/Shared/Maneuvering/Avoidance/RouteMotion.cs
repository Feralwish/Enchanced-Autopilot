using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Replay can supply unlimited budgets to compare decisions independently of CPU load.
// Only the two per-vessel planners retain state between decisions.
internal readonly record struct RouteMotion(Vector2 Route, CombatIntent Intent, PlannerDecision Decision)
{
    internal static RouteMotion Decide(in NavigationFrame scene, RouteGuidance guidance,
        AvoidancePlanner planner, CombatDirector combat, ReadOnlySpan<CreatureThreat> threats,
        ReadOnlySpan<WeaponSector> sectors, Func<int,bool>? authorizeBattle, float elapsed,
        bool trackingInRange, float encounterBudgetMs = 1, float avoidanceBudgetMs = 3,
        ReadOnlySpan<CreatureThreat> allContacts=default,ReadOnlySpan<RouteFlow> currents=default)
    {
        var (model, state) = scene.Physics;
        bool wasDiverted = combat.Diverted;
        var intent = combat.Update(model, state, scene.Hull, scene.Edges, threats, sectors,
            guidance.Offset, elapsed, budgetMilliseconds:encounterBudgetMs, authorizeBattle:authorizeBattle,
            preferredClearance:scene.Clearance, routePenalty:scene.Penalty, trackingInRange:trackingInRange,
            corridorVelocity:guidance.Velocity);
        // The last avoidance candidate belongs to a different steering goal.
        if (wasDiverted != combat.Diverted) planner.Reset();
        bool followsRoute = intent.Mode == EncounterMode.Route && intent.Offset == guidance.Offset;
        var decision = scene.Complete
            ? planner.Plan(model, state, scene.Hull, scene.Edges, intent.Offset, elapsed,
                budgetMilliseconds:avoidanceBudgetMs, threats:ContactSurvey.ForMotion(threats,allContacts), preferredClearance:scene.Clearance,
                routePenalty:scene.Penalty, corridorVelocity:followsRoute ? guidance.Velocity : intent.ReturnVelocity,
                approachStand:guidance.ApproachStand && followsRoute,
                movingIce:scene.MovingIce,currents:currents)
            : new PlannerDecision(PhysicsPredictor.BrakeCommand(model, state), PlannerMode.Unavailable, false, 0, 0, true);
        return new(guidance.Offset, intent, decision);
    }
}
