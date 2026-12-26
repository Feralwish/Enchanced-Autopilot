using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class EmergencyController
{
    internal static bool NeedsLanding(Context context, PhysicsSnapshot snapshot) =>
        context.UncontrolledDescent && Mod.Settings.Options.LandingPolicy!=LandingPolicy.Brake && snapshot.State.Velocity.Y<-.15f &&
        context.SonarProblem==SonarNavigationProblem.None && !context.Docking.DockingInProgress &&
        context.Return==null && !context.Wreck.DriftX.HasValue;

    internal static bool PlanLanding(Steering terminal, Context context, PhysicsSnapshot snapshot,
        ref NVector planned)
    {
        // Only steer a fall the remaining ballast and lift cannot arrest. Keep
        // docking constraints and the dedicated wreck escape in control.
        var geometry=WorldSurvey.CaptureIceGeometry(context,snapshot);
        // Forecast moving bodies separately, just as in UpdateIceTraffic.
        // Keep all static obstacles, including ice, in the terrain sweep.
        ReadOnlySpan<ObstacleEdge> terrain=geometry.Bodies.Length==0
            ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Edges)
            : context.Edges.Where(e=>!geometry.DynamicEdges.Contains((e.A,e.B))).ToArray();
        bool found=EmergencyLanding.TryPlan(snapshot,context.Hull,terrain,context.Seabed,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Currents),
            context.LandingX,out float targetX,out var descent,out bool rough,
            context.Wreck.Host==null?null:context.Wreck.Signal,context.Wreck.Radius,geometry.Bodies,
            allowSlopes:Mod.Settings.Options.LandingPolicy==LandingPolicy.Adaptive);
        if(found || context.Wreck.Host==null)planned=descent;
        context.LandingX=found?targetX:null;
        context.Detail+=found?$"; landingX={targetX:0.00}":"; landing=brake";
        if(rough)context.Detail+="; landing=rough";
        return found && !geometry.Overflow;
    }
}
