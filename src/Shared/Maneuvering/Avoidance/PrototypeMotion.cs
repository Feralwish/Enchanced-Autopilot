using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using System.Runtime.InteropServices;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class ManeuverController
{
    // Shared by station and mission routes. Arrival, docking, and fine positioning
    // remain with their callers; final silent/ice/slew validation stays in PublishResult.
    internal static RouteMotion PlanRouteMotion(Context c,Submarine vessel,PhysicsSnapshot snapshot,
        NVector route,float elapsed,bool complete,NVector? corridorVelocity=null,bool trackingInRange=false,bool berth=false)
    {
        var scene = WorldSurvey.NavigationScene(c, snapshot, complete, berth);
        var guidance = RouteGuidance.Select(c.Navigation, scene, route, corridorVelocity, berth, elapsed);
        var currents=CollectionsMarshal.AsSpan(c.Currents);
        if (complete && !trackingInRange && guidance.Velocity.HasValue)
            guidance = guidance.WithFlow(scene, currents);
        // Apply the agreed carrier speed to the complete vector, including drift correction.
        guidance=c.Coordination.Coordinate(c,vessel,snapshot,guidance,complete && !trackingInRange && !berth,elapsed);
        if(c.Threats.Count>0 || c.Combat.Mode!=EncounterMode.Route)
            WeaponCapture.Capture(vessel,c.Connected,c.Weapons);
        else c.Weapons.Clear();
        var motion = RouteMotion.Decide(scene, guidance, c.Planner, c.Combat,
            CollectionsMarshal.AsSpan(c.Threats), CollectionsMarshal.AsSpan(c.Weapons),
            c.Profiles.State.CanEngage, elapsed, trackingInRange,
            allContacts:CollectionsMarshal.AsSpan(c.AllContacts),currents:currents);
        c.LastPlannerMode = motion.Decision.Mode;
        c.CrossingCommand=motion.Decision.AvoidingCrossing?motion.Decision.Command:null;
        c.Candidates=motion.Decision.EvaluatedCandidates;
        if(c.Candidates>0)
        {
            c.DirectConflict=c.Planner.DirectConflict;
            c.Rejected=c.Planner.Rejected;
        }
        c.MotionCheckPending = !motion.Decision.Safe && motion.Decision.BudgetLimited;
        c.MotionBudgetLimited |= motion.Decision.BudgetLimited;
        return motion;
    }
}
