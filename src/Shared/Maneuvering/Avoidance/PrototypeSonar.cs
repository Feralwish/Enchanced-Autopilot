using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector=System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class ManeuverController
{
    internal static SonarNavigationProblem ReadSonarProblem(Steering terminal,Context c)
    {
        if (!Mod.Settings.RequireSonar || Mod.Settings.Options.Profile==FlightProfile.Silent)
        {
            c.SonarPower.Reset();
            return SonarNavigationProblem.None;
        }
        return c.SonarPower.Observe(SonarNavigationCapture.Problem(terminal),Timing.TotalTime);
    }

    internal static void RefreshSonarGate(Steering terminal,Context c)
    {
        var problem=ReadSonarProblem(terminal,c);
        if(c.SonarProblem==problem)return;
        c.SonarProblem=problem;c.SonarAnchor=null;
        PrototypeRuntime.InvalidateMotion(c);c.Missions.Departure.Reset();c.UntilPlan=0;
    }

    internal static void HoldForSonar(Steering terminal,Context c,PhysicsSnapshot snapshot)
    {
        c.Docking.RevokeClearance();c.Missions.Departure.Reset();c.IceRoute=NVector.Zero;
        if(snapshot.State.Velocity.LengthSquared()>.0225f)
        {c.SonarAnchor=null;c.Demand.Offer(DemandSource.Station,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));}
        else
        {
            c.SonarAnchor??=snapshot.State.Position;
            bool settled=c.HoldingSettled,quiet=c.QuietHold;
            MotionController.KeepPosition(terminal,c,snapshot,c.SonarAnchor.Value);
            c.HoldingSettled=settled;c.QuietHold=quiet;
        }
        c.Detail="Sonar navigation paused: "+c.SonarProblem;
    }

    internal static void PlanSonarDefence(Context c,Submarine vessel,PhysicsSnapshot snapshot,float elapsed)
    {
        // Full may forbid engagement while still needing to evade an actual attacker.
        if(!c.Threats.Any(t=>t.Aggressive))return;
        var defence=PlanRouteMotion(c,vessel,snapshot,NVector.Zero,elapsed,c.ObstaclesComplete);
        if(defence.Intent.Mode!=EncounterMode.Route)
        {c.Demand.Course(defence.Decision.Command,true,!defence.Decision.Safe);c.IceRoute=defence.Intent.Offset;}
    }
}
