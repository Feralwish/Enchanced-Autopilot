using Barotrauma;
using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;

namespace EnhancedAutopilot.Prototype;

internal sealed class CarrierCoordination
{
    private readonly CarrierPace pace=new();
    private DockingAlignment? joining;
    internal int ActiveId=>pace.ActiveId;
    internal bool Limited=>pace.Limited;
    internal float TargetSpeed=>pace.TargetSpeed;

    internal void Reset()
    {
        joining=null;
        pace.Reset();
    }

    // Native capture ends the child's return order before the two locks
    // necessarily engage. Only that exact, mutually connected pair may keep
    // the speed limit after the radio request has gone away.
    private bool Coupling=>joining is {} pair && !pair.Own.Item.Removed && !pair.Target.Item.Removed &&
        pair.Own.Docked && pair.Target.Docked && pair.Own.DockingTarget==pair.Target &&
        pair.Target.DockingTarget==pair.Own && !(pair.Own.IsLocked && pair.Target.IsLocked);

    // Extrapolating the inbound hull at its current speed would take it
    // straight through the carrier. Use the docking controller's verified
    // relative trajectory only while both helms still honour this approach.
    internal bool HasVerifiedApproach(Context main,Submarine carrier,Submarine craft,
        System.Numerics.Vector2 carrierVelocity,System.Numerics.Vector2 craftVelocity,double now)
    {
        if(craft.ID!=ActiveId || joining is not {} pair || main.EmergencyStopped || main.Suspended ||
            main.UncontrolledDescent || main.Combat.Mode!=EncounterMode.Route || main.Route.HoldAnchor!=null ||
            main.Director.Phase is not (NavigationPhase.Transit or NavigationPhase.Mission) ||
            !PrototypeRuntime.TryContext(craft,out var child) || child.Return is not {} order ||
            order.Pair!=pair || child.Docking.Alignment!=pair || !child.ObstaclesComplete ||
            child.UncontrolledDescent || child.Combat.Mode!=EncounterMode.Route ||
            !order.Request.ClosingAsPredicted(carrierVelocity,craftVelocity,now))return false;
        return First(carrier,now)==order;
    }

    // Both helms run on the same authority. The return order is the queue
    // entry. There is no global list to clean up on unload or helm transfer.
    internal static CarrierNavigation.CarrierReturn? First(Submarine carrier,double now)
    {
        if(PrototypeRuntime.TryContext(carrier,out var main) && main.Coordination.Coupling)return null;
        CarrierNavigation.CarrierReturn? first=null;
        foreach(var c in PrototypeRuntime.ActiveContexts)
        {
            if(c.Return is not {} order || order.Carrier!=carrier || !order.Request.Fresh(now) ||
                !order.Request.Before(first?.Request) || c.Director.Phase!=NavigationPhase.Carrier ||
                c.EmergencyStopped || c.Suspended || order.Pair is not {} pair ||
                c.Owner is not {HasPower:true} helm || helm.Item.Removed || !PrototypeRuntime.Selected(helm) ||
                helm.LevelStartSelected || helm.ControlledSub is not {} craft || craft.Removed ||
                craft.ID!=order.Request.CraftId || craft.DockedTo.Any() || pair.Target.Item.Submarine!=carrier ||
                !DockingAccess.Controlled(helm,pair.Own,pair.Target) || AutopilotScope.Carrier(helm)!=carrier)
                continue;
            first=order;
        }
        return first;
    }

    internal RouteGuidance Coordinate(Context c,Submarine vessel,PhysicsSnapshot snapshot,
        RouteGuidance guidance,bool cruising,float elapsed)
    {
        if(!cruising || guidance.ApproachStand || c.Return!=null ||
            c.Director.Phase is not (NavigationPhase.Transit or NavigationPhase.Mission) ||
            c.EmergencyStopped || c.Suspended || c.UncontrolledDescent || c.Route.HoldAnchor!=null ||
            c.Navigation.Active || c.Navigation.Blocked || c.Combat.Mode!=EncounterMode.Route)
        {
            Reset();
            return guidance;
        }
        double now=Timing.TotalTime;
        bool capturing=Coupling;
        var order=capturing?null:First(vessel,now);
        if(!capturing)joining=order?.Pair;
        if(!capturing && order==null && !pace.Limited)
        {
            Reset();
            return guidance;
        }
        var velocity=guidance.Velocity ?? RouteLookahead.CorridorVelocity(snapshot,[],0,
            new(snapshot.State.Position+guidance.Offset,0));
        if(velocity is not {} desired)
        {
            Reset();
            return guidance;
        }
        var adjusted=pace.Advance(snapshot,desired,order?.Request,now,elapsed,capturing);
        return pace.Limited ? guidance with {Velocity=adjusted} : guidance;
    }
}
