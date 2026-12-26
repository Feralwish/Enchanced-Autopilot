namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeRuntime
{
    // Invalidate decisions based on the previous physical observation, not the destination.
    // Brownouts may resume the same latched anchor, but cannot reuse docking/fire approval.
    internal static void InvalidateMotion(Context c)=>InvalidateMotionCore(c,false);
    private static void InvalidateMotionCore(Context c,bool preserveClearance)
    {
        c.Demand=default;
        c.Coordination.Reset();
        c.Return?.Request.Withdraw();
        c.Docking.RevokeClearance();
        c.ObstaclesCaptured=c.ObstaclesComplete=false;
        c.LandingX=null;
        c.ObstacleAlignment=null;
        c.IceRoute=System.Numerics.Vector2.Zero;
        c.IceRouteNodes=Array.Empty<System.Numerics.Vector2>();
        c.Navigation.Reset();c.Planner.Reset();c.Smoother.Reset();c.Combat.Reset();
        c.IntentionalWait=false;
        c.Route.Passage.Reset();
        // A temporary loss of control pauses the observation. It is not a new destination.
        c.Weapons.Clear();
        c.LastPlannerMode=null;
        c.MotionCheckPending=false;
        c.MotionBudgetLimited=false;
        IceController.ResetIceTrafficCore(c,preserveClearance);
    }
    private static void SuspendControl(Context c)=>SuspendControlCore(c,false);
    private static void SuspendControlCore(Context c,bool preservePower)
    {
        Api.V1.Release(c);
        c.Director.Decide(preservePower ? c.Director.Order : NavigationOrder.None, c.EmergencyStopped,
            false, PropulsionState.NoPower, false);
        EmergencyController.InterruptDescent(c);
        // A terminal outage can follow an engine outage. Keep the start of the
        // first interruption, even if the second one lasted only one frame.
        var interruption=c.PropulsionInterruption;
        if(preservePower && interruption==null && c.LastPhysics is {} observed)
            interruption=(Barotrauma.Timing.TotalTime,observed.State.Position);
        c.Suspended=true;
        c.SelectorObservedAt=double.NegativeInfinity;
        c.LastPhysics=null;
        c.UncontrolledDescent=false;
        VesselSystems.ResetStartupPower(c,preservePower);
        if(preservePower && c.Route.TravelNodes!=null)c.PropulsionInterruption=interruption;
        ApproachController.EndMissionIce(c);
        c.PowerHoldAnchor=null;
        c.Output.Suspend();
        c.PowerReadings.Reset();
        c.BallastHistory.Reset();
        c.SonarPower.Reset();
        c.SonarProblem=SonarNavigationProblem.None;c.SonarAnchor=null;
        InvalidateMotion(c);
        if(!preservePower)c.Route.Progress.ResetObservation();
        if(c.Route.GeometryJob is {Finished:false})c.Route.ResetGeometry(retainObservation:preservePower);
        c.Missions.CancelDepartureOffer();
        c.Missions.Departure.Reset();
        if(preservePower)c.Profiles.SuspendForPowerLoss();
        else c.Profiles.Dispose();
        c.UntilPlan=0;
        c.ObserveDecision();
    }
    internal static void ResetNavigation(Context c)=>ResetNavigationCore(c,false);
    internal static void ResetNavigationCore(Context c,bool preserveClearance,bool retainObservation=false)
    {
        Api.V1.Release(c);
        // Manual docking and a helm transfer can arrive on the same frame.
        DockingController.RememberMissionAttachment(c);
        // Changing the active mission or rebuilding an approach does not restore supply.
        // Transfer or release of the helm fully resets its startup window in SuspendControl.
        VesselSystems.ResetStartupPower(c,true);
        ApproachController.EndMissionIce(c);
        c.PowerHoldAnchor=null;
        c.SonarProblem=SonarNavigationProblem.None;c.SonarAnchor=null;
        InvalidateMotionCore(c,preserveClearance);
        c.Route.ResetTransit(retainObservation);
        c.LastPlannerMode=null;
        c.Profiles.ResetRoute();
        c.Docking.ResetApproach();
        c.HoldingSettled=false;
        c.QuietHold=false;
        MissionOperations.ResetObjective(c, preserveClearance || retainObservation);
        c.UntilPlan=0;
        c.Grounding.Reset();
        c.ImpactVessel=null;
    }
}
