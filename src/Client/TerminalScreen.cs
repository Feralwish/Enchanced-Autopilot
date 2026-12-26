#if CLIENT
using Barotrauma;
using Barotrauma.Items.Components;
#endif

namespace EnhancedAutopilot.Prototype;

#if CLIENT
// ConsoleMission records are immutable. A network refresh may replace every row
// with an equal record, so identity alone cannot tell us whether to redraw.
internal readonly record struct MissionRegisterState(int FontRevision,int Width,float Scale,uint Catalogue,
    bool Stale,bool Rejected,ConsoleMission[] Rows,string? Notice=null)
{
    internal bool Matches(in MissionRegisterState previous) =>
        previous.Rows!=null && FontRevision==previous.FontRevision && Width==previous.Width &&
        Scale==previous.Scale && Catalogue==previous.Catalogue && Stale==previous.Stale && Rejected==previous.Rejected && Notice==previous.Notice &&
        (ReferenceEquals(Rows,previous.Rows) || Rows.AsSpan().SequenceEqual(previous.Rows));
}

// The stock HUD stops refreshing its active pair during a brownout and its
// caption can lag behind a dock or an undock. Keep the actual pair on the button.
internal readonly record struct TerminalDocking(DockingPort Source,DockingPort Target,bool Undocking)
{
    internal static bool Visible(bool folded,TerminalScreen screen,bool consoleReady) =>
        consoleReady && !folded && screen==TerminalScreen.Home;

    internal static TerminalDocking? ForDisplay(Steering helm,bool folded,TerminalScreen screen,bool consoleReady) =>
        InspectDisplay(helm,folded,screen,consoleReady,out _,out _);

    internal static TerminalDocking? InspectDisplay(Steering helm,bool folded,TerminalScreen screen,bool consoleReady,out string reason,out bool undocking)
    {
        reason="";undocking=false;
        return Visible(folded,screen,consoleReady) ? InspectAction(helm,false,out reason,out undocking) : null;
    }

    internal static TerminalDocking? Read(Steering helm,bool refresh=false) => Inspect(helm,refresh,out _);

    // Decide the action and explanation together. Neither the tooltip nor the
    // click handler can invent a second port selection from the cached HUD.
    internal static TerminalDocking? Inspect(Steering helm,bool refresh,out string reason) =>
        InspectAction(helm,refresh,out reason,out _);

    private static TerminalDocking? InspectAction(Steering helm,bool refresh,out string reason,out bool undocking)
    {
        undocking=false;
        reason="DockUnavailable";
        if (helm.DisableControls || !helm.UseAutoDocking || helm.ControlledSub is not {} vessel ||
            !(refresh ? AutopilotScope.Recheck(helm) : AutopilotScope.Allows(helm))) return null;
        if(GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)==true)
        { reason="DockMissionLock";return null; }

        if (!helm.HasPower) {reason="AnalysisTrialNoPower";return null;}
        TerminalDocking? action=null;
        var sources=DockingAccess.Sources(helm,refresh);
        if(sources.Count>1 && DockingAccess.MultipleOutputs(sources)){reason="DockAmbiguous";return null;}
        reason="DockNoPort";
        for (int i=0;i<sources.Count;i++)
        {
            var source=sources[i];
            if (source.Item.Removed || source.Item.Condition<=0) continue;
            // A native toggle is broadcast. Never use another ship's output or
            // toggle two ports when a single command was shown to the operator.
            if (source.Item.Submarine!=vessel) {reason="DockWrongVessel";return null;}
            reason="DockOutOfRange";
            if (source.Docked)
            {
                if(action.HasValue) {reason="DockAmbiguous";return null;}
                if (DockingAccess.LinkedTarget(source) is not {} other)
                {reason="DockNotConfirmed";return null;}
                action=new(source,other,true);
                continue;
            }
            if (source.FindAdjacentPort() is not {} target) continue;
            if (action.HasValue) {reason="DockAmbiguous";return null;}
            if (!DockingAccess.ManualFit(source,target) || target.Item.Submarine.IsAboveLevel) return null;
            if (helm.DockingModeEnabled)
            {
                if ((helm.ActiveDockingSource!=source || helm.DockingTarget!=target) &&
                    (helm.DockingTarget!=null || !AutopilotScope.CanCouple(vessel,target.Item.Submarine)))
                {reason="DockNotConfirmed";return null;}
            }
            else if (!AutopilotScope.CanCouple(vessel,target.Item.Submarine))
            {
                // In particular, never bypass the outpost selection/prompt.
                reason="DockNotConfirmed";
                return null;
            }
            action=new(source,target,false);
        }
        if(action is not {} command)return null;
        // The caption follows the real port link even during native cooldown.
        undocking=command.Undocking;
        if(!DockingAccess.AcceptsCommand(command.Source)){reason="DockCooldown";return null;}
        reason="";
        return command;
    }

    internal bool StillValid(Steering helm) => Read(helm,refresh:true)==this;
}
#endif

// Keep the stock HUD usable if a skin, font or the initial layout fails.
// One instance per failed console prevents a retry loop in both HUD hooks.
internal sealed class TerminalRegistration
{
    private double failedAt=double.NegativeInfinity;
    internal bool CanTry(double now)=>now<failedAt || now-failedAt>=5;
    internal void Failed(double now)=>failedAt=now;

    internal void Attach<T>(double now,Func<T> create,Action<T> activate,Action detach) where T:class,IDisposable
    {
        if(!CanTry(now))return;
        T? panel=null;
        try
        {
            panel=create();
            activate(panel);
            failedAt=double.NegativeInfinity;
        }
        catch
        {
            Failed(now);
            try { panel?.Dispose(); }
            finally { detach(); }
            throw;
        }
    }
}

// Screen identity is independent of translated captions. Leaving a warning never commits a profile.
internal enum TerminalScreen { Home, System, Color, InterfaceSettings, Navigation, SilentWarning, Operations, Order, Resumption, Failure, Approach, Missions, ControlMode, Docking, IceProtocols, ControlAnalysis, SpeedMode, Journal, JournalVoyage, ControlAnalysisDetails, MissionIce, EmergencyNavigation, Discovery, Finish }
internal readonly record struct SettingRow(string Label,TerminalScreen? Page,string? Value=null,string? Block=null,string? Group=null);
internal static class TerminalScreens
{
    // Both skins render the same hierarchy. Values and reasons are localization
    // keys computed from the server snapshot; opening a page never sends an edit.
    internal static void Settings(TerminalScreen page,OperatorView? view,bool immersive,bool analysisAvailable,
        bool hasPlan,bool tactical,bool hints,string finish,Action<SettingRow> add)
    {
        var o=view?.Options;
        string? missing=o==null?"Unavailable":null;
        switch(page)
        {
            case TerminalScreen.System:
                add(new("Navigation",TerminalScreen.Navigation,Group:"GroupControl"));
                add(new("Operations",TerminalScreen.Operations));
                add(new("Docking",TerminalScreen.Docking));
                add(new("EmergencyNavigation",TerminalScreen.EmergencyNavigation,Block:DescentBlockReason(view)));
                if(immersive)add(new("AnalysisMenu",TerminalScreen.ControlAnalysis,
                    Block:analysisAvailable?null:"AnalysisUnderRevision"));
                add(new("InterfaceSettings",TerminalScreen.InterfaceSettings,Group:"GroupOther"));
                break;
            case TerminalScreen.Navigation:
                add(new("SpeedMode",TerminalScreen.SpeedMode,o?.Profile switch
                    { FlightProfile.Silent=>"Silent",FlightProfile.Cruise=>"Cruise",FlightProfile.Full=>"Full",_=>null },missing));
                add(new("Approach",TerminalScreen.Approach,o==null?null:o.Approach==TargetApproach.Minimum?"Minimum":"KeepDistance",missing));
                add(new("IceProtocols",TerminalScreen.IceProtocols,o?.IceProtocol switch
                    { IceProtocol.AvoidObstacles=>"IceAvoidObstacles",IceProtocol.ClearRoute=>"IceClearRoute",
                      IceProtocol.ProactiveClearance=>"IceProactiveClearance",_=>null },
                    o?.Profile==FlightProfile.Silent?"IceProtocolsUnavailable":missing));
                add(new("MissionIce",TerminalScreen.MissionIce,view?.SupportsMissionIce!=true?null:
                    o!.MissionIce==MissionIceMode.ClearPath?"MissionIceClear":"MissionIceApproach",MissionIceBlockReason(view)));
                break;
            case TerminalScreen.Operations:
                add(new("Order",TerminalScreen.Order,o==null?null:o.Order==MissionOrder.Nearest?"Nearest":"Manual",missing));
                bool itinerary=hasPlan && view?.SupportsItinerary==true;
                add(new("Discovery",TerminalScreen.Discovery,!itinerary?null:o!.Discovery switch
                    { DiscoveryPolicy.Ask=>"DiscoveryAsk",DiscoveryPolicy.Add=>"DiscoveryAdd",_=>"DiscoveryIgnore" },itinerary?null:"Unavailable"));
                add(new("Resumption",TerminalScreen.Resumption,o==null?null:o.Resumption==RouteResumption.Confirmation?"Confirmation":"Automatic",missing));
                add(new("Finish",TerminalScreen.Finish,!itinerary?null:o!.Finish==RouteFinish.Hold?"PositionHold":finish,itinerary?null:"Unavailable"));
                break;
            case TerminalScreen.InterfaceSettings:
                add(new("Color",TerminalScreen.Color,Block:tactical?"TacticalColorUnsupported":null));
                add(new("Audio",null,o==null?null:o.AudioEnabled?"AudioOn":"AudioOff",missing));
                add(new("Tips",null,hints?"AudioOn":"AudioOff"));
                break;
        }
    }

    internal static string? DescentBlockReason(OperatorView? view) => view switch
    {
        null => "Unavailable",
        { SupportsDescentSettings:false } => "DescentUnsupported",
        _ => null
    };

    // Both terminals show the same selections, including during silent running.
    internal static void DescentSettings(OperatorOptions options,Action<string> heading,Action<OptionKey,int,bool,string> choice)
    {
        heading("DescentResponse");
        choice(OptionKey.DescentResponse,(int)DescentResponse.Early,options.DescentResponse==DescentResponse.Early,"DescentEarly");
        choice(OptionKey.DescentResponse,(int)DescentResponse.OnLoss,options.DescentResponse==DescentResponse.OnLoss,"DescentOnLoss");
        heading("LandingPolicy");
        choice(OptionKey.LandingPolicy,(int)LandingPolicy.Adaptive,options.LandingPolicy==LandingPolicy.Adaptive,"LandingAdaptive");
        choice(OptionKey.LandingPolicy,(int)LandingPolicy.LevelOnly,options.LandingPolicy==LandingPolicy.LevelOnly,"LandingLevelOnly");
        choice(OptionKey.LandingPolicy,(int)LandingPolicy.Brake,options.LandingPolicy==LandingPolicy.Brake,"LandingBrake");
    }

    internal static string? MissionIceBlockReason(OperatorView? view) => view switch
    {
        null => "Unavailable",
        { SupportsMissionIce: false } => "MissionIceUnsupported",
        { Options.Profile: FlightProfile.Silent } => "MissionIceSilent",
        _ => null
    };

    // Both terminals compute actions from what the player saw. In particular a
    // relative +/- click must not overwrite an update received since that draw.
    internal static string? ChangeBlockReason(OperatorView? displayed,OperatorView? current,OptionRequestStatus status,OptionKey? key=null)
    {
        if(status==OptionRequestStatus.Pending)return "Pending";
        if(key is OptionKey.DescentResponse or OptionKey.LandingPolicy && DescentBlockReason(current) is {} block)return block;
        return displayed==null || displayed!=current ? "ModSettings.ChangeFailed" : null;
    }

    // Keep an edit across layout refreshes only while the server's value is
    // unchanged. A new revision may have replaced just this field.
    internal static string? Draft(string? text,int? previous,int? current,bool rejected)
    {
        if(rejected || text==null || !current.HasValue || previous!=current)return null;
        return text.Trim().Trim('[',']')==current.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)?null:text;
    }

    internal static TerminalScreen Parent(TerminalScreen screen) => screen switch
    {
        TerminalScreen.Color => TerminalScreen.InterfaceSettings,
        TerminalScreen.InterfaceSettings or TerminalScreen.EmergencyNavigation or TerminalScreen.Navigation or
            TerminalScreen.Operations or TerminalScreen.Docking or TerminalScreen.ControlAnalysis => TerminalScreen.System,
        TerminalScreen.SpeedMode or TerminalScreen.IceProtocols or TerminalScreen.Approach or TerminalScreen.MissionIce => TerminalScreen.Navigation,
        TerminalScreen.SilentWarning => TerminalScreen.SpeedMode,
        TerminalScreen.JournalVoyage => TerminalScreen.Journal,
        TerminalScreen.ControlAnalysisDetails => TerminalScreen.ControlAnalysis,
        TerminalScreen.Order or TerminalScreen.Resumption or TerminalScreen.Discovery or TerminalScreen.Finish or TerminalScreen.Failure => TerminalScreen.Operations,
        _ => TerminalScreen.Home
    };
}
