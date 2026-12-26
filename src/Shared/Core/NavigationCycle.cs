using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;

namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeRuntime
{
    // Switch only the transit leg. The operator's order, safety state,
    // per-helm calibration and the crew's itinerary keep their lifetimes.
    internal static void RetireExtensionLeg(Context c)
    {
        c.Route.ResetTransit(retainObservation:false);
        c.Meter.ResetLeg();
        c.Navigation.Reset();
        c.Planner.Reset();
        c.Smoother.Reset();
        c.HoldingSettled=c.QuietHold=false;
        c.LastPlannerMode=null;
        c.IceRoute=default;
        c.IceRouteNodes=Array.Empty<System.Numerics.Vector2>();
        IceController.ResetIceTrafficCore(c,preserveClearance:false);
        if(c.Owner is {Item.Removed:false,LevelEndSelected:true} helm && Selected(helm))helm.steeringPath=null;
        c.UntilPlan=0;
    }

    // Only the ordinary transit phase can use an extension's temporary leg.
    // Core retains the decision and the same route, safety and output gates.
    private static bool PlanExtensionTransit(Steering helm,Context c,Submarine vessel,PhysicsSnapshot snapshot,float elapsed)
    {
        if(Api.V1.TaskFor(c) is not {} job)return false;
        var goal=GameVector.Num(ConvertUnits.ToSimUnits(job.Destination));
        if(job.Behavior=="waypoint" && c.Route.HoldAnchor==null)
        {
            // Point transit must use a point-specific fallback, never the level
            // exit or the automatic outpost handoff. No docking pair is created.
            FollowLeg(helm,c,vessel,snapshot,elapsed,goal,0,returning:true);
        }
        else
        {
            c.IceRoute=default;
            MotionController.KeepPosition(helm,c,snapshot,c.Route.HoldAnchor??goal);
            if(c.Threats.Count>0)
            {
                var response=ManeuverController.PlanRouteMotion(c,vessel,snapshot,default,elapsed,c.ObstaclesComplete);
                if(response.Intent.Mode!=EncounterMode.Route)
                    c.Demand.Course(response.Decision.Command,true,!response.Decision.Safe);
            }
        }
        c.Detail+=$"; extensionMode={job.Name}; task={job.Behavior}";
        return true;
    }

    internal static void ReleaseNavigation(Context c)
    {
        Api.V1.Release(c);
        c.Demand=default;
        c.Meter.ResetLeg();
        c.Director.Decide(NavigationOrder.None,c.EmergencyStopped,false,PropulsionState.Unavailable,false);
        c.Output.ClearCommand();
    }

    private static bool TryMaintainAttachment(Steering helm,Context c,Submarine vessel,bool missionMode,float dt)
    {
        if(!DockingController.HoldMissionAttachment(helm,c,vessel,missionMode,dt))return false;
        c.Director.Decide(NavigationDirector.Destination(c.MissionMode??missionMode,c.Return!=null),
            c.EmergencyStopped,true,PropulsionState.Ready,false);
        Commit(helm,c);
        c.ObserveDecision();
        return true;
    }

    private static void PlanActiveOrder(Steering helm,Context c,Submarine vessel,PhysicsSnapshot snapshot,
        float elapsed,NavigationOrder order)
    {
        c.Demand=default;
        // A mission or return may delegate its long leg to transit. A sonar
        // hold never falls through, even when the previous route is usable.
        switch(c.Director.Decide(order,c.EmergencyStopped,false,PropulsionState.Ready,
            c.SonarProblem!=SonarNavigationProblem.None,c.Descent.Warning || c.Descent.Confirmed))
        {
            case NavigationPhase.DescentHold:
                EmergencyController.HoldDescent(helm,c,vessel,snapshot);
                return;
            case NavigationPhase.SonarHold:
                ManeuverController.HoldForSonar(helm,c,snapshot);
                if(order==NavigationOrder.Mission)c.Missions.Update(helm,vessel);
                ManeuverController.PlanSonarDefence(c,vessel,snapshot,elapsed);
                return;
            case NavigationPhase.Mission:
                bool handled=MissionOperations.UpdateMission(helm,c,snapshot,elapsed);
                if(!c.Director.Drives)return;
                if(c.MissionMode==false)
                {
                    c.Demand=default;
                    c.Director.Decide(NavigationOrder.Passage,false,false,PropulsionState.Ready,false);
                }
                else if(handled)return;
                break;
            case NavigationPhase.Carrier:
                if(c.Return is not {} home || CarrierNavigation.UpdateCarrierReturn(helm,c,snapshot,home,elapsed))return;
                break;
            case NavigationPhase.Transit:
                if(PlanExtensionTransit(helm,c,vessel,snapshot,elapsed))return;
                break;
            default:
                return;
        }
        if (c.Route.HoldAnchor is { } anchor)
        {
            AlignOrHold(helm,c,vessel,snapshot,elapsed,anchor);
            return;
        }
        var destination = c.Return?.PlannedGoal ??
            GameVector.Num(ConvertUnits.ToSimUnits(DockingAccess.Destination(Level.Loaded)));
        float radius = c.Return != null ? CarrierNavigation.CarrierReturn.ApproachRadius :
            Math.Max(ConvertUnits.ToSimUnits(50 / Physics.DisplayToRealWorldRatio), c.Hull.Max(v => v.Length()) + 10);
        if(c.Return==null && Level.Loaded.EndOutpost==null)radius=ArrivalRoute.ExitRadius(c.Hull);
        FollowLeg(helm,c,vessel,snapshot,elapsed,destination,radius,c.Return!=null);
    }

    private static void FollowLeg(Steering helm,Context c,Submarine vessel,PhysicsSnapshot snapshot,
        float elapsed,System.Numerics.Vector2 destination,float radius,bool returning)
    {
        var arrival=RoutePlanner.FollowTransit(helm,c,vessel,snapshot,elapsed,destination,radius,returning,
            returning ? null : DockingController.TryForwardArrival);
        if(arrival is {} anchor)AlignOrHold(helm,c,vessel,snapshot,elapsed,anchor);
    }

    private static void AlignOrHold(Steering helm,Context c,Submarine vessel,PhysicsSnapshot snapshot,
        float elapsed,System.Numerics.Vector2 anchor)
    {
        c.IceRoute=default;
        c.Navigation.Reset();
        if(!DockingController.TryAlignAtArrival(helm,c,vessel,snapshot,elapsed))
            MotionController.KeepPosition(helm,c,snapshot,anchor);
    }

    // The automatic calibration trial owns its own native frame. Re-encoding
    // its sample here or after a native handover would overwrite that frame.
    private static void Commit(Steering helm,Context c)
    {
        if(!c.Director.OwnsOutput)return;
        bool attached=c.Director.Phase==NavigationPhase.Attached;
        if(attached)c.Output.Request(default);
        var startup=c.Director.Phase==NavigationPhase.PowerRecovery?c.PowerWindow:null;
        bool sent=c.Output.SendDriveCommand(helm,startup,attached);
        if(startup==null)return;
        c.CheckingPower=sent && !startup.Due(Timing.TotalTime);
        if(c.CheckingPower)c.ControlProblem=ControlReadiness.CheckingPower;
    }

    internal static void StopAtCurrent(Steering helm,Context c,Submarine vessel,string reason,bool emergency=true)
    {
        PrototypeNetwork.InvalidateModeRequests(vessel);
        c.Descent.Reset();
        c.DescentAnchor=null;
        c.Return=null;
        c.EmergencyStopped=emergency;
        ReleaseNavigation(c);
        c.Profiles.Dispose();ResetNavigation(c);
        helm.LevelStartSelected=false;helm.LevelEndSelected=false;helm.navigateTactically=false;helm.AIRamTimer=0;
        helm.PosToMaintain=vessel.WorldPosition;helm.SetMaintainPosition();NativeHelm.Stop(helm);helm.unsentChanges=true;
        c.Detail=reason;
        c.ObserveDecision();
        PrototypeDiagnostics.Sample(helm,emergency?"EmergencyHold":"DockedHold",c.Edges.Count,0,reason);
        Mod.Log(reason);
    }

    internal static void CancelReturn(Steering helm,Context c)
    {
        c.Return=null;
        ResetNavigation(c);
        ReleaseNavigation(c);
        if(!helm.Item.Removed && helm.AutoPilot && helm.LevelEndSelected && !helm.LevelStartSelected)
        {
            helm.LevelEndSelected=false;
            NativeHelm.Stop(helm);
            helm.steeringPath=null;
            helm.SetMaintainPosition();
            helm.unsentChanges=true;
        }
    }

    internal static void AcceptMissionOrder(Steering terminal, Context c,bool delivery)
    {
        DockingController.OnExplicitOrder(c);
        c.Return=null;
        if(c.Missions.HasQueuedChoice)
        {
            bool onMission=c.PowerHold || c.Descent.Confirmed ? !c.Suspended && c.MissionMode==true : MissionSelected(terminal);
            if(onMission)return; // Preserve the crew hold and departure timer.
            delivery=false;
        }
        if(AcceptProtectedOrder(c,!delivery))c.Output.ClearCommand();
        ResetNavigation(c);
        terminal.AutoPilot=true;
        if(TacticalBridge.IsTactical(terminal))
        {
            TacticalBridge.ApplyAcceptedPlan(terminal,delivery);
            return;
        }
        if(delivery)terminal.SetDestinationLevelEnd();
        else terminal.SetDestinationLevelStart();
        terminal.unsentChanges=true;
    }

    // Explicit exit from a single visit or an interrupted itinerary. No
    // objective is completed and no future crew check is disabled.
    internal static bool StartExitAfterWarning(Steering helm,Context c,Submarine sub,uint token)
    {
        if(token==0 || c.Owner!=null && c.Owner!=helm || c.PowerHold || c.CheckingPower ||
            c.EmergencyStopped || c.Descent.Warning || c.Descent.Confirmed && !CanRearmDescent(c,helm) ||
            c.Missions.OfferDeparture(sub,false,false,direct:true).Token!=token ||
            !ClaimNavigation(helm))return false;
        c.Missions.CancelDepartureOffer();
        c.Posts.Observe(helm,true,false);
        c.Return=null;
        ResetNavigation(c);
        c.Output.ClearCommand();
        helm.AutoPilot=true;
        if(TacticalBridge.IsTactical(helm))TacticalBridge.ApplyAcceptedPlan(helm,true);
        else StartFinalPassage(helm,c);
        c.MissionMode=false;
        c.Suspended=false;
        return true;
    }

    internal static void StartFinalPassage(Steering terminal,Context c)
    {
        terminal.SetDestinationLevelEnd();
        terminal.unsentChanges=true;
        c.MissionMode=false;
    }
}
