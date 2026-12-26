using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;
using System.Text.RegularExpressions;

namespace EnhancedAutopilot;

public static partial class PrototypeGui
{
    private sealed partial class Terminal
    {
        private static readonly object SettingValue=new();
        private void BuildMenu(OperatorView? view, bool showDelay,ControlAnalysisReport analysis,bool immersiveCalibration)
        {
            if (!menu.Visible) return;
            var options=view?.Options;
            var menuOptions=menuView?.Options;
            bool rejected=optionMessage=="ModSettings.ChangeFailed";
            int? Delay(OperatorOptions? values)=>screen==TerminalScreen.Docking?values?.DockingDelay:values?.DepartureDelay;
            string? previousDraft=TerminalScreens.Draft(delayInput?.Text,Delay(menuOptions),Delay(options),rejected);
            string? previousVolume=TerminalScreens.Draft(volumeInput?.Text,menuOptions?.AudioVolume,options?.AudioVolume,rejected);
            menuView=view;
            delayInput?.Deselect(); delayInput = null; delayChoice=null;
            volumeInput?.Deselect(); volumeInput = null;
            ClearRows(menu);
            void Row(string text, Action? action=null, bool enabled=true, string? tooltip=null)
            {
                var row=new TerminalRow(menu,TextHeight(text,menu.Content.Rect.Width));
                if(action==null)
                {
                    var label=Label(row.RectTransform,0,0,1,1,text);
                    label.TextAlignment=Alignment.Left;
                    label.TextScale=terminalScale;
                    return;
                }
                var button=Link(row.RectTransform,0,0,1,1,text,action);
                button.Enabled=enabled;
                if(tooltip!=null && Mod.Settings.InterfaceHints)row.ToolTip=button.ToolTip=tooltip;
            }
            void Gap()=>_=new TerminalRow(menu,ChromePadding);
            void Setting(SettingRow item)
            {
                if(item.Group is {} group)
                {
                    if(group!="GroupControl")Gap();
                    Group(group);
                }
                void Select()
                {
                    if(item.Page is {} target){Navigate(target);return;}
                    if(item.Label=="Audio" && options!=null)Choose(OptionKey.AudioEnabled,options.AudioEnabled?0:1);
                    if(item.Label=="Tips")
                    {
                        if(!Mod.SetInterfaceHints(!Mod.Settings.InterfaceHints))optionMessage="ModSettings.ChangeFailed";
                        menuSignature="";
                    }
                }
                var text="["+TerminalText.Get(item.Label)+"]";
                var tip=item.Block==null?null:TerminalText.Get(item.Block);
                bool enabled=item.Block==null && (item.Label!="Audio" || optionMessage!="Pending");
                if(item.Value==null){Row(text,Select,enabled:enabled,tooltip:tip);return;}
                var row=new TerminalRow(menu,InfoRowHeight);
                var button=Link(row.RectTransform,0,0,1,1,text,Select);
                button.Enabled=enabled;
                if(tip!=null && Mod.Settings.InterfaceHints)row.ToolTip=button.ToolTip=tip;
                var value=Label(button.RectTransform,0,0,1,1,TerminalText.Get(item.Value));
                value.UserData=SettingValue;
                int width=Math.Max(1,menu.Content.Rect.Width);
                int column=width/2,gap=GUI.IntScale(8);
                int left=Math.Max(1,column-gap),right=width-column;
                value.TextScale=terminalScale;
                value.TextAlignment=Alignment.Left;
                int height=Math.Max(TextHeight(text,left),TextHeight(value.Text.SanitizedValue,right));
                row.RectTransform.MinSize=new Point(0,height);
                row.RectTransform.MaxSize=new Point(int.MaxValue,height);
                row.RectTransform.Resize(new Point(width,height));
                ResizeIfChanged(button.RectTransform,row.Rect.Size);
                PlaceControl(button.TextBlock,0,0,left,height);
                // Follow the button width when the native list releases its scrollbar gutter.
                PlaceControl(value,0,0,right,height);
                value.RectTransform.RelativeOffset=new Vector2(.5f,0);
            }
            void ModeChoice(int mode, string key)
            {
                var row=new TerminalRow(menu,InfoRowHeight);
                var button = Link(row.RectTransform, 0, 0, 1, 1, TerminalText.Get(key), () => SelectMode(mode));
                button.Selected = CurrentMode() == mode;
                bool attached=mode==3 && helm.ControlledSub?.DockedTo.Any()==true;
                button.Enabled = !helm.DisableControls && !attached && connectionNotice==null && (directTicket==null || mode==0);
                if(attached && Mod.Settings.InterfaceHints)button.ToolTip=TerminalText.Get("Status.Carrier.UndockFirst");
                int markerWidth = (int)Math.Ceiling(Math.Max(TerminalText.Font.MeasureString("[x]").X,
                    TerminalText.Font.MeasureString("[ ]").X) * terminalScale);
                int gap = GUI.IntScale(8);
                var marker = Label(button.RectTransform, 0, 0, 1, 1, button.Selected ? "[x]" : "[ ]");
                marker.Wrap = false;
                marker.RectTransform.Resize(new Point(markerWidth, row.Rect.Height));
                var label = button.TextBlock;
                label.RectTransform.SetPosition(Anchor.TopLeft, Pivot.TopLeft);
                label.RectTransform.AbsoluteOffset = new Point(markerWidth + gap, 0);
                label.RectTransform.Resize(new Point(Math.Max(1, menu.Content.Rect.Width - markerWidth - gap), row.Rect.Height));
                label.TextScale = terminalScale;
                int h=TextHeight(label.Text.SanitizedValue,menu.Content.Rect.Width-markerWidth-gap);
                row.RectTransform.MinSize = row.RectTransform.MaxSize = new Point(menu.Content.Rect.Width, h);
                ResizeIfChanged(row.RectTransform, new Point(menu.Content.Rect.Width, h));
                ResizeIfChanged(marker.RectTransform, new Point(markerWidth, h));
            }
            void Option(OptionKey key, int value, bool selected, string caption, bool enabled = true, int? inlineDelay=null)
            {
                // The Chinese fallback font is proportional: never use spaces inside [ ] to align captions.
                int indent = Math.Max(GUI.IntScale(8), menu.Content.Rect.Width / 40);
                int indicatorWidth = (int)Math.Ceiling(Math.Max(TerminalText.Font.MeasureString("[x]").X,
                    TerminalText.Font.MeasureString("[ ]").X) * terminalScale);
                int gap = Math.Max(GUI.IntScale(6), (int)Math.Ceiling(TerminalText.Font.MeasureString("  ").X * terminalScale));
                var row=new TerminalRow(menu,InfoRowHeight);
                var button=Link(row.RectTransform,0,0,1,1,"["+TerminalText.Get(caption)+"]",()=>Choose(key,value));
                button.Enabled=enabled && options!=null && optionMessage!="Pending";
                var indicator=Label(button.RectTransform,0,0,1,1,selected?"[x]":"[ ]");
                indicator.RectTransform.AbsoluteOffset=new Point(indent,0);
                indicator.Wrap=false;
                int captionX=indent+indicatorWidth+gap;
                var label=button.TextBlock;
                label.RectTransform.SetPosition(Anchor.TopLeft,Pivot.TopLeft);
                int width=Math.Max(1,menu.Content.Rect.Width);
                int inputX=width,inputWidth=0;
                if(inlineDelay is int seconds)
                {
                    int textWidth=(int)Math.Ceiling(TerminalText.Font.MeasureString(button.Text.Value).X*terminalScale)+GUI.IntScale(8);
                    inputWidth=(int)Math.Ceiling(TerminalText.Font.MeasureString("[99]").X*terminalScale)+GUI.IntScale(4);
                    inputX=Math.Max(captionX,Math.Min(captionX+textWidth,width-inputWidth));
                    delayInput=new GUITextBox(new RectTransform(new Point(inputWidth,InfoRowHeight),row.RectTransform),
                        previousDraft??"["+seconds+"]",font:TerminalText.Font,style:null,createPenIcon:false){MaxTextLength=6};
                    foreach(var part in delayInput.GetAllChildren().Prepend(delayInput))MakeTransparent(part);
                    delayInput.Padding=Vector4.Zero;
                    delayInput.PlaySoundOnSelect=false;
                    delayChoice=button;
                }
                int labelWidth=Math.Max(1,inputX-captionX);
                // The native text block can retain a pre-scale line break when
                // the list first reserves space for the scrollbar.
                if(inlineDelay!=null)
                    label.Wrap=TerminalText.Font.MeasureString(label.Text.SanitizedValue).X*terminalScale>labelWidth-1;
                int h=TextHeight(label.Text.SanitizedValue,labelWidth);
                row.RectTransform.MinSize=new Point(0,h);row.RectTransform.MaxSize=new Point(int.MaxValue,h);
                row.RectTransform.Resize(new Point(width,h));
                ResizeIfChanged(button.RectTransform,row.Rect.Size);
                PlaceControl(label,captionX,0,labelWidth,h);
                PlaceControl(indicator,indent,0,indicatorWidth,h);
                if(inlineDelay!=null && delayInput!=null)PlaceControl(delayInput,inputX,0,inputWidth,InfoRowHeight);
            }
            string heading=screen switch {TerminalScreen.Missions=>"MissionRegister",TerminalScreen.Journal=>"BoardJournalTitle",_=>screen.ToString()};
            Row("> " + TerminalText.Get(heading));
            Gap();
            switch (screen)
            {
                case TerminalScreen.ControlMode:
                    ModeChoice(0, "PositionHold"); ModeChoice(1, PassageDisplay.Direct); ModeChoice(2, "FollowMission");
                    if(lastPlan!=null)ModeChoice(4,"VisitStop");
                    if (AutopilotScope.Carrier(helm) != null) ModeChoice(3, "ReturnToCarrier");
                    break;
                case TerminalScreen.System:
                case TerminalScreen.Navigation:
                case TerminalScreen.Operations:
                case TerminalScreen.InterfaceSettings:
                    TerminalScreens.Settings(screen,view,immersiveCalibration,PrototypeRuntime.ControlAnalysisAvailable,
                        lastPlan!=null,false,Mod.Settings.InterfaceHints,PassageDisplay.Finish,Setting);
                    if(screen!=TerminalScreen.InterfaceSettings || options==null)break;
                    var volumeRow = new TerminalRow(menu,InfoRowHeight);
                    var volumePrompt = Label(volumeRow.RectTransform, 0, 0, 1, 1, "> " + TerminalText.Get("AudioVolume") + ": [");
                    volumePrompt.TextScale = terminalScale;
                    int volumeX = (int)Math.Ceiling(TerminalText.Font.MeasureString(volumePrompt.Text.SanitizedValue).X * terminalScale);
                    int volumeWidth = (int)Math.Ceiling(TerminalText.Font.MeasureString("100").X * terminalScale) + GUI.IntScale(2);
                    volumeInput = new GUITextBox(new RectTransform(new Point(volumeWidth, InfoRowHeight), volumeRow.RectTransform)
                        { AbsoluteOffset = new Point(volumeX, 0) }, previousVolume ?? (options?.AudioVolume ?? 100).ToString(),
                        font: TerminalText.Font, style: null, createPenIcon: false) { MaxTextLength = 24 };
                    foreach (var part in volumeInput.GetAllChildren().Prepend(volumeInput)) MakeTransparent(part);
                    volumeInput.Padding = Vector4.Zero;
                    volumeInput.PlaySoundOnSelect=false;
                    var volumeTail = Label(volumeRow.RectTransform, 0, 0, 1, 1, "]");
                    volumeTail.RectTransform.AbsoluteOffset = new Point(volumeX + volumeWidth, 0);
                    break;
                case TerminalScreen.ControlAnalysis:
                case TerminalScreen.ControlAnalysisDetails:
                    AnalysisPanel.Rows(analysis,screen==TerminalScreen.ControlAnalysisDetails,text=>Row("> "+text));
                    break;
                case TerminalScreen.IceProtocols:
                    bool iceEditable = options != null && options.Profile != FlightProfile.Silent;
                    Option(OptionKey.IceProtocol, (int)IceProtocol.AvoidObstacles, options?.IceProtocol == IceProtocol.AvoidObstacles, "IceAvoidObstacles", iceEditable);
                    Option(OptionKey.IceProtocol, (int)IceProtocol.ClearRoute, options?.IceProtocol == IceProtocol.ClearRoute, "IceClearRoute", iceEditable);
                    Option(OptionKey.IceProtocol, (int)IceProtocol.ProactiveClearance, options?.IceProtocol == IceProtocol.ProactiveClearance, "IceProactiveClearance", iceEditable);
                    if (options?.Profile == FlightProfile.Silent) Row("> " + TerminalText.Get("IceProtocolsUnavailable"));
                    break;
                case TerminalScreen.EmergencyNavigation:
                    if(view==null)break;
                    if(TerminalScreens.DescentBlockReason(view) is {} blocked)
                    {
                        Row("> "+TerminalText.Get(blocked));
                        break;
                    }
                    bool firstGroup=true;
                    TerminalScreens.DescentSettings(view.Options,key=>
                    {
                        if(!firstGroup)Gap();
                        Group(key);
                        firstGroup=false;
                    },
                        (key,value,selected,caption)=>Option(key,value,selected,caption));
                    Row("> "+TerminalText.Format("DescentResumeHint",TerminalText.Get("Continue")));
                    break;
                case TerminalScreen.SpeedMode:
                    Option(OptionKey.Profile, (int)FlightProfile.Silent, options?.Profile == FlightProfile.Silent, "Silent");
                    Option(OptionKey.Profile, (int)FlightProfile.Cruise, options?.Profile == FlightProfile.Cruise, "Cruise");
                    Option(OptionKey.Profile, (int)FlightProfile.Full, options?.Profile == FlightProfile.Full, "Full");
                    break;
                case TerminalScreen.SilentWarning:
                    Row("> " + TerminalText.Get("SilentBody"));
                    break;
                case TerminalScreen.Order:
                    Option(OptionKey.Order, (int)MissionOrder.Nearest, options?.Order == MissionOrder.Nearest, "Nearest");
                    Option(OptionKey.Order, (int)MissionOrder.Manual, options?.Order == MissionOrder.Manual, "Manual"); break;
                case TerminalScreen.Docking:
                case TerminalScreen.Resumption:
                    bool docking=screen==TerminalScreen.Docking;
                    if(docking)
                    {
                        Group("DockingMode");
                        Option(OptionKey.Docking,(int)DockingMode.Manual,options?.Docking==DockingMode.Manual,"DockManual");
                        Option(OptionKey.Docking,(int)DockingMode.Delayed,options?.Docking==DockingMode.Delayed,"DockDelayed",inlineDelay:showDelay?options?.DockingDelay:null);
                        Option(OptionKey.Docking,(int)DockingMode.Immediate,options?.Docking==DockingMode.Immediate,"DockImmediate");
                        Gap();
                        Group("MissionDocking");
                        if(view?.SupportsMissionDocking==true)
                        {
                            Option(OptionKey.MissionDocking,(int)MissionDockingMode.WhenPossible,
                                options?.MissionDocking==MissionDockingMode.WhenPossible,"DockWhenPossible");
                            Option(OptionKey.MissionDocking,(int)MissionDockingMode.ApproachOnly,
                                options?.MissionDocking==MissionDockingMode.ApproachOnly,"ApproachOnly");
                        }
                        else Row("> "+TerminalText.Get("Unavailable"));
                    }
                    else
                    {
                        Option(OptionKey.Resumption, (int)RouteResumption.Confirmation, options?.Resumption == RouteResumption.Confirmation, "Confirmation");
                        Option(OptionKey.Resumption, (int)RouteResumption.Automatic, options?.Resumption == RouteResumption.Automatic, "Automatic");
                    }
                    if (showDelay && !docking)
                    {
                        var row=new TerminalRow(menu,InfoRowHeight);
                        var prompt = Label(row.RectTransform, 0, 0, 1, 1, "> " + TerminalText.Get(docking?"DockDelay":"Delay") + ": [");
                        prompt.TextScale = terminalScale;
                        int x = (int)Math.Ceiling(TerminalText.Font.MeasureString(prompt.Text.SanitizedValue).X * terminalScale);
                        int inputWidth = (int)Math.Ceiling(TerminalText.Font.MeasureString("99").X * terminalScale) + GUI.IntScale(2);
                        delayInput = new GUITextBox(new RectTransform(new Point(inputWidth, InfoRowHeight), row.RectTransform) { AbsoluteOffset = new Point(x, 0) }, previousDraft ?? ((docking?options?.DockingDelay:options?.DepartureDelay) ?? 10).ToString(), font: TerminalText.Font, style: null, createPenIcon: false) { MaxTextLength = 24 };
                        foreach (var part in delayInput.GetAllChildren().Prepend(delayInput)) MakeTransparent(part);
                        delayInput.Padding = Vector4.Zero;
                        delayInput.PlaySoundOnSelect=false;
                        var tail = Label(row.RectTransform, 0, 0, 1, 1, "]");
                        tail.RectTransform.AbsoluteOffset = new Point(x + inputWidth, 0);
                    }
                    break;
                case TerminalScreen.Journal:
                case TerminalScreen.JournalVoyage:
                    BuildJournal();
                    break;
                case TerminalScreen.Discovery:
                    Option(OptionKey.Discovery,0,options?.Discovery==DiscoveryPolicy.Ask,"DiscoveryAsk");
                    Option(OptionKey.Discovery,1,options?.Discovery==DiscoveryPolicy.Add,"DiscoveryAdd");
                    Option(OptionKey.Discovery,2,options?.Discovery==DiscoveryPolicy.Ignore,"DiscoveryIgnore");break;
                case TerminalScreen.Finish:
                    Option(OptionKey.Finish,0,options?.Finish==RouteFinish.Destination,PassageDisplay.Finish);
                    Option(OptionKey.Finish,1,options?.Finish==RouteFinish.Hold,"PositionHold");break;
                case TerminalScreen.Failure:
                    Option(OptionKey.Failure, (int)MissionFailure.Wait, options?.Failure == MissionFailure.Wait, "Wait");
                    Option(OptionKey.Failure, (int)MissionFailure.Skip, options?.Failure == MissionFailure.Skip, "Skip"); break;
                case TerminalScreen.Approach:
                    Option(OptionKey.Approach, (int)TargetApproach.Minimum, options?.Approach == TargetApproach.Minimum, "Minimum");
                    Option(OptionKey.Approach, (int)TargetApproach.KeepDistance, options?.Approach == TargetApproach.KeepDistance, "KeepDistance");
                    break;
                case TerminalScreen.MissionIce:
                    if (view==null) break;
                    if (TerminalScreens.MissionIceBlockReason(view) is {} reason)
                    {
                        Row("> " + TerminalText.Get(reason));
                        break;
                    }
                    Option(OptionKey.MissionIce, (int)MissionIceMode.ClearPath,
                        options?.MissionIce == MissionIceMode.ClearPath, "MissionIceClear");
                    Option(OptionKey.MissionIce, (int)MissionIceMode.ApproachOnly,
                        options?.MissionIce == MissionIceMode.ApproachOnly, "MissionIceApproach");
                    break;
            }
            string? notice=screen==TerminalScreen.ControlMode?connectionNotice:settingsNotice;
            if (notice!=null && screen is not (TerminalScreen.ControlAnalysis or TerminalScreen.ControlAnalysisDetails or TerminalScreen.Journal or TerminalScreen.JournalVoyage)) Row("> " + TerminalText.Get(notice));
            if (optionMessage.Length > 0 && screen is not (TerminalScreen.ControlAnalysis or TerminalScreen.ControlAnalysisDetails
                    or TerminalScreen.Journal or TerminalScreen.JournalVoyage)) Row("> " + TerminalText.Get(optionMessage));
        }
        // Reuse the measured, scrolling body: no second overlay or texture-margin changes.
        private string PlanningText(ConsoleSnapshot current)
        {
            string Key(string value,string fallback) => TerminalCatalog.Default.Has(value) ? value : fallback;
            char spinner = "\\|/—"[(int)(Timing.TotalTime / .15 % 4)];
            float cell = Math.Max(1, TerminalText.Font.MeasureString("#").X * terminalScale);
            int cells = Math.Clamp((int)(statusViewport.Content.Rect.Width / cell) - 9, 4, 24);
            int filled = cells * Math.Clamp(current.PlanningProgress, 0, 100) / 100;
            string bar = "[" + new string('#', filled) + new string('-', cells - filled) + "]";
            return "> " + TerminalText.Get("RoutePlanning") + " " + spinner
                + "\n> " + TerminalText.Get(Key(current.PlanningStage,"RouteSearch"))
                + "\n> " + bar
                + (current.PlanningNotice.Length == 0 ? "" : "\n> " + TerminalText.Get(Key(current.PlanningNotice,"RouteValidate")));
        }
        private void WriteColor() => colorMessage=Mod.SetConsoleColors(colorInputs[0].Text,colorInputs[1].Text,colorInputs[2].Text)
            ?"ColorSaved":"ColorInvalid";
        private void LabelMissions(ConsoleMission[]? list = null,bool stale = false)
        {
            // A prolonged outage can enter here without an intervening stale draw.
            // Recreate the editor rows when its view returns, even if IDs match.
            stopSignature="";
            displayedStops=null;
            distances.Clear();columnColors.Clear();
            draft.WithoutView();
            ClearRows(missions);
            void Info(string key,int gap=0)
            {
                int h=InfoRowHeight+gap;
                var row=new TerminalRow(missions,h);
                Label(row.RectTransform,0,0,1,1,"> "+TerminalText.Get(key)).TextAlignment=Alignment.TopLeft;
            }
            Info("MissionRegister",ChromePadding);
            if(stale)Info(connectionNotice??"Status.Connection.Unstable");
            else if(Timing.TotalTime<missionRequestRejectedUntil)Info("MissionSelectionRejected");
            uint shownCatalogue=PrototypeRuntime.MissionCatalogueRevision();
            if (list == null || list.Length == 0) { if(!stale)Info("NoMissions"); return; }
            foreach (var mission in list)
            {
                int id = mission.Id;
                var native = PrototypeRuntime.IsAuthority?GameMain.GameSession?.Missions.ElementAtOrDefault(id):null;
                string name = TerminalText.Upper(native?.Name.Value ?? mission.Name);
                string hazard = MissionHazard(native);
                string text = name + (hazard.Length == 0 ? "" : " | " + TerminalText.Get("HazardClass") + " " + hazard)
                    + " | " + TerminalText.State(mission.State);
                // Give the parent a height before creating its text: the native text constructor
                // converts a zero-height child into an absolute-size transform.
                var rowFrame=new TerminalRow(missions,InfoRowHeight);
                // The entire row, including the marker, shares one native hitbox. Selection is
                // supplied by the authoritative snapshot, never toggled optimistically on click.
                var link = Link(rowFrame.RectTransform, 0, 0, 1, 1, text, () =>
                {
                    // Show the actual continuation action. Never confirm from the registry.
                    if(mission.Selected && mission.State=="Ожидание подтверждения" ||
                       shownCatalogue==PrototypeRuntime.MissionCatalogueRevision() &&
                       PrototypeNetwork.TryRequestDisplayedMission(helm,list,id))
                        Navigate(TerminalScreen.Home);
                    else missionRequestRejectedUntil=Timing.TotalTime+3;
                });
                link.ToolTip = text;
                link.Selected = mission.Selected;
                link.Enabled = !stale && mission.State is not ("Подтверждено" or "Проваленное задание пропущено");
                int indicatorWidth = (int)Math.Ceiling(Math.Max(TerminalText.Font.MeasureString("[x]").X,
                    TerminalText.Font.MeasureString("[ ]").X) * terminalScale);
                int gap = Math.Max(GUI.IntScale(6), (int)Math.Ceiling(TerminalText.Font.MeasureString("  ").X * terminalScale));
                var indicator = Label(link.RectTransform, 0, 0, 1, 1, mission.Selected ? "[x]" : "[ ]");
                indicator.Wrap = false;
                indicator.RectTransform.Resize(new Point(indicatorWidth, rowFrame.Rect.Height));
                var label = link.TextBlock;
                label.RectTransform.SetPosition(Anchor.TopLeft, Pivot.TopLeft);
                label.RectTransform.RelativeOffset = Vector2.Zero;
                label.RectTransform.AbsoluteOffset = new Point(indicatorWidth + gap, 0);
                label.RectTransform.Resize(new Point(Math.Max(1, missions.Content.Rect.Width - indicatorWidth - gap), rowFrame.Rect.Height));
                label.Wrap = true;
                label.TextScale = terminalScale;
                // Let the actual wrapped text determine row height; never compress long mission names.
                int height=TextHeight(text,missions.Content.Rect.Width-indicatorWidth-gap);
                rowFrame.RectTransform.MinSize = new Point(0, height);
                rowFrame.RectTransform.MaxSize = new Point(int.MaxValue, height);
                rowFrame.RectTransform.Resize(new Point(missions.Content.Rect.Width, height));
                ResizeIfChanged(link.RectTransform, rowFrame.Rect.Size);
                ResizeIfChanged(indicator.RectTransform, new Point(indicatorWidth, height));
                ResizeIfChanged(label.RectTransform, new Point(Math.Max(1, rowFrame.Rect.Width - indicatorWidth - gap), height));
            }
        }
        private static string MissionHazard(Mission? mission)
        {
            if (mission?.Difficulty is not int difficulty || difficulty <= 0) return "";
            var result = new System.Text.StringBuilder();
            foreach (var (number, numeral) in new[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") })
                while (difficulty >= number) { result.Append(numeral); difficulty -= number; }
            return result.ToString();
        }
    }
}

// Both terminal skins render the same localized report. The menu caption and
// the status hint always use the action shown for this particular report.
internal sealed partial class AnalysisPanel
{
    internal static void Rows(ControlAnalysisReport analysis,bool details,Action<string> row)
    {
        string A(string key)=>TerminalText.Get("Analysis"+key);
        void Line(string key,string value)=>row(A(key)+": "+value);
        bool testing=analysis.State==ControlAnalysisState.Testing;
        bool known=analysis.State is not (ControlAnalysisState.None or ControlAnalysisState.Stale);
        string step=A(analysis.Step switch{0=>"Advance",1=>"Brake",2=>"Ascend",_=>"Descend"});
        if(analysis.Reason=="AnalysisSync")row(A("Sync"));
        else
        {
            Line("State",A(analysis.State switch
            {
                ControlAnalysisState.None or ControlAnalysisState.Unsafe=>"NotRun",
                ControlAnalysisState.Stale=>"RecheckNeeded",
                ControlAnalysisState.Testing=>"InProgress",
                ControlAnalysisState.Interrupted=>"Interrupted",
                _=>"Done"
            }));
            string detail=!string.IsNullOrEmpty(analysis.Detail) && TerminalCatalog.Default.Has(analysis.Detail)
                ? TerminalText.Get(analysis.Detail) : "";
            if(analysis.State==ControlAnalysisState.Interrupted && detail.Length==0)detail=A("Cancelled");
            bool compatible=analysis.State is ControlAnalysisState.Calibrated or ControlAnalysisState.Verified;
            bool incompatible=analysis.State is ControlAnalysisState.Incompatible or ControlAnalysisState.Failed;
            if(!details)
            {
                if(analysis.AnalysisNotRequired)
                    Line("Compatibility",TerminalText.Get("CompatibilityYes")+" ("+A("NotRequired")+")");
                else if(compatible)
                    Line("Compatibility",TerminalText.Get("CompatibilityYes")+" ("+
                        A(analysis.Detail=="AnalysisControlReserve"?"ReserveActive":
                            analysis.State==ControlAnalysisState.Calibrated?"CalibrationApplied":"Confirmed")+")");
                else if(analysis.State==ControlAnalysisState.None)
                    Line("Compatibility",A("CompatibilityAbsent")+" ("+A("Required")+")");
                else if(incompatible)
                    Line("Compatibility",TerminalText.Get("CompatibilityNo")+" ("+A("SeeDetails")+")");
            }
            if(!details && known)
            {
                Line("Drive",A(analysis.Drive?"Found":"NotFound"));
                Line("Ballast",A(analysis.Ballast?"Found":"NotFound"));
                if(analysis.State is ControlAnalysisState.Unsafe or ControlAnalysisState.Interrupted)
                    Line("Reason",detail.Length>0?detail:A("NoResponse"));
                else if(analysis.State==ControlAnalysisState.Calibrated && detail.Length>0 && analysis.Detail!="AnalysisCalibrationSaved")
                    row(detail);
            }
            if(details)
            {
                string reason=testing || string.IsNullOrEmpty(analysis.Reason)?"":TerminalText.State(analysis.Reason);
                if(reason.Length>0)row(reason);
                if(detail.Length>0 && detail!=reason)row(detail);
                if(compatible && detail.Length==0)
                    row(A(analysis.State==ControlAnalysisState.Calibrated?"CalibrationApplied":"Confirmed"));
                if(incompatible && reason.Length==0 && detail.Length==0)
                    row(A("NoResponse"));
                if(!compatible && !string.IsNullOrEmpty(analysis.WiringIssues))
                    foreach(string issue in analysis.WiringIssues.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                    {
                        // Reachability through a converter is known before any
                        // measurements. It is not a diagnosis of a failed trial.
                        if(analysis.State==ControlAnalysisState.Failed &&
                            issue.StartsWith("Unverified control path via ",StringComparison.Ordinal))continue;
                        row(WiringIssue(issue));
                    }
                else if(!compatible && detail.Length==0 && !string.IsNullOrEmpty(analysis.Detail))
                    row(WiringIssue(analysis.Detail));
            }
            if(testing)
            {
                Line("Response",step);
                if(!details && analysis.Detail is ("AnalysisExtendedResponseCheck" or "AnalysisStoppingBetweenPhases"))
                    row(TerminalText.Get(analysis.Detail));
            }
        }
    }

    // Keep the existing server text protocol. Resolve item and connector
    // captions in the reader's language, including on older servers.
    private static string WiringIssue(string issue)
    {
        static Item? Lookup(string id) =>
            ushort.TryParse(id,out ushort number) ? Entity.FindEntityByID(number) as Item : null;
        static string Device(string id,string fallback="")
        {
            string name=Lookup(id)?.Name ?? fallback;
            return name.Length==0 ? "#"+id : TerminalText.Upper(name)+" #"+id;
        }
        static string Pin(string id,string name)
        {
            if(Lookup(id)?.connections?.TryGetValue(name,out var pin)==true &&
               pin.DisplayName?.Value is {Length:>0} label)return TerminalText.Upper(label);
            return TerminalText.Upper(name);
        }
        Match m;
        if((m=Regex.Match(issue,@"^Unverified control path via (\d+):(.+?) to (\d+)/(.+)$")).Success)
            return TerminalText.Format("AnalysisPath",Device(m.Groups[1].Value,m.Groups[2].Value),
                Device(m.Groups[3].Value),Pin(m.Groups[3].Value,m.Groups[4].Value));
        if((m=Regex.Match(issue,@"^Relay (\d+) closed/broken at (.+)$")).Success)
            return TerminalText.Format("AnalysisRelay",m.Groups[1].Value,Pin(m.Groups[1].Value,m.Groups[2].Value));
        if((m=Regex.Match(issue,@"^WiFi (\d+) channel=(-?\d+): no eligible receiver$")).Success)
            return TerminalText.Format("AnalysisRadio",m.Groups[1].Value,m.Groups[2].Value);
        if((m=Regex.Match(issue,@"^Circuit Box #(\d+)/(.+): input not wired$")).Success)
            return TerminalText.Format("AnalysisBoxInput",m.Groups[1].Value,Pin(m.Groups[1].Value,m.Groups[2].Value));
        if((m=Regex.Match(issue,@"^Multiple active signal sources at (\d+)/(.+)$")).Success ||
           (m=Regex.Match(issue,@"^Circuit Box #(\d+)/(.+): multiple (?:active )?drivers$")).Success)
            return TerminalText.Format("AnalysisConflict",Device(m.Groups[1].Value),Pin(m.Groups[1].Value,m.Groups[2].Value));
        if((m=Regex.Match(issue,@"^Unsupported endpoint (\d+):([^/]+)/(.+)$")).Success)
            return TerminalText.Format("AnalysisEndpoint",Device(m.Groups[1].Value,m.Groups[2].Value),
                Pin(m.Groups[1].Value,m.Groups[3].Value));
        if(issue is "Control wiring node/depth limit" or "Control wiring relay depth limit")
            return TerminalText.Get("Control.AnalysisLimit");
        return issue;
    }
}
