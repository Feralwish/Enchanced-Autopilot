using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;
internal static class MissionOperations
{
    internal static void RestoreSite(Context c,MissionObjective previous)=>c.ObjectiveId=previous.Id;

    internal static void ResetDeparture(Steering terminal)
    {
        if(terminal.ControlledSub is {} vessel && PrototypeRuntime.TryContext(vessel,out var c) && c.Owner==terminal)
            c.Missions.Departure.Reset();
    }
    internal static string EndLocationName=>GameMain.GameSession?.EndLocation?.DisplayName.Value ?? "концу маршрута";
    internal static uint MissionCatalogueRevision()=>MissionCatalogue.Revision();

    // Neither a stopped search nor the port of the previous leg proves arrival.
    private static bool AtBeaconBerth(Context c,Submarine sub) =>
        c.Missions.AtBeacon && c.Missions.Current?.Id==MissionNavigation.BeaconId &&
        c.Missions.CrewBerth is {} berth && c.MissionAnchor==berth &&
        (c.MissionSettled && c.ObjectiveId==MissionNavigation.BeaconId ||
            c.Docking.MissionSecured && c.AtSelectedSite) &&
        sub.Velocity.LengthSquared()<.04f;

    internal static void ConfirmContinuation(Steering terminal, Context c)
    {
        if(c.Missions.AtBeacon)
        {
            if(terminal.ControlledSub is not {} sub || !c.Missions.AcceptBeacon(sub,AtBeaconBerth(c,sub),
                ()=>PrototypeRuntime.ClaimNavigation(terminal)))return;
            c.Missions.Update(terminal,sub);
        }
        else if(!c.Missions.TryConfirm(false,()=>PrototypeRuntime.ClaimNavigation(terminal)))return;
        ResumeAfterObjective(terminal,c);
    }

    private static bool CanOfferDeparture(Steering helm,Context c) =>
        c.Owner==helm && helm.HasPower && !c.Suspended && !c.PowerHold && !c.CheckingPower &&
        !c.Descent.Confirmed && !c.Descent.Warning && !c.EmergencyStopped && c.ControlProblem.Length==0 &&
        PrototypeRuntime.MissionSelected(helm) && !PrototypeRuntime.Standby(helm) &&
        !PrototypeRuntime.RunningControlTrial(helm);

    internal static bool DepartWithoutCrew(Steering helm,Context c,Submarine sub,uint token)
    {
        if(!PrototypeRuntime.IsAuthority || !CanOfferDeparture(helm,c) || helm.ControlledSub!=sub)return false;
        var progress=ReadProgress(helm,c,true);
        if(progress.Disabled || progress.Departure.Token!=token ||
            !c.Missions.LeaveWithoutCrew(sub,token,progress.CanContinue,AtBeaconBerth(c,sub),
                ()=>PrototypeRuntime.ClaimNavigation(helm)))return false;
        c.Missions.Update(helm,sub);
        ResumeAfterObjective(helm,c);
        return true;
    }
    private static void ResumeAfterObjective(Steering terminal,Context c)
    {
        PrototypeRuntime.ResetNavigation(c);
        TryFinalPassage(terminal,c,reset:false);
    }

    internal static bool TryFinalPassage(Steering terminal,Context c,bool reset=true)
    {
        if(c.Missions.FinishedHold || !c.Missions.ConsumeDelivery() && !c.Missions.FinalPassageDue)return false;
        if(reset)PrototypeRuntime.ResetNavigation(c);
        PrototypeRuntime.StartFinalPassage(terminal,c);
        return true;
    }
    internal static bool SelectMission(Steering terminal,int id)=>SelectMissionRequest(terminal,id,false);
    internal static bool SelectMissionRequest(Steering terminal,int id,bool freshAfterStop)
    {
        if(!PrototypeRuntime.IsAuthority || !AutopilotScope.Allows(terminal) || !terminal.HasPower || terminal.ControlledSub is not {} vessel || Level.Loaded==null)return false;
#if CLIENT
        if(terminal.DisableControls)return false;
        freshAfterStop=true; // Authority on a client means a local, synchronous command.
#endif
        PrototypeRuntime.EnsureContext();
        var c = PrototypeRuntime.ContextFor(vessel);
        // Only a new operator command after refloating may release the emergency.
        // TrySelect validates the actual mission before ClaimNavigation clears it.
        if(c.EmergencyStopped && !MissionNavigation.CanReleaseEmergency(freshAfterStop,vessel,EmergencyController.HasGroundSupport))return false;
        c.Missions.ReadForConsole(terminal,vessel);
        if(!c.Missions.TrySelect(id,()=>PrototypeRuntime.ClaimNavigation(terminal),out bool delivery))return false;
        PrototypeRuntime.AcceptMissionOrder(terminal,c,delivery);
        return true;
    }
    internal static bool UpdateMission(Steering terminal,Context c,PhysicsSnapshot snapshot,float elapsed)
    {
        var vessel=terminal.ControlledSub!;
        var objective=c.Missions.Update(terminal,vessel);
        if(c.Missions.FinishedHold)
        {
            if(c.ObjectiveId!=-4){PrototypeRuntime.ResetNavigation(c);c.ObjectiveId=-4;}
            MotionController.KeepPosition(terminal,c,snapshot,StationController.HoldAnchor(c,snapshot.State.Position));
            c.MissionMotion=c.Missions.WaitingCrew?"Ожидание возвращения экипажа":"Удержание позиции";
            c.IceRoute=NVector.Zero;
            return true;
        }
        if(c.Missions.WaitingForSelection)
        {
            if(c.ObjectiveId!=-2){PrototypeRuntime.ResetNavigation(c);c.ObjectiveId=-2;}
            MotionController.KeepPosition(terminal,c,snapshot,StationController.HoldAnchor(c,snapshot.State.Position));
            c.MissionMotion="Удержание: выберите задание";
            c.Detail="Manual mission ordering: waiting for operator selection";
            c.IceRoute=NVector.Zero;
            return true;
        }
        // Failure/removal of the last stop and explicit completion share the
        // same transition before normal transit or outpost docking is allowed.
        if(TryFinalPassage(terminal,c))return false;
        if(objective==null || objective.IsDelivery && !objective.AwaitingConfirmation)
        { DockingController.ResetMissionDock(c); c.Missions.Departure.Reset(); return false; }
        if(c.MissionApproachAttempted && Mod.Settings.Options.Approach==TargetApproach.KeepDistance)
            PrototypeRuntime.ResetNavigationCore(c,true);
        bool newSignal=c.Missions.UpdateRouteIdentity();
        if(c.ObjectiveId!=objective.Id)
        {
            PrototypeRuntime.ResetNavigation(c);c.ObjectiveId=objective.Id;
        }
        else if(newSignal)
        {
            DockingController.ResetMissionDock(c);
            // A recovered signal needs a new path even if it is close to the
            // old one. Keep the crew berth and the vessel's safety monitors.
            ApproachController.EndMissionIce(c);StationController.ResetMissionLeg(terminal,c);
            c.MissionKeepDistance=c.Standby.Restore(c.Missions);
            c.Wreck.Reset();
        }
        if(c.Docking.MissionDock!=null && (objective.ConditionsMet || objective.AwaitingConfirmation ||
            objective.PositionWorld==null || objective.IsCombat || objective.Unsupported ||
            Mod.Settings.Options.MissionDocking!=MissionDockingMode.WhenPossible))
            DockingController.ResetMissionDock(c);
        if(c.Standby.Watching && Mod.Settings.Options.Approach==TargetApproach.Minimum)
        {
            if(!objective.ConditionsMet && !objective.AwaitingConfirmation && objective.PositionWorld!=null &&
                c.Standby.Reopened(c,vessel,snapshot))
            {
                StationController.ResetMissionLeg(terminal,c);
                c.MissionKeepDistance=false;
                c.ApproachSearch.RestartLeg(refine:true);
            }
        }
        if(DockingController.TryReopenMissionDock(terminal,c,snapshot,objective,elapsed))return true;
        if(StationController.TryHoldCrewBerth(terminal,c,vessel,snapshot,objective))return true;
        if(objective.ConditionsMet || objective.AwaitingConfirmation && !objective.Unsupported || objective.PositionWorld is not {} target)
        {
            ApproachController.EndMissionIce(c);
            MotionController.KeepPosition(terminal,c,snapshot,StationController.HoldAnchor(c,snapshot.State.Position));
            c.MissionMotion=c.Missions.WaitingForSignal ? MissionNavigation.AwaitingSignal : "Удержание позиции";
            if(objective.Unsupported)c.Missions.AllowOperatorFallback();
            UpdateMissionDeparture(terminal,c,vessel);
            c.Detail="Mission hold: "+objective.Status;
            c.IceRoute=NVector.Zero;
            return true;
        }
        c.Missions.Departure.Reset();
        return ApproachController.Navigate(terminal,c,vessel,snapshot,objective,target,elapsed);
    }

    internal static void UpdateMissionDeparture(Steering terminal,Context c,Submarine vessel)
    {
        var options=Mod.Settings.Options;
        bool eligible=terminal.HasPower && c.Missions.CanAutomaticallyConfirm;
#if CLIENT
        eligible &= !terminal.DisableControls;
#endif
        if(c.Missions.Departure.Update(Timing.TotalTime,eligible,
            eligible?c.Missions.CrewOutside(vessel):0,options.DepartureDelay,options))
        {
            if(c.Missions.CrewOutside(vessel)==0 && c.Missions.CanAutomaticallyConfirm && c.Missions.Confirm(automatic:true))
            { ResumeAfterObjective(terminal,c); c.MissionMotion="Продолжение маршрута"; }
            else c.Missions.Departure.Reset();
        }
        else if(eligible)
            c.MissionMotion=c.Missions.Departure.Outside>0?
                $"Ожидание возвращения экипажа ({c.Missions.Departure.Outside})":
                $"Отплытие через {c.Missions.Departure.Remaining} с";
    }

    internal static void ResetObjective(Context c, bool preserveSelection)
    {
        c.Missions.Departure.Reset();
        c.Return?.ResetLeg();
        StationController.ResetSite(c);
        if(!preserveSelection)c.ObjectiveId=-1;
        c.MissionApproachAttempted=false;c.MissionApproachUnavailable=false;c.MissionApproachDetail="";c.ApproachSearch.Reset();
        c.MissionKeepDistance=c.Standby.Restore(c.Missions) && c.MissionMode==true;
        c.Wreck.Reset();
        c.LastMissionPath=-100;
        c.MissionMotion="";
    }

    internal readonly record struct MissionProgress(MissionNavigation? Active, MissionObjective? Objective,
        bool Disabled, bool CanContinue, bool Automatic,(uint Token,int Count) Departure,bool ExitOnly);

    // Re-read completed work during a propulsion hold, even when no motion tick is due.
    internal static MissionProgress ReadProgress(Steering terminal, Context? c, bool missionActive)
    {
        var vessel = terminal.ControlledSub;
        var active = missionActive && Level.Loaded != null && c is { EmergencyStopped:false } && vessel != null
            ? c.Missions : null;
        var objective = active?.ReadForConsole(terminal, vessel!);
        bool sonarStopped = c is { SonarProblem:not SonarNavigationProblem.None, SonarAnchor:{} } &&
            vessel?.Velocity.LengthSquared() < .0225f;
        bool disabled = false;
#if CLIENT
        disabled = terminal.DisableControls;
#endif
        bool ready = terminal.HasPower && !disabled && active?.CanContinue(c?.MissionAnchor != null || sonarStopped,
            vessel?.Velocity.LengthSquared() < .04f) == true;
        if(active is {AtBeacon:true} && terminal.HasPower && !disabled && c!=null && vessel!=null)
            ready=active.CanLeaveBeacon(vessel,AtBeaconBerth(c,vessel));
        bool automatic = active?.Single!=true && objective is { ConditionsMet:true, RequiresLeavingVessel:false } &&
            Mod.Settings.Options.Resumption == RouteResumption.Automatic;
        (uint Token,int Count) departure=default;
        bool exitOnly=false;
        if(c!=null && vessel!=null && (c.Owner==terminal || c.Owner==null))
        {
            if(!disabled && terminal.HasPower && !c.EmergencyStopped && !c.PowerHold && !c.CheckingPower &&
                !PrototypeRuntime.RunningControlTrial(terminal))
            {
                bool mission=active!=null && CanOfferDeparture(terminal,c);
                bool beacon=mission && AtBeaconBerth(c,vessel);
                if(mission || PrototypeRuntime.CanRearmDescent(c,terminal) ||
                    c.Suspended && !c.Descent.Confirmed && !c.Descent.Warning)
                {
                    // Visiting one point has no next objective to confirm. Only
                    // an explicit choice of the end destination may bypass its guard.
                    exitOnly=!mission || !(c.Missions.WaitingCrew || ready || c.Missions.CanAutomaticallyConfirm || beacon);
                    departure=c.Missions.OfferDeparture(vessel,ready,beacon,direct:exitOnly);
                }
            }
            if(departure.Token==0)c.Missions.CancelDepartureOffer();
        }
        return new(active, objective, disabled, ready, automatic,departure,exitOnly && departure.Count>0);
    }

}
