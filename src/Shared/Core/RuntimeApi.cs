using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System.Runtime.CompilerServices;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// Stable entry points for the game, network layer, recorder and test range.
// The range recognises automatic docking by the declaring type on the stack.
internal static partial class PrototypeRuntime
{
    internal static bool ControlAnalysisAvailable => HelmControl.ControlAnalysisAvailable;
    internal static bool ReturnSelected(Steering helm) =>
        CarrierNavigation.ReturnSelected(helm);
    internal static bool SuspendUnboundReturn(Steering helm) =>
        CarrierNavigation.SuspendUnboundReturn(helm);
    internal static ControlAnalysisReport ReadControlAnalysis(Steering helm) =>
        HelmControl.ReadControlAnalysis(helm);
    internal static bool ControlAnalysisRequest(Steering helm,ControlAnalysisAction action,Character? actor) =>
        HelmControl.ControlAnalysisRequest(helm, action, actor);
    internal static void CheckControlTrialOwner(Steering helm) =>
        HelmControl.CheckControlTrialOwner(helm);
    internal static bool RunningControlTrial(Steering helm) =>
        HelmControl.RunningControlTrial(helm);
    internal static bool DriveControlTrial(Steering helm) =>
        HelmControl.DriveControlTrial(helm);
    internal static void StopControlTrial(Steering helm) =>
        HelmControl.StopControlTrial(helm);
    internal static bool DeleteCalibrations() =>
        HelmControl.DeleteCalibrations();
    internal static bool RequestDisplayedAnalysis(Steering helm,ControlAnalysisReport displayed,Character? actor) =>
        AnalysisRequest.RequestDisplayedAnalysis(helm, displayed, actor);
    internal static ConsoleSnapshot GetConsole(Steering terminal) =>
        TerminalPresentation.GetConsole(terminal);
    internal static int? TacticalDockPair(Steering helm) =>
        DockingController.TacticalDockPair(helm);
    internal static void ApplyTacticalDock(Steering helm, int pair) =>
        DockingController.ApplyTacticalDock(helm, pair);
    internal static bool ApplyPortCommand(Steering helm,int pair,bool depart,Character actor) =>
        DockingController.ApplyPortCommand(helm,pair,depart,actor);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UpdateAutomaticDocking(Barotrauma.Items.Components.Steering helm,Context c,PhysicsSnapshot snapshot,float dt) =>
        DockingController.UpdateAutomaticDocking(helm, c, snapshot, dt);
    internal static bool ApproveIceFire(Steering terminal,int token) =>
        IceClearanceController.ApproveIceFire(terminal, token);
    internal static bool CanFireIce(Turret turret) =>
        IceClearanceController.CanFireIce(turret);
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void OfferIceTarget(Turret turret,Character character,ref XVector? target) =>
        IceClearanceController.OfferIceTarget(turret, character, ref target);
    internal static uint MissionCatalogueRevision() =>
        MissionOperations.MissionCatalogueRevision();
    internal static void Continue(Steering terminal)
    {
        if(!IsAuthority || !MissionSelected(terminal) || terminal.ControlledSub is not {} vessel ||
            !TryContext(vessel,out var c) || c.Descent.Confirmed || c.Descent.Warning || !GetConsole(terminal).CanContinue)return;
        MissionOperations.ConfirmContinuation(terminal, c);
    }
    internal static bool ResumeAfterDescent(Steering terminal)
    {
        if(!IsAuthority || terminal.ControlledSub is not {} vessel || !TryContext(vessel,out var c) ||
            !EmergencyController.CanResume(terminal,c,out _))return false;
        PrototypeNetwork.InvalidateModeRequests(vessel);
        c.Descent.Reset();
        c.DescentAnchor=null;
        ResetNavigationCore(c,false,retainObservation:true);
        terminal.steeringPath=null;
        return true;
    }

    internal static bool SelectMission(Steering terminal,int id) =>
        MissionOperations.SelectMission(terminal, id);
    internal static bool SelectMissionRequest(Steering terminal,int id,bool freshAfterStop) =>
        MissionOperations.SelectMissionRequest(terminal, id, freshAfterStop);
    internal static Vector2? TacticalDestination(Steering helm, out bool atLevelEnd) =>
        TerminalPresentation.TacticalDestination(helm, out atLevelEnd);
#if SERVER
    internal static bool CanRequestNetworkMode(Steering terminal,bool freshAfterStop) =>
        EmergencyController.CanRequestNetworkMode(terminal, freshAfterStop);
#endif
}
