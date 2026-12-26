using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using System.Runtime.InteropServices;

namespace EnhancedAutopilot.Prototype;

internal static partial class EmergencyController
{
    // Loss of observation cannot prove recovery, nor cancel a confirmed pause.
    internal static void InterruptDescent(Context c)
    {
        PrototypeRuntime.RevokeDescentOffers(c);
        c.Descent.Interrupt();
        c.DescentAnchor=null;
        c.DescentSample=double.NaN;
    }

    internal static void ObserveDescent(Steering helm,Context c,Submarine vessel,PhysicsSnapshot snapshot,
        PropulsionState control)
    {
        if(control!=PropulsionState.Ready)
        {
            InterruptDescent(c);
            return;
        }
        int topology=ControlWiring.TopologyRevision(helm);
        if(c.DescentTopology!=topology)InterruptDescent(c);
        c.DescentTopology=topology;
        bool paused=c.Descent.Confirmed, ready=c.Descent.Ready, warning=c.Descent.Warning;
        double now=Timing.TotalTime;
        // Read the previous virtual request before encoding this survey.
        // On calibrated wiring the raw signal can have the opposite sign.
        c.Descent.Observe(snapshot,(float)(now-c.DescentSample),c.Output.Requested.Y>=99,true,
            anticipate:Mod.Settings.Options.DescentResponse==DescentResponse.Early);
        c.DescentSample=now;
        if(!warning && c.Descent.Warning)
        {
            PrototypeRuntime.InvalidateMotion(c);
            c.Missions.Departure.Reset();
            c.BerthRecovery=null;
        }
        if(!paused && c.Descent.Confirmed)
        {
            // Withdraw the approach, not the operator's destination. No cached
            // arrival, port clearance or departure countdown survives the fall.
            c.Route.ResetTransit(retainObservation:true);
            c.Docking.ResetApproach();
            c.Return?.ResetLeg();
            ApproachController.EndMissionIce(c);
            helm.steeringPath=null;
            PrototypeNetwork.InvalidateModeRequests(vessel);
        }
        else if(ready && !c.Descent.Ready)PrototypeNetwork.InvalidateModeRequests(vessel);
    }

    internal static void HoldDescent(Steering helm,Context c,Submarine vessel,PhysicsSnapshot snapshot)
    {
        c.Docking.RevokeClearance();
        c.IceRoute=default;
        var (model,state)=snapshot;
        if(c.Descent.Warning || !model.CanControlDepth())c.DescentAnchor=null;
        else if(c.DescentAnchor==null && state.Velocity.LengthSquared()<=.04f)
            c.DescentAnchor=state.Position;

        // Brake first. Following a point from before the flood can drive the
        // vessel back into the slope it just escaped.
        if(c.DescentAnchor is {} point)
        {
            MotionController.KeepPosition(helm,c,snapshot,point);
            c.Demand.Offer(DemandSource.Safety,c.Demand.Value);
        }
        else
        {
            var flow=RouteFlow.Sample(CollectionsMarshal.AsSpan(c.Currents),state.Position);
            var brake=PhysicsPredictor.BrakeCommand(model,state,flow);
            if(c.Descent.Warning)brake.Y=100;
            c.Demand.Offer(DemandSource.Safety,brake);
        }
        c.Detail=c.Descent.Warning ? "Descent: arrest" :
            c.Descent.Ready ? "Descent: holding after recovery" : "Descent: stabilizing";
    }

    internal static bool CanResume(Steering terminal,Context c,out bool grounded)
    {
        grounded=false;
        if(!PrototypeRuntime.IsAuthority || !PrototypeRuntime.IsCurrentLevel || Level.Loaded==null ||
            c.Owner!=terminal || !c.Descent.Ready || !c.Descent.Confirmed || c.Descent.Warning ||
            c.Suspended || c.PowerHold || c.CheckingPower || c.EmergencyStopped || c.ControlProblem.Length!=0 ||
            c.Director.Phase!=NavigationPhase.DescentHold || !PrototypeRuntime.Selected(terminal) ||
            !terminal.HasPower || terminal.Item.Removed || terminal.ControlledSub is not {} vessel ||
            HelmControl.RunningControlTrial(terminal) || !(vessel.Velocity.LengthSquared()<=.04f) ||
            !((Timing.TotalTime-c.DescentSample) is >=0 and <=.5) ||
            c.DescentTopology!=ControlWiring.TopologyRevision(terminal))
            return false;
#if CLIENT
        if(terminal.DisableControls)return false;
#endif
        grounded=!MissionNavigation.CanReleaseEmergency(true,vessel,HasGroundSupport);
        return !grounded;
    }
}
