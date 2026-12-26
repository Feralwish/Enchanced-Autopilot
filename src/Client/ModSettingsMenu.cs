using Barotrauma;
using Barotrauma.Networking;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

// Adds a native-style settings window to the game's pause menu.
internal static class ModSettingsMenu
{
    private const string ButtonTag=Mod.PatchId+".settings";
    private static GUIFrame? panel;
    private static GUIButton? menuButton;
    private static GUITickBox? sonar, calibration;
    private static GUITextBlock? state;
    private static GUITextBox? colorInput;
    private static GUIMessageBox? confirmation;
    private static DiagnosticReportView? report;
    private static GUIButton[] maintenanceButtons=[];
    private static GUITextBlock? maintenanceResult;
    private static ModMaintenanceAction? maintenanceAction;
    private static ModMaintenanceStatus displayedStatus;
    private static bool refreshing,requestFailed;

    internal static void AfterTogglePauseMenu()
    {
        if(!Mod.Active || !GUI.PauseMenuOpen || GUI.PauseMenu==null)
        {Dispose();return;}
        var list=GUI.PauseMenu.FindChild("PauseMenuList",true);
        list??=GUI.PauseMenu.GetAllChildren().OfType<GUIButton>().FirstOrDefault(button=>
            string.Equals(button.Text.Value,TextManager.Get("PauseMenuResume").Value,StringComparison.OrdinalIgnoreCase))?.Parent;
        if(list==null)return;
        if(list.Children.Any(component=>component.UserData as string==ButtonTag))return;
        Dispose();
        menuButton=new GUIButton(new RectTransform(new Vector2(1,.10f),list.RectTransform),"Enhanced Autopilot",style:"GUIButtonSmall")
        {UserData=ButtonTag,OnClicked=(_,_)=>{Open();return true;}};
    }
    private static void Open()
    {
        if(!Mod.Active || !GUI.PauseMenuOpen || GUI.PauseMenu==null)return;
        ClosePanel();requestFailed=false;
        maintenanceAction=ModSettingsNetwork.MaintenanceForDisplay;
        displayedStatus=ModMaintenanceStatus.Idle;
        panel=new GUIFrame(new RectTransform(new Vector2(.46f,.74f),GUI.PauseMenu.RectTransform,Anchor.Center)
        {MinSize=new Point(GUI.IntScale(480),GUI.IntScale(500)),MaxSize=new Point(GUI.IntScale(800),GUI.IntScale(710))});
        _=new GUITextBlock(new RectTransform(new Vector2(.80f,.10f),panel.RectTransform)
            {RelativeOffset=new Vector2(.05f,.03f)},"Enhanced Autopilot",textAlignment:Alignment.CenterLeft);
        _=new GUIButton(new RectTransform(new Point(GUI.IntScale(28),GUI.IntScale(28)),panel.RectTransform,Anchor.TopRight)
            {AbsoluteOffset=new Point(-GUI.IntScale(10),GUI.IntScale(10))},"×",style:"GUIButtonSmall")
        {ToolTip=TerminalText.Get("ModSettings.Close"),OnClicked=(_,_)=>{ClosePanel();return true;}};
        sonar=new GUITickBox(new RectTransform(new Vector2(.90f,.09f),panel.RectTransform)
            {RelativeOffset=new Vector2(.05f,.13f)},TerminalText.Get("ModSettings.RequireSonar")){Selected=true};
        sonar.TextBlock.Wrap=true;
        sonar.TextBlock.AutoScaleVertical=true;
        sonar.ToolTip=TerminalText.Get("ModSettings.SonarDescription");
        calibration=new GUITickBox(new RectTransform(new Vector2(.90f,.09f),panel.RectTransform)
            {RelativeOffset=new Vector2(.05f,.22f)},TerminalText.Get("ModSettings.ImmersiveCalibration")){Selected=true};
        calibration.TextBlock.Wrap=true;
        calibration.TextBlock.AutoScaleVertical=true;
        calibration.ToolTip=TerminalText.Get("ModSettings.CalibrationDescription");
        state=new GUITextBlock(new RectTransform(new Vector2(.90f,.06f),panel.RectTransform)
            {RelativeOffset=new Vector2(.05f,.31f)},"",wrap:true){AutoScaleVertical=true};
        AddColorSetting(panel.RectTransform);
        AddMaintenance(panel.RectTransform);
        // Reporting is a local player action, independent of server settings permissions.
        var reportButton=new GUIButton(new RectTransform(new Vector2(.90f,.08f),panel.RectTransform)
            {RelativeOffset=new Vector2(.05f,.89f)},TerminalText.Get("Report.Open"))
        {
            UserData="ea_report",TextColor=new Color(255,209,97),HoverTextColor=Color.White,
            ToolTip=TerminalText.Get("Report.Hint"),OnClicked=(_,_)=>OpenReport()
        };
        reportButton.TextBlock.AutoScaleHorizontal=true;
        sonar.OnSelected=tick=>
        {
            if(refreshing)return true;
            if(!ModSettingsNetwork.CanChange || ModSettingsNetwork.ReadRequiredSonar()==null)
            {Refresh();return false;}
            requestFailed=!ModSettingsNetwork.RequestRequiredSonar(tick.Selected);
            Refresh();return true;
        };
        calibration.OnSelected=tick=>
        {
            if(refreshing)return true;
            if(!ModSettingsNetwork.CanChange || ModSettingsNetwork.ReadImmersiveCalibration()==null)
            {Refresh();return false;}
            requestFailed=!ModSettingsNetwork.RequestImmersiveCalibration(tick.Selected);
            Refresh();return true;
        };
        _=new GUICustomComponent(new RectTransform(Vector2.Zero,panel.RectTransform),onUpdate:(_,_)=>Refresh());
        Refresh();
    }
    private static void AddColorSetting(RectTransform parent)
    {
        bool editable=TacticalBridge.AllowsCustomPalette;
        string hint=editable?"":TerminalText.Get("TacticalColorUnsupported");
        _=new GUITextBlock(new RectTransform(new Vector2(.42f,.075f),parent)
            {RelativeOffset=new Vector2(.05f,.38f)},TerminalText.Get("ModSettings.Color"),textAlignment:Alignment.CenterLeft)
            {AutoScaleHorizontal=true,ToolTip=hint};
        var input=new GUITextBox(new RectTransform(new Vector2(.22f,.075f),parent)
            {RelativeOffset=new Vector2(.49f,.38f)},editable?Mod.Settings.ConsoleColor:"",createPenIcon:false)
            {MaxTextLength=7,Enabled=editable,Readonly=!editable,ToolTip=hint};
        colorInput=input;
        var feedback=new GUITextBlock(new RectTransform(new Vector2(.60f,.07f),parent)
            {RelativeOffset=new Vector2(.05f,.46f)},hint,wrap:true){AutoScaleVertical=true};
        bool Save(string color)
        {
            if(!editable)return false;
            bool saved=Mod.SetConsoleColor(color);
            if(saved)input.Text=Mod.Settings.ConsoleColor;
            feedback.Text=TerminalText.Get(saved?"ColorSaved":"ColorInvalid");
            return saved;
        }
        var apply=new GUIButton(new RectTransform(new Vector2(.22f,.075f),parent)
            {RelativeOffset=new Vector2(.73f,.38f)},TerminalText.Get("ModSettings.ApplyColor"),style:"GUIButtonSmall")
            {UserData="applyColor",Enabled=editable,ToolTip=hint,OnClicked=(_,_)=>Save(input.Text)};
        var reset=new GUIButton(new RectTransform(new Vector2(.28f,.07f),parent)
            {RelativeOffset=new Vector2(.67f,.46f)},TerminalText.Get("ModSettings.ResetColor"),style:"GUIButtonSmall")
            {UserData="resetColor",Enabled=editable,ToolTip=hint,OnClicked=(_,_)=>Save(AutopilotSettings.DefaultConsoleColor)};
        reset.TextBlock.AutoScaleHorizontal=apply.TextBlock.AutoScaleHorizontal=true;
    }
    private static string MaintenanceKey(ModMaintenanceAction action)=>"ModSettings."+action;
    private static void AddMaintenance(RectTransform parent)
    {
        var group=new GUIFrame(new RectTransform(new Vector2(.90f,.34f),parent){RelativeOffset=new Vector2(.05f,.54f)},style:null);
        _=new GUITextBlock(new RectTransform(new Vector2(1,.14f),group.RectTransform),TerminalText.Get("ModSettings.Maintenance"));
        var actions=Enum.GetValues<ModMaintenanceAction>();
        maintenanceButtons=new GUIButton[actions.Length];
        for(int i=0;i<actions.Length;i++)
        {
            var action=actions[i];
            maintenanceButtons[i]=new GUIButton(new RectTransform(new Vector2(1,.18f),group.RectTransform)
                {RelativeOffset=new Vector2(0,.15f+i*.21f)},TerminalText.Get(MaintenanceKey(action)),style:"GUIButtonSmall")
            { UserData=action,OnClicked=(_,_)=>{ConfirmMaintenance(action);return true;} };
            maintenanceButtons[i].TextBlock.AutoScaleHorizontal=true;
        }
        maintenanceResult=new GUITextBlock(new RectTransform(new Vector2(1,.18f),group.RectTransform)
            {RelativeOffset=new Vector2(0,.79f)},"",wrap:true){AutoScaleVertical=true};
    }
    private static void ConfirmMaintenance(ModMaintenanceAction action)
    {
        if(panel==null || !ModSettingsNetwork.CanChange ||
            confirmation!=null && GUIMessageBox.MessageBoxes.Contains(confirmation))return;
        colorInput?.Deselect();
        var dialog=new GUIMessageBox(TerminalText.Get(MaintenanceKey(action)),TerminalText.Get(MaintenanceKey(action)+".Confirm"),
            new LocalizedString[]{TerminalText.Get("Confirm"),TextManager.Get("Cancel")},
            relativeSize:new Vector2(.4f,.22f),minSize:new Point(GUI.IntScale(400),GUI.IntScale(160)))
            {DrawOnTop=true};
        confirmation=dialog;
        dialog.Buttons[0].OnClicked=(_,_)=>
        {
            dialog.Close();confirmation=null;
            maintenanceAction=action;
            displayedStatus=ModMaintenanceStatus.Idle;
            if(ModSettingsNetwork.RequestMaintenance(action))Refresh();
            else
            {
                maintenanceAction=null;
                if(maintenanceResult!=null)maintenanceResult.Text=TerminalText.Get("ModSettings.MaintenanceFailed");
            }
            return true;
        };
        dialog.Buttons[1].OnClicked=(_,_)=>
        {
            dialog.Close();confirmation=null;return true;
        };
    }
    private static void Refresh()
    {
        if(sonar==null || calibration==null || state==null)return;
        ModSettingsNetwork.Poll();
        bool? required=ModSettingsNetwork.ReadRequiredSonar();
        bool? immersive=ModSettingsNetwork.ReadImmersiveCalibration();
        bool readOnly=GameMain.Client!=null&&!GameMain.Client.HasPermission(ClientPermissions.ManageSettings);
        refreshing=true;
        try
        {
            sonar.Enabled=required.HasValue && ModSettingsNetwork.CanChange;
            sonar.Selected=required??true;
            calibration.Enabled=immersive.HasValue && ModSettingsNetwork.CanChange;
            calibration.Selected=immersive??true;
            foreach(var button in maintenanceButtons)button.Enabled=required.HasValue && ModSettingsNetwork.CanChange;
            if(maintenanceAction is {} action && maintenanceResult!=null)
            {
                var status=ModSettingsNetwork.ReadMaintenance();
                if(status!=displayedStatus)
                {
                    displayedStatus=status;
                    maintenanceResult.Text=status switch
                    {
                        ModMaintenanceStatus.Pending=>TerminalText.Get("ModSettings.SyncPending"),
                        ModMaintenanceStatus.Succeeded=>TerminalText.Get(MaintenanceKey(action)+".Done"),
                        ModMaintenanceStatus.Failed=>TerminalText.Get("ModSettings.MaintenanceFailed"),
                        _=>""
                    };
                    if(status==ModMaintenanceStatus.Succeeded && action==ModMaintenanceAction.RestoreDefaults && colorInput is {Enabled:true})
                        colorInput.Text=Mod.Settings.ConsoleColor;
                    ModSettingsNetwork.MarkMaintenanceDisplayed();
                }
            }
            state.Text=ModSettingsNetwork.ReadTimedOut?TerminalText.Get("Status.Connection.Unstable"):
                !required.HasValue || !immersive.HasValue || ModSettingsNetwork.ChangePending?TerminalText.Get("ModSettings.SyncPending"):
                requestFailed || ModSettingsNetwork.ChangeFailed?TerminalText.Get("ModSettings.ChangeFailed"):
                readOnly?TerminalText.Get("ModSettings.ReadOnly"):"";
        }
        finally{refreshing=false;}
    }
    private static bool OpenReport()
    {
        if(panel==null || !Mod.Active || !GUI.PauseMenuOpen || GUI.PauseMenu==null || report!=null ||
            confirmation!=null && GUIMessageBox.MessageBoxes.Contains(confirmation))return false;
        colorInput?.Deselect();
        try
        {
            report=new DiagnosticReportView(GUI.PauseMenu.RectTransform,CloseReport);
            panel.Visible=false;
            return true;
        }
        catch(Exception ex)
        {
            Mod.Log($"ea_report preview failed ({ex.GetType().Name})");
            if(maintenanceResult!=null)maintenanceResult.Text=TerminalText.Get("Report.Unavailable");
            return false;
        }
    }
    private static void CloseReport()
    {
        report?.Dispose();
        report=null;
        if(panel!=null)panel.Visible=true;
    }
    private static void ClosePanel()
    {
        CloseReport();
        confirmation?.Close();
        confirmation=null;
        maintenanceButtons=[];maintenanceResult=null;maintenanceAction=null;
        colorInput?.Deselect();
        colorInput=null;
        if(panel!=null)
        {
            panel.RemoveFromGUIUpdateList();
            foreach(var component in panel.GetAllChildren().Prepend(panel))
            {component.Visible=false;component.Enabled=false;component.CanBeFocused=false;}
            panel.RectTransform.Parent=null;
        }
        panel=null;sonar=null;calibration=null;state=null;
    }
    internal static void Dispose()
    {
        ClosePanel();
        if(menuButton!=null)
        {
            menuButton.RemoveFromGUIUpdateList();
            menuButton.Visible=menuButton.Enabled=menuButton.CanBeFocused=false;
            menuButton.RectTransform.Parent=null;
        }
        menuButton=null;
    }
}
