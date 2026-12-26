using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

#if CLIENT
// A Tactical page refreshes its text more slowly than the compass. Bind the
// destination to the same snapshot as the name, then animate only the vessel.
internal readonly record struct TacticalReadout(ConsoleSnapshot Console,int Mode,Vector2? Destination)
{
    internal static TacticalReadout Read(Steering helm)
    {
        var console=PrototypeRuntime.GetConsole(helm);
        if(console.Stale)return new(console,0,null);
        return new(console,TacticalNetwork.Mode(helm),TacticalNetwork.TryGetDestination(helm,out var point)?point:null);
    }
}
#endif

// This is the common entry point for Steering.UpdateAutoPilot and the
// Tactical writer. It runs once per helm update, independently of the UI.
internal static class HelmCycle
{
#if CLIENT
    // A selected native checkbox need not raise a change event. Send explicit
    // intent before changing it, including hold and a repeated selection.
    internal static bool RequestNativeMode(Steering helm,int mode)
    {
        if (!Mod.Active || helm is TacticalHelm || !helm.HasPower || helm.DisableControls || mode is < 0 or > 3)
            return false;
        return PrototypeRuntime.IsAuthority
            ? PrototypeRuntime.RequestNavigationMode(helm,mode)
            : PrototypeNetwork.RequestNativeMode(helm,mode);
    }
#endif

    internal static void Poll(Steering helm)
    {
        if (!Mod.Active) return;
        NetworkChannels.Retry();
        try
        {
            PrototypeRuntime.CheckControlTrialOwner(helm);
            PrototypeRuntime.PollControl(helm);
        }
        catch (Exception error) { PrototypeDiagnostics.Error("helm-poll", error); }
        // A failure rendering or updating a helm must not suppress the
        // independent settings query for the entire time it stays selected.
        try { OperatorNetwork.Poll(helm); }
        catch (Exception error) { PrototypeDiagnostics.Error("operator-poll", error); }
        finally { QuietOutput.Update(helm); }
    }

    // Both native and Tactical helms advance the trial before considering
    // navigation. A manual trial owns the controls even in position hold.
    internal static bool TryDrive(Steering helm, float deltaTime)
    {
        if (!Mod.Active) return false;
        try
        {
            if (PrototypeRuntime.DriveControlTrial(helm)) return true;
            if (PrototypeRuntime.SuspendUnboundReturn(helm)) return true;
            if (!PrototypeRuntime.BeginDrive(helm)) return false;
            PrototypeRuntime.Update(helm, deltaTime);
        }
        catch (Exception error)
        {
            PrototypeRuntime.FailSafe(helm, error);
        }
        return true;
    }
}

// The adapter only converts commands and transfers control between the
// virtual helm and the external terminal. Navigation stays in PrototypeRuntime.
internal static partial class TacticalBridge
{
    // Both navigation and trial snapshots are published by PollControl after
    // the Tactical writer, so this is the exact signal used for this frame.
    internal static Vector2 LastWire(Steering s) => s is TacticalHelm helm ? helm.Wire : Vector2.Zero;

    private static Vector2 CommandWire(TacticalHelm helm)
    {
        var command=helm.TargetVelocity;
        var idle=200*helm.NeutralBallastLevel-100;
        if(!float.IsFinite(command.X) || !float.IsFinite(command.Y) || !float.IsFinite(idle))
            throw new ArithmeticException("Invalid Tactical helm command");
        return new(helm.ControlledSub?.FlippedX==true ? -command.X : command.X,
            MathHelper.Lerp(idle,-100*Math.Sign(command.Y),Math.Abs(command.Y)/100));
    }

    internal static bool ApplyAcceptedPlan(Steering helm,bool direct)=>ApplyMode(helm,direct?1:2,operatorRequest:false);
    internal static bool SetMode(Steering s,int mode) => ApplyMode(s,mode,operatorRequest:true);

    private static bool ApplyMode(Steering s, int mode, bool operatorRequest)
    {
        if (s is not TacticalHelm helm || !PrototypeRuntime.IsAuthority || mode is < 0 or > 3) return false;
        if (!AutopilotScope.Allows(helm) || helm.ControlledSub == null) return false;
        if (mode == 3 && (!operatorRequest || AutopilotScope.Carrier(helm) == null)) return false;
        // Even a repeated mode or hold on an idle secondary station is an
        // explicit hand-off. A repeated crew objective must not claim control.
        if (operatorRequest && !PrototypeRuntime.RequestNavigationMode(helm,mode)) return false;
        if (mode == 0)
        {
            bool hold = operatorRequest || LocalMode(s) != 0 || helm.Owned || PrototypeRuntime.RunningControlTrial(helm);
            Release(helm);
            if (hold) helm.NativeDestination(1); // hand back at the current position
            return true;
        }
        PrototypeRuntime.StopControlTrial(helm);
        // Mode 3 owns the same native selector, but its objective stays in the runtime.
        if (mode is 1 or 3) helm.SetDestinationLevelEnd();
        else helm.SetDestinationLevelStart();
        helm.Owned = true;
        return true;
    }

    private static void Release(TacticalHelm helm)
    {
        PrototypeRuntime.StopControlTrial(helm);
        helm.Owned = false;
        helm.AutoPilot = false;
        NativeHelm.Stop(helm);
        helm.Wire = new Vector2(0, 200 * helm.NeutralBallastLevel - 100);
    }

    private static void AbortAdapter(TacticalHelm helm,Exception error)
    {
        helm.Owned=false;
        float level=float.IsFinite(helm.NeutralBallastLevel)?Math.Clamp(helm.NeutralBallastLevel,0,1):.5f;
        helm.Wire=new Vector2(0,200*level-100);
        PrototypeRuntime.FailSafe(helm,error);
    }

    private static bool DriveTactical(TacticalHelm helm, float dt)
    {
        try { return WriteTactical(helm,dt); }
        catch(Exception error)
        {
            // The writer may already have sent one channel. Never call it twice.
            AbortAdapter(helm,error);
            return true;
        }
    }

    private static bool WriteTactical(TacticalHelm helm,float dt)
    {
        if (PrototypeRuntime.IsAuthority)
        {
            bool hadTrial=PrototypeRuntime.RunningControlTrial(helm);
            if (!HelmCycle.TryDrive(helm,dt))
            {
                // End of a manual check, including cancellation. Establish a new
                // hold at the final position, never resume an old Tactical order.
                if (helm.Owned || hadTrial || helm.AutoPilot && helm.MaintainPos)
                {
                    Release(helm);
                    helm.NativeDestination(1);
                }
                return false;
            }
            helm.Owned = true;
            helm.Wire = CommandWire(helm);
        }
        else
        {
            if (!TacticalNetwork.TryGetWire(helm,out var wire)) return false;
            helm.Wire = wire;
        }
        // Consuming the cycle prevents the native writer from taking over.
        if(PrototypeRuntime.Standby(helm))return true;
        helm.SendWire(helm.Wire.X,helm.Wire.Y);
        return true;
    }

    private static void Refresh(TacticalHelm helm)
    {
        var current = vessel!(helm.Item);
        bool changed = !ReferenceEquals(helm.controlledSub,current);
        double now = Timing.TotalTime;
        if (!changed && helm.RefreshAt-now is >0 and <=.5) return;
        // A remote terminal can switch vessels within both refresh intervals.
        // Never let the first command use another boat's trim or docking ports.
        bool forcePorts = changed || !double.IsFinite(helm.RefreshAt) || helm.RefreshAt-now>.5;
        if (changed)
        {
            helm.DockingSources.Clear();
            helm.controlledSub = current;
        }
        // A failed external call must not mark the new binding as refreshed.
        helm.RefreshAt = double.NegativeInfinity;
        helm.NeutralBallastLevel = helm.ReadNeutral();
        TacticalSonarModes.RefreshDockingSources(helm,force:forcePorts);
        helm.RefreshAt = now + .5;
    }

    private static void PollTactical(TacticalHelm helm)
    {
        // The native controller returns before Drive when power is lost.
        // Still check the operator and terminate an interrupted trial.
        if (!helm.HasPower)
        {
            Refresh(helm);
            if (PrototypeRuntime.IsAuthority) helm.Wire = new Vector2(0,200 * helm.NeutralBallastLevel - 100);
        }
        HelmCycle.Poll(helm);
    }
}
