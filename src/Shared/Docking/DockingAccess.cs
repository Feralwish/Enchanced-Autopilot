using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot.Prototype;

// Shared by the approach, the normal HUD, Tactical Sonar and automatic docking.
// NonInteractable restricts direct character interaction at a checkpoint, not
// coupling via the ship's navigation terminal.
internal static class DockingAccess
{
    private sealed class Wiring
    {
        internal double CheckedAt = double.NegativeInfinity;
        internal IReadOnlyList<DockingPort> Ports = Array.Empty<DockingPort>();
    }

    private static readonly ConditionalWeakTable<Steering,Wiring> wiring = new();

    internal static IReadOnlyList<DockingPort>? InspectSources(Steering helm) =>
        TacticalBridge.IsTactical(helm) ? helm.DockingSources :
        wiring.TryGetValue(helm,out var state) ? state.Ports : null;

    internal static IReadOnlyList<DockingPort> Sources(Steering helm,bool refresh=false)
    {
        if (TacticalBridge.IsTactical(helm))
        {
            TacticalSonarModes.RefreshDockingSources(helm,force:refresh);
            return helm.DockingSources;
        }
        // Native DockingSources is populated once and includes inactive relays.
        // Mirror the live vanilla HUD traversal without rebuilding it every frame.
        var state=wiring.GetOrCreateValue(helm);
        double now=Timing.TotalTime;
        if(!refresh && now>=state.CheckedAt && now-state.CheckedAt<.25)return state.Ports;
        state.CheckedAt=now;
        if(helm.Item.connections?.TryGetValue("toggle_docking",out var pin)!=true || pin==null)
            return state.Ports=Array.Empty<DockingPort>();
        var ports=helm.Item.GetConnectedComponentsRecursive<DockingPort>(pin,ignoreInactiveRelays:true,allowTraversingBackwards:false);
        // A shared logic input can lead the native traversal back to the carrier's
        // state_out. A port wired only for telemetry cannot receive this command.
        ports.RemoveAll(static port=>!ConnectedInput(port,"toggle") && !ConnectedInput(port,"set_state") &&
            !ConnectedInput(port,"set_active"));
        return state.Ports=ports;
    }

    private static bool ConnectedInput(DockingPort port,string name) =>
        port.Item.connections?.TryGetValue(name,out var pin)==true && pin!=null &&
        (pin.Recipients.Count>0 || pin.CircuitBoxConnections.Count>0);

    internal static bool Free(DockingPort port) => !port.Item.Removed && port.Item.Condition>0 &&
        port.Item.Submarine is {Removed:false} && !port.Docked && !port.IsLocked && port.DockingTarget==null;

    // FindAdjacentPort uses the sender's tolerance and axis. Dock itself
    // resolves direction against the actual peer, unlike approach planning.
    internal static bool ManualFit(DockingPort own,DockingPort target) =>
        Free(own) && Free(target) && own.IsHorizontal==target.IsHorizontal &&
        own.Item.Submarine!=target.Item.Submarine && !own.Item.Submarine.DockedTo.Contains(target.Item.Submarine);

    internal static bool Compatible(DockingPort own,DockingPort target)
    {
        if(!ManualFit(own,target))return false;
        int direction=own.GetDir();
        return direction!=0 && target.GetDir()==-direction;
    }

    internal static bool Controlled(Steering helm,DockingPort own,DockingPort target,bool refresh=false) =>
        helm.ControlledSub==own.Item.Submarine && Compatible(own,target) && Sources(helm,refresh).Contains(own);

    // DockingPort.ReceiveSignal ignores commands during its own post-coupling
    // cooldown. Keep the pair available for approach planning in the meantime.
    internal static bool AcceptsCommand(DockingPort source) => source.dockingCooldown<=0f;

    // A linked shuttle may report the opposite hatch as its current HUD target
    // for a few frames. Only a reciprocal link is an actual departure.
    internal static DockingPort? LinkedTarget(DockingPort source) =>
        source.Docked && source.DockingTarget is {Docked:true} target &&
        target.DockingTarget==source && !target.Item.Removed && target.Item.Submarine is {Removed:false}
            ? target : null;

    // Count consequences before checking the HUD's preferred pair. Otherwise
    // an unrelated first port can hide a second, valid operation.
    internal static bool MultipleOutputs(IReadOnlyList<DockingPort> ports)
    {
        DockingPort? previous=null;
        for(int i=0;i<ports.Count;i++)
        {
            var port=ports[i];
            if(port==previous || port.Item.Removed || port.Item.Condition<=0 ||
                !port.Docked && port.FindAdjacentPort()==null)continue;
            if(previous!=null)return true;
            previous=port;
        }
        return false;
    }

    // Both berth planning and the operator must be able to address just this
    // port. Never short-circuit an intervening relay or circuit.
    internal static bool DirectToggle(Steering helm,DockingPort source) =>
        helm.UseAutoDocking && helm.ControlledSub is {} vessel && source.Item.Submarine==vessel &&
        helm.Item.connections?.TryGetValue("toggle_docking",out var output)==true &&
        source.Item.connections?.TryGetValue("toggle",out var input)==true &&
        output!=null && input!=null && output.Recipients.Contains(input);

    internal static DockingPort? AddressedTarget(Steering helm,DockingPort source,bool tactical)
    {
        if(helm.ControlledSub is not {} vessel || source.Item.Submarine!=vessel ||
            source.Item.Removed || source.Item.Condition<=0 || !AcceptsCommand(source))return null;
        if(!tactical && !DirectToggle(helm,source))return null;
        var target=source.Docked ? LinkedTarget(source) : source.FindAdjacentPort();
        if(target==null || !source.Docked && (!ManualFit(source,target) || target.Item.Submarine.IsAboveLevel))return null;
#if CLIENT
        // The native HUD selects the station pair on the client only. The server
        // rechecks the live connection, actor, target and mission restrictions.
        if(!tactical && !source.Docked && target.Item.Submarine.Info?.IsOutpost==true &&
            (!helm.DockingModeEnabled || helm.ActiveDockingSource!=source || helm.DockingTarget!=target))return null;
#endif
        if(!source.Docked && target.Item.Submarine.Info?.Type==SubmarineType.Player &&
            !AutopilotScope.CanCouple(vessel,target.Item.Submarine))return null;
        return target;
    }

    // The operator's toggle uses the sending port's FindAdjacentPort (and its
    // tolerance). The automatic approach still requires both tolerances below.
    internal static DockingPort? ManualTarget(Steering helm,DockingPort own) =>
        AcceptsCommand(own) && Free(own) && own.FindAdjacentPort() is {} target && ManualFit(own,target) &&
        helm.ControlledSub==own.Item.Submarine && Sources(helm).Contains(own) &&
        GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)!=true ? target : null;

    internal static bool Ready(Steering helm,DockingPort own,DockingPort target,bool refresh=false)
    {
        var offset=target.Item.WorldPosition-own.Item.WorldPosition;
        var tolerance=Vector2.Min(own.DistanceTolerance,target.DistanceTolerance);
        return AcceptsCommand(own) && Math.Abs(offset.X)<=tolerance.X && Math.Abs(offset.Y)<=tolerance.Y &&
            Controlled(helm,own,target,refresh) && own.FindAdjacentPort()==target &&
            GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)!=true;
    }

    // Global routing only needs an approach landmark. The actual pair is
    // selected nearby using current wiring, occupancy and hull orientation.
    internal static Vector2 Destination(Level level)
    {
        var goal=level.EndExitPosition;
        if(level.EndOutpost is not {} station)return goal;
        DockingPort? best=null;
        float distance=float.PositiveInfinity;
        foreach(var port in DockingPort.List)
        {
            if(port.Item.Submarine!=station || !Free(port))continue;
            float d=Vector2.DistanceSquared(port.Item.WorldPosition,goal);
            if(best==null || (port.MainDockingPort!=best.MainDockingPort ? port.MainDockingPort : d<distance))
            {best=port;distance=d;}
        }
        return best?.Item.WorldPosition ?? goal;
    }
}
