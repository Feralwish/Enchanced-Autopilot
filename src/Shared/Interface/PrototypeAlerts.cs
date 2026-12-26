using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
namespace EnhancedAutopilot.Prototype;
internal static partial class TerminalPresentation
{
    private static bool OperatorPresent(Submarine vessel)
    {
        foreach(var actor in Character.CharacterList)
        {
            if(actor.Removed || actor.IsDead || actor.IsIncapacitated || actor.IsBot)continue;
#if SERVER
            if(GameMain.Server==null || !GameMain.Server.ConnectedClients.Any(client=>client.Character==actor))continue;
#else
            if(actor!=Character.Controlled)continue;
#endif
            if(AtControls(actor,actor.SelectedItem,vessel) || AtControls(actor,actor.SelectedSecondaryItem,vessel))return true;
        }
        return false;
    }
    private static bool AtControls(Character actor,Item? item,Submarine vessel)
    {
        if(item is not {Removed:false,Condition:>0} || TacticalBridge.Resolve(item) is not {HasPower:true} helm ||
            helm.ControlledSub!=vessel || !AutopilotScope.Allows(helm) || !OperatorNetwork.IsCurrentOperator(helm,actor))return false;
#if CLIENT
        // Same gate as TerminalLifecycle.UpdateInteractionGate, including secondary selection.
        return !helm.DisableControls && !item.ActiveHUDs.Any(component =>
            component is Repairable or ConnectionPanel && component.GuiFrame?.Visible==true);
#else
        // Dedicated servers have no ActiveHUDs. Reconstruct the native panel
        // conditions for this character. A different engineer must not mute the pilot.
        foreach(var component in item.Components)
        {
            if(component is ConnectionPanel panel && panel.user==actor && panel.CanBeSelected &&
                panel.HasRequiredItems(actor,false))return false;
            if(component is Repairable repair && actor.SelectedItem==item && !item.IsHidden && repair.CanBeSelected &&
                (repair.IsBelowRepairThreshold || repair.CurrentFixer==actor && item.Condition<item.MaxCondition ||
                 actor.IsTraitor && item.ConditionPercentage>repair.MinSabotageCondition || repair.IsTinkerable(actor)) &&
                repair.HasRequiredItems(actor,false))return false;
        }
        return true;
#endif
    }
    internal static ConsoleSnapshot WithOperatorAlert(Steering terminal,Context? context,ConsoleSnapshot snapshot,bool allowDockCall=true)
    {
        if(context==null || context.Owner!=terminal || terminal.ControlledSub is not {} vessel)return snapshot;
        bool humanConfirmation=snapshot.IsEmergencyResume || Mod.Settings.Options.Resumption==RouteResumption.Confirmation ||
            !context.Missions.CanAutomaticallyConfirm;
        byte kind=snapshot.IceToken>0?(byte)2:snapshot.CanContinue && humanConfirmation && snapshot.DepartureSeconds<0?(byte)1:(byte)0;
        // Separate from mission IDs and 65536 + a ushort docking port ID.
        int request=kind switch
        {
            2=>snapshot.IceToken,
            1 when snapshot.IsEmergencyResume=>131072,
            1 when context.Missions.AtBeacon=>131073,
            1=>snapshot.Missions.FirstOrDefault(m=>m.Selected)?.Id+1 ?? 0,
            _=>0
        };
        if (kind==0 && allowDockCall && context.Docking.DockReady && Mod.Settings.Options.Docking!=DockingMode.Immediate &&
            context.Docking.Alignment is { Valid:true } alignment && !alignment.Own.Docked && !alignment.Target.Docked &&
            alignment.Own.FindAdjacentPort()==alignment.Target && GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)!=true)
        {
            // Use the existing confirmation sound and wire format. Mission IDs fit in a byte.
            kind=1;
            request=65536+alignment.Target.Item.ID;
        }
        bool enabled=PrototypeRuntime.Selected(terminal) && terminal.HasPower && Mod.Settings.Options.AudioEnabled && Mod.Settings.Options.AudioVolume>0;
        context.OperatorCall.Update(request,kind,Timing.TotalTime,enabled,enabled && kind!=0 && OperatorPresent(vessel));
        return snapshot with{AlertSequence=context.OperatorCall.Sequence,AlertKind=context.OperatorCall.Kind,AlertVolume=Mod.Settings.Options.AudioVolume};
    }
}
