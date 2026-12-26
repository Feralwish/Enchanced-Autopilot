using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

// Keep the game button for a single ordinary command. Only a genuinely
// ambiguous output or a Tactical departure needs a pair-specific request.
internal static class PortSelection
{
    private static GUIMessageBox? dialog;

    internal static int Count(Steering helm,bool tactical,out TerminalDocking single,List<TerminalDocking>? choices=null)
    {
        single=default;
        if(helm.DisableControls || !AutopilotScope.Allows(helm) ||
            !(tactical?TacticalBridge.Powered(helm.Item):helm.HasPower) ||
            GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)==true)return 0;
        int count=0;
        foreach(var source in DockingAccess.Sources(helm,refresh:choices!=null))
        {
            if(DockingAccess.AddressedTarget(helm,source,tactical) is not {} target)continue;
            single=new(source,target,source.Docked);
            choices?.Add(single);
            count++;
        }
        return count;
    }

    internal static void Open(Steering helm,Func<bool> active,Func<Item,bool,Action,bool>? guard=null)
    {
        if(dialog!=null && GUIMessageBox.MessageBoxes.Contains(dialog))return;
        var choices=new List<TerminalDocking>();
        if(Count(helm,guard!=null,out _,choices)==0)return;
        Show(0);
        void Show(int index)
        {
            if(!active())return;
            var action=choices[index];
            var label=TerminalText.Get(action.Undocking?"Depart":"Dock");
            string info=$"#{action.Source.Item.ID}  →  {action.Target.Item.Submarine.Info?.Name}  #{action.Target.Item.ID}";
            var buttons=new List<LocalizedString>{label};
            if(choices.Count>1)buttons.Add($"›  {index+1}/{choices.Count}");
            buttons.Add(TextManager.Get("Cancel"));
            var box=new GUIMessageBox(TerminalText.Get("Ports"),info,buttons.ToArray(),
                relativeSize:new Vector2(.42f,.22f),minSize:new Point(GUI.IntScale(470),GUI.IntScale(160))){DrawOnTop=true};
            dialog=box;
            box.Buttons[0].OnClicked=(_,_)=>
            {
                box.Close();
                if(active())Invoke(helm,action,active,guard);
                return true;
            };
            if(choices.Count>1)box.Buttons[1].OnClicked=(_,_)=>{box.Close();Show((index+1)%choices.Count);return true;};
            box.Buttons[^1].OnClicked=box.Close;
        }
    }

    internal static void Invoke(Steering helm,TerminalDocking action,Func<bool> active,Func<Item,bool,Action,bool>? guard)
    {
        if(Character.Controlled is not {} actor)return;
        void Send()
        {
            if(!active() || helm.DisableControls || Character.Controlled!=actor ||
                !OperatorNetwork.IsCurrentOperator(helm,actor) || !AutopilotScope.Recheck(helm) ||
                !DockingAccess.Sources(helm,true).Contains(action.Source) || action.Source.Docked!=action.Undocking ||
                DockingAccess.AddressedTarget(helm,action.Source,guard!=null)!=action.Target)return;
            int pair=(action.Source.Item.ID<<16)|action.Target.Item.ID;
            bool accepted=GameMain.Client!=null ? PrototypeNetwork.RequestPort(helm,pair,action.Undocking) :
                PrototypeRuntime.ApplyPortCommand(helm,pair,action.Undocking,actor);
            if(!accepted)new GUIMessageBox("",TerminalText.Get(PrototypeNetwork.PortFrameReady(helm)?"DockNotConfirmed":"Status.Synchronizing"));
        }
        if(guard!=null)
        {
            if(guard(helm.Item,action.Undocking,Send))Send();
            return;
        }
        var station=action.Target.Item.Submarine;
        if(station.Info?.IsOutpost==true && GameMain.GameSession?.Campaign is {} campaign)
        {
            if(action.Undocking && Level.IsLoadedOutpost){ConfirmDeparture(helm,campaign,Send);return;}
            if(!action.Undocking && !Level.IsLoadedOutpost &&
                (Level.Loaded?.StartOutpost==station || Level.Loaded?.EndOutpost==station) &&
                helm.Item.Submarine is {IsRespawnShuttle:false} origin &&
                (actor.Submarine==origin || origin.DockedTo.Contains(actor.Submarine)))
            {
                var left=CampaignMode.GetSubsToLeaveBehind(origin);
                if(left.Count>0)
                {
                    var title=TextManager.GetWithVariable("enterlocation","[locationname]",station.Info.Name);
                    var box=new GUIMessageBox(title,TextManager.Get(left.Count==1?"LeaveSubBehind":"LeaveSubsBehind"),
                        new LocalizedString[]{TextManager.Get("yes"),TextManager.Get("no")});
                    box.Buttons[0].OnClicked=(_,_)=>
                    {
                        box.Close();
                        if(GameMain.GameSession?.Campaign==campaign && !Level.IsLoadedOutpost && helm.Item.Submarine==origin)
                            Send();
                        return true;
                    };
                    box.Buttons[1].OnClicked=box.Close;
                    return;
                }
            }
        }
        Send();
    }

    private static void ConfirmDeparture(Steering helm,CampaignMode campaign,Action send)
    {
        void Prompt()
        {
            if(helm.ControlledSub!=Submarine.MainSub){send();return;}
            var box=new GUIMessageBox("",TextManager.Get("campaignundockprompt"),
                new LocalizedString[]{TextManager.Get("campaignundockprompt.leavelocation"),TextManager.Get("campaignundockprompt.undock")});
            box.Buttons[0].Enabled=GameMain.GameSession?.DisallowLeavingLocation!=true;
            box.Buttons[0].OnClicked=(_,_)=>
            {
                box.Close();
                if(GameMain.GameSession?.Campaign!=campaign || GameMain.GameSession.DisallowLeavingLocation)return false;
                campaign.ShowCampaignUI=true;
                campaign.CampaignUI?.SelectTab(CampaignMode.InteractionType.Map);
                return true;
            };
            box.Buttons[1].OnClicked=(_,_)=>{box.Close();send();return true;};
        }
        var left=CampaignMode.GetSubsToLeaveBehind(helm.ControlledSub);
        if(left.Count==0){Prompt();return;}
        var title=TextManager.GetWithVariable("exitlocation","[locationname]",Level.Loaded?.StartLocation?.DisplayName??TextManager.Get("unknown"));
        if(left.Contains(Submarine.MainSub)){new GUIMessageBox(title,TextManager.Get("leavesubbehind.cantleavemainsub"));return;}
        var warning=new GUIMessageBox(title,TextManager.Get(left.Count==1?"LeaveSubBehind":"LeaveSubsBehind"),
            new LocalizedString[]{TextManager.Get("yes"),TextManager.Get("no")});
        warning.Buttons[0].OnClicked=(_,_)=>{warning.Close();Prompt();return true;};
        warning.Buttons[1].OnClicked=warning.Close;
    }
}
