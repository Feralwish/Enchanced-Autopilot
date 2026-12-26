using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace EnhancedAutopilot;

// Extends the native terminal: original switches, signals, sonar and docking handlers remain in place.
public static partial class PrototypeGui
{
    private static readonly Dictionary<Steering, Terminal> Panels = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Steering,TerminalRegistration> Registrations=new();
    private static Texture2D? windowControls;
    private static Item? openingItem;
    private static Steering? openingHelm;
    private static double openingSettlesAt;
    private static void ClearOpening(){openingItem=null;openingHelm=null;}
    internal static void ContinueRoute(Steering helm,PrototypeNetwork.ContinueButton button,Action? onExit=null)
    {
        bool direct=onExit!=null;
        if(button.View is not {Stale:false,Passage:{Departure.Token:>0} plan})
        {
            if(!direct)PrototypeNetwork.TryRequestDisplayedContinue(helm,button);
            return;
        }
        string warning=TerminalText.Format("LeaveCrewWarning",plan.Departure.Count);
        if(direct)warning=TerminalText.Get(PassageDisplay.Direct)+"\n\n"+warning;
        var names=plan.AbsentIds.Select(id=>Entity.FindEntityByID(id)).OfType<Character>()
            .Select(person=>new string(person.Name.Where(ch=>!char.IsControl(ch) && ch!='‖').Take(32).ToArray()))
            .Where(name=>name.Length>0).ToArray();
        if(names.Length>0)warning+="\n\n"+string.Join(", ",names)+(names.Length<plan.Departure.Count?"…":"");
        var dialog=new GUIMessageBox(TerminalText.Get("LeaveCrew"),warning,
            new LocalizedString[]{TerminalText.Get("Cancel"),TerminalText.Get("LeaveCrew")},
            relativeSize:new Vector2(.42f,.28f),minSize:new Point(GUI.IntScale(430),GUI.IntScale(205)))
            {DrawOnTop=true};
        dialog.Buttons[0].OnClicked=(_,_)=>{dialog.Close();return true;};
        dialog.Buttons[1].OnClicked=(_,_)=>
        {
            dialog.Close();
            static void Refused()=>new GUIMessageBox("",TerminalText.Get("CrewChanged"));
            if(!PrototypeNetwork.ConfirmCrewDeparture(helm,button,direct,Refused))Refused();
            else onExit?.Invoke();
            return true;
        };
    }
    // Linked monitors also call Steering.UpdateHUD. Their user cannot submit
    // a helm command. Restore the entire native HUD, including docking controls.
    private static bool LinkedDisplay(Steering helm)
    {
        if(!TerminalBinding.LinkedDisplay(helm.Item))return false;
        if(Panels.Remove(helm,out var panel))panel.Dispose();
        return true;
    }
    private static bool UseBasu(Steering helm)
    {
        if(Mod.Active && !helm.Item.Removed && !TacticalBridge.IsTactical(helm) && AutopilotScope.Allows(helm))return true;
        if(openingHelm==helm || openingItem==helm.Item)ClearOpening();
        if(Panels.Remove(helm,out var old))old.Dispose();
        return false;
    }
    public static void AfterSelect(ItemComponent __instance, Character character, bool __result)
    {
        if(__instance is not Steering helm || !__result || character!=Character.Controlled || !UseBasu(helm))return;
        if(character.SelectedItem!=helm.Item && character.SelectedSecondaryItem!=helm.Item)
        {
            openingItem=helm.Item;
            openingHelm=helm;
            // Selection can be keyboard driven, or mouse edges may expire while the first HUD is laid out.
            openingSettlesAt=Timing.TotalTime+.20;
        }
    }
    private static bool OpeningMouseStroke()=>PlayerInput.PrimaryMouseButtonHeld() || PlayerInput.SecondaryMouseButtonHeld() ||
        PlayerInput.PrimaryMouseButtonClicked() || PlayerInput.SecondaryMouseButtonClicked();
    public static bool BeforeCloseHUD(Rectangle rect,ref bool __result)
    {
        if(openingItem==null)return true;
        if(openingHelm==null || !UseBasu(openingHelm)){ClearOpening();return true;}
        var character=Character.Controlled;
        if(openingItem.Removed || character==null ||
            character.SelectedItem!=openingItem && character.SelectedSecondaryItem!=openingItem ||
            !OpeningMouseStroke() && Timing.TotalTime>=openingSettlesAt)
        {ClearOpening();return true;}
        // The click that selected the item must not also close its freshly registered HUD.
        // Escape remains immediate; outside clicks resume after the opening stroke/registration interval.
        if(PlayerInput.KeyHit(Keys.Escape) || !openingItem.ActiveHUDs.Any(c=>c.GuiFrame?.Rect==rect))return true;
        __result=false;return false;
    }
    public static void AfterCreate(Steering __instance)
    {
        try
        {
            var registration=Registrations.GetOrCreateValue(__instance);
            if(!registration.CanTry(Timing.TotalTime))return;
            foreach (var removed in Panels.Keys.Where(s => s.Item.Removed || !AutopilotScope.Allows(s)).ToArray()) { Panels[removed].Dispose(); Panels.Remove(removed); }
            if(!UseBasu(__instance) || LinkedDisplay(__instance))return;
            if (Panels.Remove(__instance, out var old)) old.Dispose();
            RectTransform? root=null;
            registration.Attach(Timing.TotalTime,
                ()=>new Terminal(__instance,root=Area(__instance.GuiFrame.RectTransform,0,.72f,.66f,.28f)),
                panel=>{panel.Activate();Panels.Add(__instance,panel);},
                ()=>{if(root?.Parent!=null)root.Parent=null;});
            Registrations.Remove(__instance);
        }
        catch (Exception e)
        {
            PrototypeDiagnostics.Faults.Record(DateTime.UtcNow,"terminal-create",e);
            Registrations.GetOrCreateValue(__instance).Failed(Timing.TotalTime);
            Mod.Log("Terminal console creation: " + e.Message);
        }
    }
    public static void AfterUpdateHUD(Steering __instance)
    {
        try
        {
            if(!UseBasu(__instance) || LinkedDisplay(__instance))return;
            if (!Panels.TryGetValue(__instance, out var panel)) { AfterCreate(__instance); Panels.TryGetValue(__instance, out panel); }
            panel?.Update();
            panel?.Register();
        }
        catch (Exception e)
        {
            PrototypeDiagnostics.Faults.Record(DateTime.UtcNow,"terminal-update",e);
            Registrations.GetOrCreateValue(__instance).Failed(Timing.TotalTime);
            if(Panels.Remove(__instance,out var failed))failed.Dispose();
            Mod.Log("Terminal console update: " + e.Message);
        }
    }
    public static void AfterUpdate(Steering __instance)
    {
        if(!UseBasu(__instance))return;
        if(openingItem!=null && (openingItem.Removed || !OpeningMouseStroke() && Timing.TotalTime>=openingSettlesAt))ClearOpening();
        if(Character.Controlled?.SelectedItem==__instance.Item || Character.Controlled?.SelectedSecondaryItem==__instance.Item)
            AfterUpdateHUD(__instance);
    }
    public static void Restore()
    {
        ClearOpening();
        Registrations.Clear();
        foreach (var panel in Panels.Values) panel.Dispose();
        Panels.Clear();
        windowControls?.Dispose();
        windowControls=null;
    }
    private sealed partial class Terminal : IDisposable
    {
        private readonly Steering helm;
        private TerminalBinding binding;
        private readonly GUIComponent nativeHelmFrame;
        private readonly bool nativeHelmFrameFocusable;
        private readonly GUIFrame frame;
        private readonly GUIDragHandle windowHandle;
        private readonly GUIButton foldButton;
        private readonly GUITextBlock foldedTitle;
        private bool folded;
        private readonly GUITextBlock status,maneuverLine,extraStatus;
        private readonly GUIListBox statusViewport, settings;
        private GUITextBlock[]? panelText;
        private readonly GUIFrame homeContent, topRule, bottomRule;
        private readonly GUIListBox missions;
        private readonly GUIButton resume;
        private long resumeBlinkStarted;
        private long dockBlinkStarted;
        private bool dockAnnounced;
        private readonly GUIButton iceFire;
        private readonly GUICustomComponent bootDisplay;
        private bool powerMasked;
        private double bootStarted = double.NaN;
        private readonly Dictionary<GUIComponent,(bool Enabled,bool AutoDraw)> powerMask = new();
        private readonly Dictionary<ItemComponent, bool> nativeOverlap = new();
        private Sonar? overlapSonar;
        private readonly GUITextBox[] colorInputs;
        private readonly GUIFrame[] colorRows;
        private readonly GUITextBlock[] colorLabels;
        private readonly GUITextBlock colorResult, title, colorHeading;
        private readonly GUIFrame interior;
        private readonly GUIButton config, register, write, back, home, journal, analysisRepeat, analysisDetails;
        private readonly AnalysisPanel analysisPanel=new();
        private ControlAnalysisReport displayedAnalysis;
        private readonly GUIListBox menu;
        private GUITextBox? delayInput;
        private GUITextBox? volumeInput;
        private readonly GUITextBlock departureTimer;
        private readonly GUIButton modeLink;
        private TerminalScreen screen;
        private int? pendingDelay;
        private OperatorView? menuView;
        private (OptionKey Key, int Value)? pendingOption;
        private string optionMessage = "", menuSignature = "";
        private string? connectionNotice,settingsNotice;
        private double modeRejectedUntil;
        private PrototypeNetwork.PassageTicket? directTicket;
        private readonly GUIButton dockingAction;
        private TerminalDocking? displayedDock;
        private bool selectPort;
        private readonly List<(GUIComponent Component, bool Visible)> dockingChildren = new();
        private readonly (Color Normal,Color Hover,Color Pressed,Color Selected) dockingColors;
        private readonly bool statusVisible,dockingFocusable;
        private float terminalScale = 1;
        private string colorMessage = "";
        private readonly List<GUIButton> links = new();
        private readonly List<TransformState> originals = new();
        private readonly LocalizedString startText, endText;
        private readonly RichString? startTip, endTip;
        private readonly LocalizedString? nativeStartTip, nativeEndTip;
        private readonly bool tipVisible;
        private readonly bool startVisible, endVisible;
        private readonly (bool Wrap, bool Horizontal, bool Vertical, float Scale) startFlags, endFlags, holdFlags;
        private MissionRegisterState missionRegister;
        private double missionRequestRejectedUntil;
        private uint displayedCatalogue;
        private PrototypeNetwork.ContinueButton displayedContinue;
        private bool disposed;
        private GUIComponent? sonarControl, sonarView;

        public Terminal(Steering helm,RectTransform root)
        {
            this.helm = helm;
            binding=new(helm);
            nativeHelmFrame = helm.GuiFrame;
            nativeHelmFrameFocusable = nativeHelmFrame.CanBeFocused;
            dockingColors=(helm.dockingContainer.Color,helm.dockingContainer.HoverColor,helm.dockingContainer.PressedColor,helm.dockingContainer.SelectedColor);
            statusVisible=helm.statusContainer.Visible;
            dockingFocusable=helm.dockingContainer.CanBeFocused;
            startText = helm.levelStartTickBox.Text; endText = helm.levelEndTickBox.Text;
            startTip = helm.levelStartTickBox.ToolTip; endTip = helm.levelEndTickBox.ToolTip;
            nativeStartTip = helm.autoPilotLevelStartTip; nativeEndTip = helm.autoPilotLevelEndTip;
            tipVisible = helm.tipContainer.Visible;
            startVisible = helm.levelStartTickBox.Visible; endVisible = helm.levelEndTickBox.Visible;
            startFlags = (helm.levelStartTickBox.TextBlock.Wrap, helm.levelStartTickBox.TextBlock.AutoScaleHorizontal, helm.levelStartTickBox.TextBlock.AutoScaleVertical, helm.levelStartTickBox.TextBlock.TextScale);
            endFlags = (helm.levelEndTickBox.TextBlock.Wrap, helm.levelEndTickBox.TextBlock.AutoScaleHorizontal, helm.levelEndTickBox.TextBlock.AutoScaleVertical, helm.levelEndTickBox.TextBlock.TextScale);
            holdFlags = (helm.maintainPosTickBox.TextBlock.Wrap, helm.maintainPosTickBox.TextBlock.AutoScaleHorizontal, helm.maintainPosTickBox.TextBlock.AutoScaleVertical, helm.maintainPosTickBox.TextBlock.TextScale);
            frame = new GUIFrame(root, style: "ItemUI") { UserData = "EnhancedAutopilot.Console" };
            interior = new GUIFrame(Area(frame.RectTransform, 0, 0, 1, 1), style: null) { Color = Color.Transparent };
            bootDisplay = new GUICustomComponent(new RectTransform(Vector2.One,frame.RectTransform),DrawStartup)
                { Visible=false, CanBeFocused=true };
            title=Label(interior.RectTransform,0,0,1,.12f,"");
            topRule=CreateRule(interior.RectTransform);
            bottomRule=CreateRule(interior.RectTransform);
            config=Link(interior.RectTransform,0,0,.25f,.12f,"",()=>Navigate(TerminalScreen.System));
            statusViewport = new TerminalList(Area(interior.RectTransform,0,0,1,1));
            homeContent=new GUIFrame(new RectTransform(Vector2.One,statusViewport.Content.RectTransform){IsFixedSize=true},style:null){Color=Color.Transparent,CanBeFocused=false};
            status=Label(homeContent.RectTransform,0,0,1,1,"");
            maneuverLine=Label(homeContent.RectTransform,0,0,1,1,"");
            extraStatus=Label(homeContent.RectTransform,0,0,1,1,"");
            modeLink=Link(homeContent.RectTransform,0,0,1,.12f,"",()=>Navigate(TerminalScreen.ControlMode));
            resume = Link(homeContent.RectTransform, 0, .70f, 1, .13f, "", () =>
            {
                if(displayedCatalogue==PrototypeRuntime.MissionCatalogueRevision())
                    ContinueRoute(helm,displayedContinue);
            });
            iceFire = Link(homeContent.RectTransform, 0, .57f, 1, .13f, "", () => { });
            departureTimer = Label(homeContent.RectTransform, 0, .57f, 1, .13f, "");
            dockingAction = Link(interior.RectTransform, 0, 0, .45f, .14f, "", InvokeDockingControl);
            foreach (var child in helm.dockingContainer.Children)
                dockingChildren.Add((child, child.Visible));
            dockingAction.Visible = false;
            register = Link(interior.RectTransform,0,0,.5f,.14f,"",ApplyDraft,right:true);
            back = Link(interior.RectTransform, 0, .86f, .45f, .14f, "", GoBack);
            home = Link(interior.RectTransform, .35f, .86f, .30f, .14f, "", () => Navigate(TerminalScreen.Home), right: true);
            write = Link(interior.RectTransform, .48f, .86f, .52f, .14f, "", ContextAction, right: true);
            journal=Link(interior.RectTransform,0,0,.25f,.12f,"",()=>Navigate(TerminalScreen.Journal),right:true);
            selectStops=Link(interior.RectTransform,0,0,.45f,.12f,"",draft.ToggleAll);
            destinationLink=Link(homeContent.RectTransform,0,0,1,.12f,"",()=>OpenStops(CurrentMode()==2));
            speedLink=Link(homeContent.RectTransform,0,0,1,.12f,"",()=>{speedShortcut=true;Navigate(TerminalScreen.SpeedMode);});
            legPanel=new GUICustomComponent(Area(homeContent.RectTransform,0,0,1,1),DrawLeg){CanBeFocused=false};
            _=new GUICustomComponent(new RectTransform(Vector2.One,interior.RectTransform),DrawLegRule){CanBeFocused=false};
            askLine=Label(homeContent.RectTransform,0,0,1,.15f,"");
            addStop=Link(homeContent.RectTransform,0,0,1,.12f,"",()=>Answer(true));
            skipStop=Link(homeContent.RectTransform,0,0,1,.12f,"",()=>Answer(false));
            analysisDetails=Link(interior.RectTransform,0,0,.5f,.12f,"",()=>Navigate(TerminalScreen.ControlAnalysisDetails),right:true);
            analysisRepeat=Link(interior.RectTransform,0,0,.5f,.12f,"",()=>
                analysisPanel.Request(helm,displayedAnalysis));
            settings=new TerminalList(Area(interior.RectTransform,0,0,1,1)){Visible=false};
            colorRows=new GUIFrame[3];
            colorLabels=new GUITextBlock[3];
            colorInputs=new GUITextBox[3];
            colorHeading=Label(settings.Content.RectTransform,0,0,1,.1f,"");
            for(int i=0;i<colorInputs.Length;i++)
            {
                var row=colorRows[i]=new TerminalRow(settings,InfoRowHeight);
                colorLabels[i]=Label(row.RectTransform,0,0,.65f,1,"");
                var input=colorInputs[i]=new GUITextBox(Area(row.RectTransform,.65f,0,.35f,1),"",
                    font:TerminalText.Font,style:null,createPenIcon:false){MaxTextLength=9,PlaySoundOnSelect=false};
                foreach(var part in input.GetAllChildren().Prepend(input))MakeTransparent(part);
                input.Padding=Vector4.Zero;
            }
            colorResult=Label(settings.Content.RectTransform,0,0,1,.1f,"");
            missions = new TerminalList(Area(interior.RectTransform,0,0,1,1)){Visible=false};
            menu = new TerminalList(Area(interior.RectTransform,0,0,1,1)){Visible=false};
            statusViewport.PlaySoundOnSelect=false;
            title.Wrap = false;
            windowHandle=new GUIDragHandle(Area(frame.RectTransform,0,0,1,1),frame.RectTransform,null);
            _=new GUIImage(new RectTransform(new Point(GUI.IntScale(46),GUI.IntScale(8)),windowHandle.RectTransform,Anchor.Center),
                "GUIDragIndicatorHorizontal"){CanBeFocused=false};
            foldedTitle=Label(windowHandle.RectTransform,.06f,0,.50f,1,"");
            foldButton=Link(frame.RectTransform,0,0,1,1,"",ToggleFold);
            _=new GUICustomComponent(new RectTransform(Vector2.One,foldButton.RectTransform),DrawFoldButton)
                {CanBeFocused=false};
            windowHandle.ValidatePosition=_=>{PositionTelemetry();return true;};
            LabelMissions();
        }
        public void Activate()
        {
            // Only touch native controls once the complete panel can be disposed.
            nativeHelmFrame.CanBeFocused=false;
            helm.dockingContainer.Color=helm.dockingContainer.HoverColor=helm.dockingContainer.PressedColor=helm.dockingContainer.SelectedColor=Color.Transparent;
            OwnOverlap(helm);
            Update();
        }
        public void Update()
        {
            if (disposed || !UseBasu(helm) || helm.Item.Removed) return;
            if (!UpdateInteractionGate()) return;
            if(!binding.Matches(helm))Rebind();
            Layout();
            // Native UpdateHUD recreates this hint every frame, including while our display is off/booting.
            helm.tipContainer.Visible = false;
            bool consoleReady = UpdatePowerGate();
            // Draw the live page behind the startup scan, keeping its controls disabled.
            interior.Visible=(consoleReady || homeReveal>0) && !folded;
            if(folded)bootDisplay.Visible=false;
            if (!interior.Visible)
            {
                UpdateDockingControl(consoleReady);
                return;
            }
            helm.levelEndTickBox.Text = TerminalText.Get(PassageDisplay.Direct);
            helm.levelStartTickBox.Text = TerminalText.Get("MissionFollow");
            foreach (var tick in new[] { helm.levelStartTickBox, helm.levelEndTickBox })
            {
                // Native CreateGUI freezes this ceiling using the original item-frame size.
                // Recompute it after our layout, rather than shrinking long captions to that old size.
                var tickTransform = tick.RectTransform;
                if (!originals.Any(s => ReferenceEquals(s.Transform, tickTransform))) originals.Add(new TransformState(tickTransform));
                int rowHeight = Math.Max(1, (tickTransform.Parent?.Rect.Height ?? tick.Rect.Height) / 3);
                tickTransform.MaxSize = new Point(int.MaxValue, rowHeight);
                tick.TextBlock.Wrap = true;
                tick.TextBlock.AutoScaleHorizontal = false;
                tick.TextBlock.AutoScaleVertical = true;
                var textTransform=tick.TextBlock.RectTransform;
                if(!originals.Any(s=>ReferenceEquals(s.Transform,textTransform)))originals.Add(new TransformState(textTransform));
                int labelHeight=Math.Max(tick.Rect.Height,(tick.RectTransform.Parent?.Rect.Height ?? tick.Rect.Height)/3-GUI.IntScale(2));
                if(textTransform.Rect.Height!=labelHeight)
                {
                    textTransform.Resize(new Point(textTransform.Rect.Width,labelHeight));
                }
                tick.TextBlock.TextScale=1;
                tick.ToolTip = tick.Text;
            }
            helm.autoPilotLevelStartTip = helm.levelStartTickBox.Text;
            helm.autoPilotLevelEndTip = helm.levelEndTickBox.Text;
            helm.tipContainer.Visible = false;
            ConsoleSnapshot current = PrototypeRuntime.GetConsole(helm);
            displayedCatalogue=PrototypeRuntime.MissionCatalogueRevision();
            displayedContinue=PrototypeNetwork.CaptureContinue(helm,current);
            title.Text = "> " + TerminalText.Get("TerminalTitle");
            config.Text = "[" + TerminalText.Get("Config") + "]";
            register.Text = "[" + TerminalText.Get("SetCourse") + "]";
            lastPlan=current.Passage;
            if(directTicket is {} directRequest)
            {
                bool valid=screen==TerminalScreen.ControlMode && lastPlan!=null && directRequest.Current(helm);
                if(!valid || directRequest.Reply.HasValue)
                {
                    directRequest.Release();
                    directTicket=null;
                    if(screen==TerminalScreen.ControlMode)
                    {
                        if(valid && directRequest.Reply==true)Navigate(TerminalScreen.Home);
                        else RejectMode();
                    }
                }
            }
            back.Text = "[" + TerminalText.Get("Return") + "]";
            write.Text = "[" + TerminalText.Get("Write") + "]";
            resume.Text = "[" + TerminalText.Get(current.CrewWarning?"LeaveCrew":"Continue") + "]";
            iceFire.Text = "[" + TerminalText.Get("AllowIceFire") + "]";
            int offeredIceToken = current.IceToken;
            iceFire.OnClicked = (button, _) =>
            {
                if(powerMasked || !button.Enabled)return false;
                PrototypeNetwork.RequestIceFire(helm, offeredIceToken);
                OperatorAlertAudio.Selected(helm);
                return true;
            };
            colorHeading.Text="> " + TerminalText.Get("Color");
            colorLabels[0].Text=TerminalText.Get("PanelColor")+":";
            colorLabels[1].Text=TerminalText.Get("ErrorColor")+":";
            colorLabels[2].Text=TerminalText.Get("WarningColor")+":";
            colorResult.Text=colorMessage.Length==0?"":"> "+TerminalText.Get(colorMessage);
            colorResult.Visible=colorMessage.Length>0;
            var operatorView = OperatorControl.Read(helm);
            connectionNotice=current.Stale?current.SyncNotice??"Status.Connection.Unstable":null;
            settingsNotice=operatorView==null?OperatorNetwork.MissingSettingsNotice(helm,current):null;
            string protocol = operatorView == null ? (settingsNotice==connectionNotice && settingsNotice!="Status.Connection.CheckServer"
                ? "—" : TerminalText.Get(settingsNotice!)) : TerminalText.Get(operatorView.Options.Profile.ToString());
            modeLink.Text = "> " + TerminalText.Get("ControlMode") + ": [" + PassageDisplay.ActiveMode(current,TerminalText.Get(CurrentModeKey())) + "]";
            modeLink.Enabled = consoleReady && !helm.DisableControls;
            bool planning = current.PlanningProgress is >= 0 and < 100;
            string statusText=TerminalText.State(current.Motion);
            if(screen==TerminalScreen.Home && !planning && analysisPanel.Hint(helm,current) is {Length:>0} hint)
                statusText+=" — "+hint;
            string statusColor=current.Severity switch {2=>Mod.Settings.ErrorColor,1=>Mod.Settings.WarningColor,_=>""};
            if(statusColor.Length>0)
            {
                Color rgb=Parse(statusColor);
                statusText=$"‖color:{rgb.R},{rgb.G},{rgb.B}‖{statusText}‖color:end‖";
            }
            UpdatePassageHome(current,protocol,consoleReady,planning,statusText);
            if (screen is TerminalScreen.System or TerminalScreen.ControlAnalysis or TerminalScreen.ControlAnalysisDetails) ModSettingsNetwork.Poll();
            bool immersiveCalibration=ModSettingsNetwork.ReadImmersiveCalibration()==true;
            if (!immersiveCalibration && screen is (TerminalScreen.ControlAnalysis or TerminalScreen.ControlAnalysisDetails)) screen=TerminalScreen.System;
            bool main = screen == TerminalScreen.Home;
            modeLink.Visible = main;
            settings.Visible = screen == TerminalScreen.Color;
            missions.Visible = screen == TerminalScreen.Missions;
            menu.Visible = !main && !settings.Visible && !missions.Visible;
            status.Visible = statusViewport.Visible = main;
            resume.Visible = (current.CanContinue || current.CrewWarning) && main;
            if(!resume.Visible)resumeBlinkStarted=0;
            else if(resumeBlinkStarted==0)resumeBlinkStarted=System.Diagnostics.Stopwatch.GetTimestamp();
            iceFire.Visible = current.IceToken > 0 && main;
            departureTimer.Visible = main && current.DepartureSeconds >= 0;
            departureTimer.Text = "> " + TerminalText.Format("DepartureTimer", current.DepartureSeconds);
            back.Visible=home.Visible=!main;
            config.Visible=journal.Visible=main;
            title.Visible=main;
            topRule.Visible=bottomRule.Visible=true;
            back.Text="["+TerminalText.Get("Back")+"]";
            home.Text="["+TerminalText.Get("ToHome")+"]";
            journal.Text="["+TerminalText.Get("BoardJournal")+"]";
            bool delayShown = screen == TerminalScreen.Resumption && operatorView?.Options.Resumption == RouteResumption.Automatic ||
                screen == TerminalScreen.Docking && operatorView?.Options.Docking == DockingMode.Delayed;
            bool analysisScreen=screen==TerminalScreen.ControlAnalysis;
            bool analysisView=analysisScreen || screen==TerminalScreen.ControlAnalysisDetails;
            displayedAnalysis=analysisView?analysisPanel.Read(helm):default;
            bool reportReady=analysisScreen && displayedAnalysis.Reason!="AnalysisSync";
            analysisDetails.Visible=analysisScreen;
            analysisDetails.Text="["+TerminalText.Get("ControlAnalysisDetails")+"]";
            analysisRepeat.Visible=reportReady;
            analysisRepeat.Text="["+TerminalText.Get(AnalysisPanel.ActionKey(displayedAnalysis))+"]";
            write.Visible=settings.Visible || delayShown || screen is TerminalScreen.SilentWarning or TerminalScreen.InterfaceSettings;
            write.Text="["+TerminalText.Get(screen==TerminalScreen.SilentWarning?"Confirm":"Write")+"]";
            var requestStatus=OperatorControl.RequestStatus(helm);
            write.Enabled=consoleReady && (settings.Visible || operatorView!=null && requestStatus!=OptionRequestStatus.Pending);
            write.ToolTip = write.Enabled ? "" : TerminalText.Get(requestStatus==OptionRequestStatus.Pending?"Pending":"Unavailable");
            register.Visible=selectStops.Visible=missions.Visible && lastPlan!=null && draft.Multi && !draft.PickingFirst;
            if (requestStatus==OptionRequestStatus.Pending) optionMessage="Pending";
            else if (pendingDelay != null || pendingOption != null)
            {
                if (requestStatus == OptionRequestStatus.Accepted)
                {
                    bool matches = operatorView != null && (pendingDelay is int expected
                        ? operatorView.Options.DepartureDelay == expected
                        : pendingOption is { } pending && OptionValue(operatorView.Options, pending.Key) == pending.Value);
                    if (matches && pendingDelay is int normalized && delayInput != null)
                        delayInput.Text = normalized.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (matches && pendingOption?.Key == OptionKey.AudioVolume && volumeInput != null)
                        volumeInput.Text = operatorView!.Options.AudioVolume.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if(matches && pendingOption?.Key==OptionKey.DockingDelay && delayInput!=null)
                        delayInput.Text="["+operatorView!.Options.DockingDelay.ToString(System.Globalization.CultureInfo.InvariantCulture)+"]";
                    pendingDelay = null; pendingOption = null;
                    optionMessage = matches ? "ColorSaved" : "ModSettings.ChangeFailed";
                    if (matches && screen == TerminalScreen.SilentWarning) Navigate(TerminalScreen.SpeedMode);
                }
                else
                {
                    pendingDelay = null; pendingOption = null; optionMessage = "ModSettings.ChangeFailed";
                }
            }
            else if(optionMessage=="Pending")
                optionMessage=requestStatus==OptionRequestStatus.Accepted?"ColorSaved":"ModSettings.ChangeFailed";
            if(screen==TerminalScreen.ControlMode && optionMessage=="ModSettings.ChangeFailed" && Timing.TotalTime>=modeRejectedUntil)
                optionMessage="";
            int fontRevision=TerminalText.FontRevision;
            if (menu.Visible)
            {
                string newMenuSignature = $"{TerminalText.Language}:{fontRevision}:{screen}:{TerminalText.Get("Home")}:{operatorView?.Revision}:{menu.Rect.Width}:{terminalScale}:{delayShown}:{optionMessage}:{helm.AutoPilot}:{helm.MaintainPos}:{helm.LevelStartSelected}:{helm.LevelEndSelected}:{settingsNotice}:{connectionNotice}";
                if (screen == TerminalScreen.ControlMode)
                    newMenuSignature +=  $":{lastPlan!=null}:{CurrentMode()}:{helm.DisableControls}:{directTicket!=null}:{AutopilotScope.Carrier(helm) != null}:{helm.ControlledSub?.DockedTo.Any()}";
                if (analysisView) newMenuSignature += ":" + displayedAnalysis;
                if (screen is TerminalScreen.Journal or TerminalScreen.JournalVoyage)
                {
                    RefreshJournal();
                    newMenuSignature+=":"+journalSignature;
                }
                newMenuSignature+=$":{lastPlan!=null}:{Mod.Settings.InterfaceHints}:{(screen==TerminalScreen.Operations?PassageDisplay.Finish:"")}";
                if(screen==TerminalScreen.System)newMenuSignature+=":"+immersiveCalibration;
                if (newMenuSignature != menuSignature || menuView!=operatorView)
                {
                    BuildMenu(operatorView, delayShown, displayedAnalysis, immersiveCalibration);
                    menuSignature = newMenuSignature;
                }
            }
            if(missions.Visible && lastPlan!=null)UpdateStops(current,consoleReady);
            else if (missions.Visible)
            {
                var next = new MissionRegisterState(fontRevision,missions.Content.Rect.Width,terminalScale,displayedCatalogue,
                    current.Stale,Timing.TotalTime < missionRequestRejectedUntil,current.Missions,connectionNotice);
                if (!next.Matches(missionRegister))
                {
                    LabelMissions(current.Missions,current.Stale);
                    missionRegister = next;
                }
            }
            Color tint = Parse(Mod.Settings.ConsoleColor);
            var font = TerminalText.Font;
            // The frame is private to this panel. Its dynamic rows only
            // change when a list is rebuilt. Native recursive enumeration
            // allocates temporary lists on every level of the GUI tree.
            panelText??=frame.GetAllChildren().OfType<GUITextBlock>().ToArray();
            foreach (GUITextBlock label in panelText)
            {
                if(!ReferenceEquals(label.Font,font))label.Font = font;
                if(label.TextScale!=terminalScale)label.TextScale = terminalScale;
                label.AutoScaleHorizontal = label.AutoScaleVertical = false;
                ApplyTextTint(label, ReferenceEquals(label.UserData,SettingValue) ? new Color(tint.ToVector3()*.8f) : tint);
            }
            LayoutConsoleChrome();
            foreach (var link in links)
            {
                bool blink=link==resume && WarningPhase(resumeBlinkStarted);
                ApplyButtonTint(link,blink?Parse(Mod.Settings.WarningColor):tint,childrenTinted:!blink);
            }
            TintStops(tint);
            if(settings.Visible)
            {
                foreach(var input in colorInputs)
                {
                    Color foreground=Mod.TryColor(input.Text,out string value)?Parse(value):tint;
                    input.TextColor=foreground;
                    ApplyTextTint(input.TextBlock,foreground);
                }
            }
            UpdateDockingControl(consoleReady,operatorView?.Options);
            Feedback(tint);
        }
        private static bool WarningPhase(long started) => started!=0 &&
            (long)(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds*2)%2==0;

        private void InvokeDockingControl()
        {
            bool Active()=>!disposed && !folded && frame.Visible && interior.Visible && dockingAction.Visible &&
                dockingAction.Enabled && helm.dockingButton.Enabled && screen==TerminalScreen.Home;
            if(!Active())return;
            if(selectPort){PortSelection.Open(helm,Active);return;}
            if(displayedDock is not {} command || !command.StillValid(helm))return;
            helm.dockingButton.OnClicked?.Invoke(helm.dockingButton,helm.dockingButton.UserData);
        }
        private void UpdateDockingControl(bool consoleReady,OperatorOptions? options=null)
        {
            foreach (var child in dockingChildren) child.Component.Visible = false;
            displayedDock=TerminalDocking.InspectDisplay(helm,folded,screen,consoleReady,out var dockReason,out bool undocking);
            dockingAction.Visible=dockingAction.CanBeFocused=TerminalDocking.Visible(folded,screen,consoleReady);
            helm.statusContainer.Visible = !folded;
            helm.dockingContainer.CanBeFocused = dockingAction.Visible && dockingFocusable;
            selectPort=dockingAction.Visible && dockReason=="DockAmbiguous" && PortSelection.Count(helm,false,out _)>0;
            bool canClick = (displayedDock.HasValue || selectPort) && helm.dockingButton.Enabled;
            if(selectPort && !PrototypeNetwork.PortFrameReady(helm)){canClick=false;dockReason="Status.Synchronizing";}
            OperatorAlertAudio.DockButtonReady(helm,canClick && !undocking,dockingAction.Visible?options:null,ref dockAnnounced);
            if (!dockingAction.Visible || !canClick || undocking) dockBlinkStarted = 0;
            else if (dockBlinkStarted == 0) dockBlinkStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            dockingAction.Enabled=canClick;
            dockingAction.ToolTip=canClick || !dockingAction.Visible ? "" :
                TerminalText.Get(dockReason.Length==0?"DockUnavailable":dockReason);
            if (!dockingAction.Visible) return;

            dockingAction.Text = "[" + TerminalText.Get(selectPort?"Ports":undocking ? "Depart" : "Dock") + "]";
            dockingAction.Font = TerminalText.Font;
            dockingAction.TextBlock.TextScale = terminalScale;
            Color tint = Parse(WarningPhase(dockBlinkStarted) ? Mod.Settings.WarningColor : Mod.Settings.ConsoleColor);
            ApplyButtonTint(dockingAction,tint);

            int top=interior.Rect.Height-InfoRowHeight-ChromePadding;
            int width = Math.Min(interior.Rect.Width, (int)Math.Ceiling(
                dockingAction.Font.MeasureString(dockingAction.Text.Value).X * terminalScale) + GUI.IntScale(3));
            dockingAction.RectTransform.AbsoluteOffset = new Point(0, top);
            ResizeIfChanged(dockingAction.RectTransform, new Point(Math.Max(1, width), InfoRowHeight));
        }
        private static void ApplyTextTint(GUITextBlock label, Color tint)
        {
            label.OverrideTextColor(tint);
            label.HoverSelectedTextColor = label.PressedTextColor = tint;
        }
        private static void ApplyButtonTint(GUIButton button,Color panelColor,bool childrenTinted=false)
        {
            Color tint=button.Enabled?panelColor:new Color(panelColor.ToVector3()*.56f);
            button.TextColor=button.HoverTextColor=button.SelectedTextColor=tint;
            ApplyTextTint(button.TextBlock,tint);
            if(childrenTinted && button.Enabled)return;
            foreach(var label in button.GetAllChildren().OfType<GUITextBlock>())
                if(label!=button.TextBlock)ApplyTextTint(label,tint);
        }
        public void Register()
        {
            if(disposed || !UseBasu(helm))return;
            if (frame.Visible) frame.AddToGUIUpdateList();
        }
        private void ClearRows(GUIListBox list,bool disable=false)
        {
            panelText=null;
            foreach(var old in list.Content.GetAllChildren().OfType<GUIButton>())
            {
                if(disable)old.Enabled=false;
                links.Remove(old);
            }
            list.Content.ClearChildren();
        }

        private void Rebind()
        {
            // Preserve the player's layout and fold state. Previous menu rows can
            // still be in the native update list until the end of this frame.
            binding=new(helm);
            Navigate(TerminalScreen.Home);
            ClearRows(menu,disable:true);
            ClearRows(missions,disable:true);
            menuView=null;
            missionRegister=default;
            displayedAnalysis=default;
            displayedContinue=default;
            displayedDock=null;
            dockAnnounced=false;
            dockBlinkStarted=resumeBlinkStarted=0;
            journalSelection="";
            journalSignature="";
            directTicket?.Release();
            directTicket=null;
            modeRejectedUntil=0;
        }
        private void Navigate(TerminalScreen next)
        {
            directTicket?.Release();
            directTicket=null;
            foreach(var input in colorInputs)input.Deselect();
            delayInput?.Deselect();
            delayInput = null; delayChoice=null;
            volumeInput?.Deselect(); volumeInput = null;
            pendingDelay = null; pendingOption = null;
            if(next is not (TerminalScreen.SpeedMode or TerminalScreen.SilentWarning))speedShortcut=false;
            if(screen!=next)menu.BarScroll=missions.BarScroll=settings.BarScroll=statusViewport.BarScroll=0;
            screen=next;
            optionMessage = ""; colorMessage = ""; menuSignature = "";
            missionRequestRejectedUntil=0;
            if (next==TerminalScreen.Journal)journalSelection="";
            journalView=null;
            if (next==TerminalScreen.Color)
            {
                colorInputs[0].Text="["+Mod.Settings.ConsoleColor+"]";
                colorInputs[1].Text="["+Mod.Settings.ErrorColor+"]";
                colorInputs[2].Text="["+Mod.Settings.WarningColor+"]";
            }
        }
        private void GoBack()
        {
            if(screen==TerminalScreen.Missions && draft.Back())return;
            Navigate(screen==TerminalScreen.Missions?pickerParent:
                screen==TerminalScreen.SpeedMode && speedShortcut?TerminalScreen.Home:TerminalScreens.Parent(screen));
        }
        private int CurrentMode() => PrototypeRuntime.ReturnSelected(helm) ? 3 :
            !helm.AutoPilot ? -1 : helm.MaintainPos ? 0 : helm.LevelEndSelected ? 1 : helm.LevelStartSelected ? lastPlan?.Single==true?4:2 : -1;
        private string CurrentModeKey() => CurrentMode() switch
        {
            0 => "PositionHold", 1 => PassageDisplay.Direct, 2 => "FollowMission", 4=>"VisitStop", 3 => "ReturnToCarrier", _ => "SelectMode"
        };
        private void RejectMode()
        {
            optionMessage=connectionNotice==null?PassageDisplay.Refusal(lastPlan,"ModSettings.ChangeFailed"):"";
            modeRejectedUntil=Timing.TotalTime+2.5;
            menuSignature="";
        }
        private void SelectMode(int mode)
        {
            if(directTicket!=null && mode!=0)return;
            if(mode is 2 or 4 && lastPlan!=null){OpenStops(mode==2);return;}
            if(mode==1 && lastPlan?.Departure.Token>0)
            {
                ContinueRoute(helm,displayedContinue,()=>Navigate(TerminalScreen.Home));
                return;
            }
            if(mode==1 && !PrototypeRuntime.IsAuthority && lastPlan is {Receipts:true} view)
            {
                // The server owns the native selector. A rejected request must
                // never send an independent checkbox event to the same helm.
                var accepted=PrototypeNetwork.SubmitEditor(helm,view,PassageAction.Direct,PassageView.End,[],out directTicket);
                if(accepted==true)Navigate(TerminalScreen.Home);
                else if(accepted==false)RejectMode();
                return;
            }
            if(!HelmCycle.RequestNativeMode(helm,mode))
            {
                RejectMode();
                return;
            }
            // Return has no native checkbox. Only the authority sets the backing steering flags.
            if (mode == 3)
            {
                Navigate(TerminalScreen.Home);
                return;
            }
            // Preserve native user/unsentChanges and the existing multiplayer event.
            if (!helm.AutoPilot)
            {
                helm.steeringModeSwitch.Selected = false;
                helm.steeringModeSwitch.OnClicked?.Invoke(helm.steeringModeSwitch, helm.steeringModeSwitch.UserData);
            }
            var tick = mode == 0 ? helm.maintainPosTickBox : mode == 1 ? helm.levelEndTickBox : helm.levelStartTickBox;
            // Going manual leaves the captain's tactical flag set. The native
            // radio callback alone cannot release it, even on a fresh click.
            if(mode is 1 or 2 && (helm.navigateTactically || tick.Selected && !PrototypeRuntime.Selected(helm)))
            {
                if(mode==1)helm.SetDestinationLevelEnd();
                else helm.SetDestinationLevelStart();
                helm.user=Character.Controlled;
                helm.unsentChanges=true;
            }
            if(mode==0 && tick.Selected && helm.ControlledSub is {} vessel)
            {
                // A standby console may still hold its previous checkpoint.
                // Re-selecting hold must anchor here and notify the server.
                helm.PosToMaintain=vessel.WorldPosition;
                helm.user=Character.Controlled;
                helm.unsentChanges=true;
            }
            tick.Selected = true;
            Navigate(TerminalScreen.Home);
        }
        private void ContextAction()
        {
            if (screen == TerminalScreen.Color) { WriteColor(); return; }
            if (!CanChangeOption()) return;
            if (screen == TerminalScreen.InterfaceSettings && volumeInput != null)
            {
                if (!OperatorOptions.TryParseAudioVolume(volumeInput.Text, out int volume)) { optionMessage = "VolumeInvalid"; return; }
                Choose(OptionKey.AudioVolume, volume);
                return;
            }
            if (screen == TerminalScreen.SilentWarning)
            {
                bool sent = OperatorControl.Request(helm, OptionKey.Profile, (int)FlightProfile.Silent);
                pendingOption = sent ? (OptionKey.Profile, (int)FlightProfile.Silent) : null;
                optionMessage = sent ? "Pending" : "ModSettings.ChangeFailed";
                return;
            }
            if (screen is not (TerminalScreen.Resumption or TerminalScreen.Docking) || delayInput == null) return;
            if (!OperatorOptions.TryParseDelay(delayInput.Text.Trim().Trim('[',']'), out int delay)) { optionMessage = "DelayInvalid"; return; }
            if(screen==TerminalScreen.Docking){Choose(OptionKey.DockingDelay,delay);return;}
            // Request success means dispatched, never pretend that a multiplayer setting is already stored.
            if (OperatorControl.Request(helm, OptionKey.DepartureDelay, delay))
            {
                pendingDelay = delay; optionMessage = "Pending";
                delayInput.Text = delay.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else optionMessage = "ModSettings.ChangeFailed";
        }
        private bool CanChangeOption(OptionKey? key=null)
        {
            var status=pendingDelay!=null || pendingOption!=null ? OptionRequestStatus.Pending : OperatorControl.RequestStatus(helm);
            var blocked=TerminalScreens.ChangeBlockReason(menuView,OperatorControl.Read(helm),status,key);
            if(blocked==null)return true;
            optionMessage=blocked;
            menuSignature="";
            return false;
        }
        private void Choose(OptionKey key, int value)
        {
            if (key == OptionKey.MissionIce && TerminalScreens.MissionIceBlockReason(OperatorControl.Read(helm)) is {} iceBlock)
            { optionMessage = iceBlock; menuSignature = ""; return; }
            if (key == OptionKey.IceProtocol && OperatorControl.Read(helm)?.Options.Profile is null or FlightProfile.Silent)
            { optionMessage = "IceProtocolsUnavailable"; return; }
            if (!CanChangeOption(key)) return;
            if (key == OptionKey.Resumption && value == (int)RouteResumption.Confirmation || key==OptionKey.Docking)
            {
                delayInput?.Deselect(); delayInput = null;
            }
            if (key == OptionKey.Profile && value == (int)FlightProfile.Silent)
            {
                if (OperatorControl.Read(helm)?.Options.Profile != FlightProfile.Silent) Navigate(TerminalScreen.SilentWarning);
                return;
            }
            if (!OperatorOptions.IsSupported(key, value))
            {
                optionMessage = "Unavailable";
                return;
            }
            bool sent = OperatorControl.Request(helm, key, value);
            pendingOption = sent ? (key, value) : null;
            optionMessage = sent ? "Pending" : "ModSettings.ChangeFailed";
        }
        private static int OptionValue(OperatorOptions options, OptionKey key) => key switch
        {
            OptionKey.Profile => (int)options.Profile,
            OptionKey.Order => (int)options.Order,
            OptionKey.Resumption => (int)options.Resumption,
            OptionKey.Discovery => (int)options.Discovery,
            OptionKey.Finish => (int)options.Finish,
            OptionKey.Approach => (int)options.Approach,
            OptionKey.MissionDocking => (int)options.MissionDocking,
            OptionKey.MissionIce => (int)options.MissionIce,
            OptionKey.DescentResponse => (int)options.DescentResponse,
            OptionKey.LandingPolicy => (int)options.LandingPolicy,
            OptionKey.AudioEnabled => options.AudioEnabled ? 1 : 0,
            OptionKey.AudioVolume => options.AudioVolume,
            OptionKey.Docking => (int)options.Docking,
            OptionKey.DockingDelay => options.DockingDelay,
            OptionKey.IceProtocol => (int)options.IceProtocol,
            _ => options.DepartureDelay
        };
        private static void MakeTransparent(GUIComponent component)
        {
            component.Color = component.HoverColor = component.PressedColor = component.SelectedColor = component.OutlineColor = Color.Transparent;
            component.sprites = null;
        }
        private GUIButton Link(RectTransform parent, float x, float y, float w, float h, string text, Action action, bool right = false)
        {
            var button = new GUIButton(Area(parent, x, y, w, h), text, right ? Alignment.Right : Alignment.Left, style: null)
            {
                PlaySoundOnSelect = false,
                Color = Color.Transparent, HoverColor = Color.Transparent, PressedColor = Color.Transparent, SelectedColor = Color.Transparent, OutlineColor = Color.Transparent,
                OnClicked = (clicked, _) =>
                {
                    if(disposed || !clicked.Enabled || !binding.Matches(helm) ||
                        clicked!=foldButton && (powerMasked || folded || !interior.Visible || !clicked.Visible))return false;
                    if(clicked==delayChoice && delayInput!=null && GUI.IsMouseOn(delayInput))return false;
                    action();
                    OperatorAlertAudio.Selected(helm);
                    return true;
                }
            };
            button.TextBlock.Font = TerminalText.Font;
            button.TextBlock.AutoScaleHorizontal = button.TextBlock.AutoScaleVertical = false;
            button.TextBlock.Padding = Vector4.Zero;
            button.TextBlock.Wrap = true;
            button.TextBlock.TextScale = terminalScale;
            links.Add(button);
            return button;
        }
        private static GUITextBlock Label(RectTransform parent, float x, float y, float w, float h, string text) => new(Area(parent, x, y, w, h), text, font: TerminalText.Font, wrap: true, style: null) { AutoScaleHorizontal = false, AutoScaleVertical = false, Padding = Vector4.Zero, CanBeFocused = false };

    }
    private sealed class TransformState
    {
        public readonly RectTransform Transform;
        private readonly Vector2 size, relativeOffset;
        private readonly Point offset, minSize, maxSize;
        private readonly Anchor anchor;
        private readonly Pivot pivot;
        private readonly ScaleBasis basis;
        public TransformState(RectTransform t) { Transform = t; size = t.RelativeSize; offset = t.AbsoluteOffset; minSize=t.MinSize; maxSize=t.MaxSize; relativeOffset = t.RelativeOffset; anchor = t.Anchor; pivot = t.Pivot; basis = t.ScaleBasis; }
        public void Restore() { Transform.MinSize=minSize; Transform.MaxSize=maxSize; Transform.ScaleBasis = basis; Transform.Anchor = anchor; Transform.Pivot = pivot; Transform.Resize(size); Transform.RelativeOffset = relativeOffset; Transform.AbsoluteOffset = offset; }
    }
    private static RectTransform Area(RectTransform parent, float x, float y, float w, float h) => new(new Vector2(w, h), parent) { RelativeOffset = new Vector2(x, y) };
    private static Color Parse(string hex) => uint.TryParse(hex.TrimStart('#'), System.Globalization.NumberStyles.HexNumber, null, out uint rgb) ? new Color((int)(rgb >> 16 & 255), (int)(rgb >> 8 & 255), (int)(rgb & 255)) : new Color(100, 230, 130);
}





