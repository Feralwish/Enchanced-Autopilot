using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeRuntime
{
    internal static bool CanRearmDescent(Context c,Steering helm) =>
        c.Descent.Confirmed && c.Suspended && (c.Owner==null || c.Owner==helm) &&
        (!helm.AutoPilot || helm.MaintainPos && !helm.navigateTactically || c.Owner==null && Selected(helm)) &&
        helm.AIRamTimer<=0;

    // A native velocity input can skip UpdateAutoPilot while the same
    // destination is still selected. Observe the selector separately from
    // the motion clock. Creating a bot order samples the console's hull.
    private static void ObserveOwnedSelector(Context c,Steering helm,bool active)
    {
        c.SelectorObservedAt=double.NegativeInfinity;
        if(!active || c.Suspended || !c.Director.Drives || c.MissionMode!=helm.LevelStartSelected ||
            helm.LevelStartSelected==helm.LevelEndSelected || helm.Item.Submarine is not {} station)return;
        c.SelectorObservedAt=Timing.TotalTime;
        c.SelectorOrigin=station.WorldPosition;
    }

    // Steering.user can refer to the last bot after it left the console.
    private static bool BotAtHelm(Steering helm) =>
        helm.user is {IsBot:true} actor && HelmControl.CanOperate(helm,actor);

    // Creating an AI order can seed PosToMaintain at the ship before a bot
    // has taken the helm. Native UpdateAutoPilot reads this value even when
    // the selected destination still says passage. Never clear a waypoint,
    // an actual hold or a new owner's order.
    private static bool CanDiscardIdleAnchor(Context c,Steering helm,Submarine vessel)
    {
        if(c.Owner!=helm || c.Suspended || c.EmergencyStopped || c.PowerHold || c.Descent.Confirmed ||
            !c.Director.Drives || c.MissionMode is not bool mission ||
            c.Director.Order!=NavigationDirector.Destination(mission,c.Return!=null) ||
            helm.Item.Removed || helm.ControlledSub!=vessel || !helm.HasPower ||
            !helm.AutoPilot || helm.MaintainPos || helm.navigateTactically || !(helm.AIRamTimer<=0) ||
            helm.LevelStartSelected!=mission || helm.LevelEndSelected==mission ||
            helm.PosToMaintain is not {} anchor || BotAtHelm(helm))return false;
#if CLIENT
        if(helm.DisableControls)return false;
#endif
        // Accept an exact native snapshot, never a radius around the boat.
        // An AI assignment may precede the next fixed physics step.
        double age=Timing.TotalTime-c.LastUpdate;
        bool driveSnapshot=age>=0 && age<=Timing.Step*1.5 &&
            (anchor==vessel.WorldPosition || anchor==c.LastHelmPosition);
        double sincePoll=Timing.TotalTime-c.SelectorObservedAt;
        bool selectorSnapshot=sincePoll>=0 && sincePoll<=Timing.Step*1.5 && helm.Item.Submarine is {} station &&
            (anchor==station.WorldPosition || anchor==c.SelectorOrigin);
        if(!driveSnapshot && !selectorSnapshot)return false;
        return !HasPendingHold(helm);
    }

    private static bool HasPendingHold(Steering helm)
    {
        // A bot can have received the order but not reached the console yet.
        // Only look for this on the conflicting frame, never on a normal tick.
        foreach(var actor in Character.CharacterList)
        {
            if(actor is not {Removed:false,IsDead:false,IsBot:true,CurrentOrders:{} orders})continue;
            foreach(var order in orders)
                if((order.TargetItemComponent==helm || order.TargetEntity==helm.Item) &&
                    order.Identifier=="steer" && order.Option=="maintainposition")return true;
        }
        return false;
    }

    // Mission selection and a manual study can also claim the helm. They
    // must not release a grounded stop simply because this is not a departure.
    private static bool CanTakeControl(Context c,Submarine vessel,bool departing,bool manualStop) =>
        (!departing || c.Missions.CanDepart(vessel)) && (manualStop || !c.EmergencyStopped ||
            MissionNavigation.CanReleaseEmergency(true,vessel,EmergencyController.HasGroundSupport));

    private static bool ClaimPost(Context c,Steering terminal,Submarine vessel,bool departing,bool manualStop)
    {
        if(!CanTakeControl(c,vessel,departing,manualStop))return false;
        if(!c.Posts.Grant(c.Owner,terminal,true,c.EmergencyStopped,Timing.TotalTime))return false;
        PrototypeNetwork.InvalidateModeRequests(vessel,terminal);
        if(c.Owner!=terminal)TransferNavigation(c,terminal,manualStop?HandoffReason.ManualHold:HandoffReason.ExplicitClaim);
        // A hold is always available, but only a new order after refloating
        // can release a grounded stop.
        if(!manualStop)c.EmergencyStopped=false;
        return true;
    }

    private static bool AcceptProtectedOrder(Context c,bool mission)
    {
        if((!c.PowerHold && !c.Descent.Confirmed) || c.MissionMode==mission)return false;
        c.MissionMode=mission;
        return true;
    }

    private static bool UnsafeNativeDeparture(Steering terminal,Submarine vessel,Context context) =>
        terminal.LevelEndSelected && !terminal.LevelStartSelected &&
        (context.Owner!=terminal || context.MissionMode!=false || context.Suspended) &&
        !context.Missions.CanDepart(vessel);

    private static bool TryReadOrder(Context context,Steering terminal,Submarine vessel,out bool missionMode)
    {
        missionMode=false;
        // The native checkbox can replay the previous mode after a brownout
        // or a pause. Only an accepted operator order may change the saved
        // destination. Correct the selector before checking for departure.
        if(context.Owner==terminal && (context.PowerHold || context.Descent.Confirmed) &&
            context.MissionMode is bool saved && (terminal.LevelStartSelected!=saved || terminal.LevelEndSelected==saved))
        {
            if(!terminal.HasPower || !Selected(terminal))return false;
#if SERVER
            // A paired request may have arrived just before the native event.
            PrototypeNetwork.PairProtectedMode(terminal);
            saved=context.MissionMode ?? saved;
#endif
            if(saved)terminal.SetDestinationLevelStart();
            else terminal.SetDestinationLevelEnd();
            terminal.unsentChanges=true;
            if(!Selected(terminal) || terminal.LevelStartSelected!=saved || terminal.LevelEndSelected==saved)return false;
        }
        // A native level-end event can arrive before, after or without its
        // network request. Recheck before any transfer or route invalidation.
        if(UnsafeNativeDeparture(terminal,vessel,context))
        {
            if(context.Owner==terminal && context.MissionMode==true && !context.Suspended)
            {
                context.Posts.Observe(terminal,true,true);
                terminal.SetDestinationLevelStart();
                if(!MissionSelected(terminal))return false;
            }
            else
            {
                terminal.PosToMaintain=vessel.WorldPosition;
                terminal.SetMaintainPosition();
                terminal.unsentChanges=true;
                return false;
            }
            terminal.unsentChanges=true;
        }
        if(context.Owner!=terminal)TransferNavigation(context,terminal);
        context.Suspended=false;
        // The ownership gate permits only the active pilot bot to reach this
        // point while an emergency stop is still latched.
        context.EmergencyStopped=false;
        missionMode=MissionSelected(terminal);
        if(context.MissionMode!=missionMode)
        {
            context.Return=null;
            context.MissionMode=missionMode;
            context.Output.ClearCommand();
            ResetNavigation(context);
        }
        return true;
    }

    // Both the native path callback and the post-update poll see transient
    // selectors. Neither is an operator request to replace the saved order.
    private static bool CanRefreshSelector(Context c,Steering terminal)=>
        terminal.HasPower && !c.PowerHold && !c.Descent.Confirmed &&
        (!c.EmergencyStopped || c.Owner==terminal && BotAtHelm(terminal));

    private static void PollInactiveOwner(Context c,Steering terminal,Submarine vessel,bool selected)
    {
        // The power flag can arrive a frame before the native selector.
        // The first successful propulsion survey or explicit release ends recovery.
        bool preservePower=terminal.ControlledSub==vessel && !terminal.Item.Removed &&
            (terminal.HasPower ? c.PowerHold && terminal.AutoPilot :
                selected || c.PowerHold || c.Director.Order!=NavigationOrder.None);
        if(c.Return!=null && !selected && terminal.HasPower && !terminal.AutoPilot && !c.Descent.Confirmed)
        {
            c.Return=null;
            ResetNavigation(c);
        }
        if(!c.Suspended || c.PowerHold!=preservePower)
        {
            // Explicit operator holds and transfers also suspend before the
            // GUI selector changes. Only the polling path can infer a loss.
            bool lost=!c.Suspended && !preservePower && c.Director.Drives &&
                terminal.ControlledSub==vessel && !terminal.Item.Removed && terminal.HasPower &&
                terminal.AutoPilot && !terminal.MaintainPos && !terminal.navigateTactically &&
                terminal.AIRamTimer<=0 && !BotAtHelm(terminal) && !HasPendingHold(terminal);
            c.PowerHold=preservePower;
            SuspendControlCore(c,preservePower);
            if(lost)c.Recorder?.Pin(Timing.TotalTime);
        }
    }
}
