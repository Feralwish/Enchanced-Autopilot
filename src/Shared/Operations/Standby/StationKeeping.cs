using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;
internal static partial class StationController
{
    internal static bool TryHoldCrewBerth(Steering terminal,Context c,Submarine vessel,PhysicsSnapshot snapshot,
        MissionObjective objective)
    {
        if(c.Missions.CrewBerth is {} berth)
        {
            ReviewHeldAccess(c,vessel,objective,snapshot,berth);
            if(c.Missions.HeldAccess is {} access && !objective.AwaitingConfirmation && !objective.ConditionsMet)
                c.ApproachSearch.ObserveIce(c.Hull,snapshot.State.Position,WorldSurvey.CaptureIceGeometry(c,snapshot).IceEdges,access,berth);
            // A diver taking an item can remove the last sonar marker.
            // Preserve the work site and crew status until explicit release.
            c.MissionAnchor=berth;
            if(!objective.AwaitingConfirmation)c.Missions.Departure.Reset();
            // The risk of cutting through a wreck persists after the last
            // marker vanishes and until the crew confirms departure.
            var siteSignal=c.Missions.HeldWreck?.Signal ??
                (!objective.AwaitingConfirmation && !objective.ConditionsMet && objective.PositionWorld is {} signal
                    ? GameVector.Num(ConvertUnits.ToSimUnits(signal)) : (NVector?)null);
            if(siteSignal is {} site &&
                (c.Wreck.CheckedHull!=c.Hull || snapshot.Model.CannotArrestDescent(snapshot.State.Velocity.Y) ||
                    c.Wreck.Host!=null && !WreckClearance.CanReturn(snapshot.State.Position,berth,site,c.Wreck.Radius)))
            {
                float separation=ApproachController.WorkSiteSeparation(c,objective.Unsupported);
                if(ApproachController.ApplyWreckStandoff(c,vessel,objective,site,ref separation) &&
                    ApproachController.TryHoldOffWreck(terminal,c,snapshot,objective,site,
                        WorldSurvey.CollectObstacles(c,vessel,snapshot.State,snapshot.Model)))return true;
                c.MissionAnchor=berth;
            }
            if(!objective.AwaitingConfirmation)
            {
                if(c.Wreck.Host!=null)c.Wreck.Anchor=berth;
                HoldAtMission(terminal,c,snapshot,objective,berth);
                return true;
            }
        }
        return false;
    }

    internal static void HoldAtMission(Steering terminal,Context c,PhysicsSnapshot snapshot,MissionObjective objective,NVector anchor)
    {
        var current=MotionController.KeepPosition(terminal,c,snapshot,anchor);
        float errorSquared=NVector.DistanceSquared(snapshot.State.Position,anchor);
        // A major displacement can outlive the leak that caused it. Reacquire
        // the SAME berth at approach speed only while everyone is aboard.
        // Never unlatch a crew stop or bypass the slow hold when the way back
        // or the complete braking trajectory is unproven.
        if(errorSquared>4 && c.Missions.CrewBerth==anchor && c.BerthRecovery==null &&
            snapshot.Model.CanControlDepth() && c.ObstaclesComplete &&
            RouteMonitor.CanFinishRoute(c,snapshot.State.Position,anchor,MathF.Sqrt(errorSquared)+.01f) &&
            c.Missions.CrewOutside(terminal.ControlledSub!)==0)
        {
            var recovery=PositionKeeper.Command(snapshot.Model,snapshot.State,anchor,approach:true,current:current);
            c.Demand.Offer(DemandSource.BerthCorrection,CommandSmoother.ValidateDetour(snapshot,c.Hull,c.Edges,
                c.ObstaclesComplete,c.Demand.Value,recovery,ballastRecovery:true,
                currents:System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Currents)));
        }
        c.MissionSettled=!c.UncontrolledDescent && MissionDockProgress.Settled(c.MissionSettled,errorSquared,
            snapshot.State.Velocity.LengthSquared());
        if(c.MissionSettled && c.Wreck.Host is {} wreck)
            c.Missions.HoldForCrew(anchor,wreck:new(wreck,c.Wreck.Signal));
        c.MissionMotion=c.Missions.HeldWreck.HasValue?NavigationStatus.WreckHold:
            objective.Unsupported?"Удержание: требуется ввод оператора":c.MissionSettled?
                "УДЕРЖАНИЕ (ОЖИДАЕТСЯ РАБОТА ЭКИПАЖА)":"СБЛИЖЕНИЕ С ОБЪЕКТОМ ЗАДАНИЯ";
        if(objective.Unsupported)c.Missions.AllowOperatorFallback();
        c.Detail="Mission approach holding: "+objective.Status+"; "+c.MissionApproachDetail;
        c.IceRoute=NVector.Zero;
    }
}
