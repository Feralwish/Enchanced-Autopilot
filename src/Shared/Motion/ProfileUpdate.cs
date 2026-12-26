using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;

namespace EnhancedAutopilot.Prototype;

internal static partial class MotionController
{
    internal static PhysicsSnapshot ApplyTravelProfile(Steering terminal, Context context, Submarine vessel, PhysicsSnapshot snapshot,
        bool missionMode, float elapsed)
    {
        var profileGoal=context.Docking.Alignment?.Geometry.Final ?? context.Return?.CurrentGoal ?? GameVector.Num(ConvertUnits.ToSimUnits(
            missionMode?context.Missions.Current?.PositionWorld ?? Level.Loaded.EndExitPosition:
            terminal.SteeringPath?.CurrentNode?.WorldPosition ?? Level.Loaded.EndExitPosition));
        if(context.Route.TravelNodes is {Length:>0} geometric && context.Docking.Alignment==null)
            profileGoal=geometric[Math.Clamp(context.Route.Progress.GeometryIndex,0,geometric.Length-1)];
        if(!PhysicsPredictor.Finite(profileGoal))profileGoal=snapshot.State.Position;
        context.Profiles.State.UpdatePowerFraction(context.PowerReadings.HelmPowerFraction, elapsed);
        snapshot=context.Profiles.Update(vessel,Mod.Settings.Options.Profile,snapshot,context.Hull,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Edges),
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Threats),profileGoal-snapshot.State.Position,elapsed);
        return snapshot;
    }
}
