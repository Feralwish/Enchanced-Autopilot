using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static class CarrierNavigation
{
    internal const string ReturnModeText="ВОЗВРАТ И СТЫКОВКА С НОСИТЕЛЕМ";

    internal static bool ReturnSelected(Steering helm)
    {
        if(!PrototypeRuntime.Selected(helm) || helm.LevelStartSelected)return false;
        if(!PrototypeRuntime.IsAuthority)return PrototypeNetwork.ReadConsole(helm).Mode==ReturnModeText;
        return helm.ControlledSub is {} sub && PrototypeRuntime.TryContext(sub,out var c) && c.Owner==helm && c.Return!=null;
    }

    // A native remote station can lose its transducer or acquire a different
    // craft before the next PollControl. Never let the shared end-of-level
    // selector start a passage on that craft, even for one steering tick.
    internal static bool SuspendUnboundReturn(Steering helm)
    {
        if(!PrototypeRuntime.IsAuthority || !helm.AutoPilot || !helm.LevelEndSelected || helm.MaintainPos || helm.LevelStartSelected)return false;
        foreach(var (craft,c) in PrototypeRuntime.ActiveVessels)
        {
            if(c.Return is not {} order || c.Owner!=helm)continue;
            if(helm.ControlledSub==craft && AutopilotScope.Carrier(helm)==order.Carrier)return false;
            PrototypeRuntime.ReleaseNavigation(c);
            order.Request.Withdraw();
            NativeHelm.Stop(helm);
            c.Docking.RevokeClearance();
            order.Problem="ПОТЕРЯНА СВЯЗЬ С НОСИТЕЛЕМ";
            if(helm.ControlledSub==null && AutopilotScope.Allows(craft) && !order.Carrier.Removed)return true;
            PrototypeRuntime.CancelReturn(helm,c);
            return true;
        }
        return false;
    }


    // The carrier belongs to the order, never to the nearest vessel in the world.
    // Keep the intended pair separate from active alignment: on a long route
    // the carrier still needs to be a normal moving obstacle.
    internal sealed class CarrierReturn(Submarine carrier)
    {
        public const float ApproachRadius=CarrierApproachPolicy.ApproachRadius;
        public readonly Submarine Carrier=carrier;
        internal readonly RecoveryRequest Request=new();
        public DockingAlignment? Pair;
        public NVector? PlannedGoal;
        public NVector? WaitingAt;
        public string Problem="";
        public bool Near;
        public NVector CurrentGoal=>Pair?.Geometry.Staging ?? GameVector.Num(ConvertUnits.ToSimUnits(Carrier.WorldPosition));

        internal void ResetLeg()
        {
            Request.Withdraw();
            Pair=null;PlannedGoal=null;WaitingAt=null;
            Near=false;Problem="";
        }

        public DockingPort? AssignedBerth(Submarine child)
        {
            foreach(var entity in MapEntity.MapEntityList)
                if(entity is LinkedSubmarine link && !link.Removed && link.Sub==child && link.Submarine==Carrier)
                    foreach(var attached in link.linkedTo)
                        if(attached is Item item && !item.Removed && item.Submarine==Carrier &&
                            item.GetComponent<DockingPort>() is {} port)return port;
            return null;
        }
    }

    internal static bool HoldAttachedCraft(Steering helm,Context c,Submarine craft)
    {
        if(!craft.DockedTo.Any())return false;
        bool home=craft.DockedTo.Contains(c.Return!.Carrier);
        PrototypeRuntime.StopAtCurrent(helm,c,craft,home?"Carrier docking completed: native holding":"Craft attached elsewhere: native holding",emergency:false);
        return true;
    }

    private static void ResetCarrierLeg(Steering helm,Context c,CarrierReturn order)
    {
        // A dropped local approach must not carry a previously verified
        // entrance, waiting pose or braking priority into a new leg.
        if(c.Docking.Alignment!=null && order.Pair==c.Docking.Alignment)order.Pair=null;
        c.Route.ResetGeometry();
        c.Navigation.Reset();c.Planner.Reset();c.Smoother.Reset();
        DockingController.SetCarrierAlignment(c,null);
        c.Route.InvalidateArrival();
        c.HoldingSettled=false;c.QuietHold=false;
        c.ObstaclesCaptured=false;
        helm.steeringPath=null;
        order.PlannedGoal=null;
    }

    // True when this frame produced a local command. Otherwise the shared
    // geometry planner and route follower take the craft to PlannedGoal.
    internal static bool UpdateCarrierReturn(Steering helm,Context c,PhysicsSnapshot snapshot,CarrierReturn order,float dt)
    {
        var craft=helm.ControlledSub!;
        var position=snapshot.State.Position;
        bool Wait(string problem,DockingAlignment? reserved=null)
        {
            if(reserved==null)order.Request.Withdraw();
            if(order.WaitingAt==null || c.Docking.Alignment!=null || order.PlannedGoal!=null)
            {
                ResetCarrierLeg(helm,c,order);
                order.WaitingAt=position;
            }
            if(reserved!=null)order.Pair=reserved;
            order.Problem=problem;
            c.IceRoute=NVector.Zero;
            MotionController.KeepPosition(helm,c,snapshot,order.WaitingAt.Value);
            c.Detail="Carrier return: "+problem;
            return true;
        }

        if(AutopilotScope.Carrier(helm)!=order.Carrier || !DockingAlignment.HasPhysics(order.Carrier))
            return Wait("ПОТЕРЯНА СВЯЗЬ С НОСИТЕЛЕМ");
        if(order.Pair is {} old && (!DockingAccess.Controlled(helm,old.Own,old.Target) ||
            old.Target.Item.Submarine!=order.Carrier))
        {
            ResetCarrierLeg(helm,c,order);
            order.Request.Withdraw();
            order.Pair=null;c.Docking.RetrySearch();
        }
        if(order.Pair==null)
        {
            if(c.Docking.BeginSearch(Timing.TotalTime))
            {
                order.Pair=DockingAlignment.Select(helm,craft,order.Carrier,order.AssignedBerth(craft),out bool busy);
                order.Problem=busy?"ОЖИДАНИЕ СВОБОДНОГО ПОРТА НОСИТЕЛЯ":"НЕТ СОВМЕСТИМОГО ПОРТА НОСИТЕЛЯ";
            }
            if(order.Pair==null)return Wait(order.Problem);
        }

        var pair=order.Pair;
        pair.TrackPort();
        var staging=pair.Geometry.Staging;
        if(!PhysicsPredictor.Finite(staging) || !PhysicsPredictor.Finite(pair.Geometry.PortVelocity))
            return Wait("ПОТЕРЯНА СВЯЗЬ С НОСИТЕЛЕМ");
        float range=NVector.Distance(position,staging);
        // Hysteresis keeps a slight drift from restarting a level-wide search.
        // Transition from an outer approach ring only with a live local corridor.
        order.Near=CarrierApproachPolicy.Near(range,order.Near || c.Route.HoldAnchor!=null);
        double now=Timing.TotalTime;
        if(!order.Request.Renew(craft.ID,snapshot.Model,range,order.Near,now))
            return Wait(ControlReadiness.InsufficientDepth,pair);
        if(CarrierCoordination.First(order.Carrier,now)!=order)
            return Wait("ОЖИДАНИЕ СВОБОДНОГО ПОРТА НОСИТЕЛЯ",pair);
        if(order.Near && CarrierApproachPolicy.MustWait(snapshot.Model,pair.Geometry.PortVelocity,order.WaitingAt!=null))
        {
            return Wait("ОЖИДАНИЕ СНИЖЕНИЯ СКОРОСТИ НОСИТЕЛЯ",pair);
        }

        order.Problem="";
        order.WaitingAt=null;
        if(order.Near)
        {
            if(c.Docking.Alignment!=pair)
            {
                ResetCarrierLeg(helm,c,order);
                DockingController.SetCarrierAlignment(c,pair);
            }
            c.Route.SetArrivalPoint(staging);
            c.IceRoute=NVector.Zero;
            DockingController.AlignPorts(helm,c,snapshot,pair,dt);
            return true;
        }

        if(c.Docking.Alignment!=null || c.Route.HoldAnchor!=null || order.PlannedGoal==null ||
            CarrierApproachPolicy.GoalMoved(range,NVector.DistanceSquared(order.PlannedGoal.Value,staging)))
        {
            ResetCarrierLeg(helm,c,order);
            order.PlannedGoal=staging;
        }
        return false;
    }
}
