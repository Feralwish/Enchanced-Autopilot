using System.Globalization;
using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace EnhancedAutopilot;

internal static partial class TacticalUi
{
    private sealed class Screen
    {
        internal Steering Helm = null!;
        internal TerminalBinding Binding;
        internal Submarine? Sub;
        internal Rectangle Body, Strip;
        internal float Scale;
        private SpriteBatch batch = null!;
        private object state = null!;
        private TacticalReadout readout;
        private ConsoleSnapshot snapshot=>readout.Console;
        private OperatorView? options;
        private double refreshAt, journalAt;
        private uint displayedCatalogue;
        private PrototypeNetwork.ContinueButton displayedContinue;
        private int offset;
        private readonly PassageDisplay draft=new();
        private string pickerParent="Home";
        private bool speedShortcut;
        private void OpenStops(bool route)
        {
            draft.Open(Helm,snapshot.Passage,route);
            pickerParent=page;Go("Missions");
        }
        private bool Click(object actor,Rectangle box,string id,bool disabled=false)
        {
            if(disabled || !click(actor,box,id,false))return false;
            OperatorAlertAudio.Selected(Helm);return true;
        }
        private void Tip(Rectangle box,string key)
        {
            if(Mod.Settings.InterfaceHints)drawTip(batch,box,T(key));
        }
        private bool Boot()
        {
            if(!Helm.HasPower)return true;
            if(Character.Controlled is not {} actor || actor.SelectedItem!=Helm.Item && actor.SelectedSecondaryItem!=Helm.Item)return false;
            var (start,bits)=PassageDisplay.Startup(Helm,snapshot);
            double age=Timing.TotalTime-start;
            if(double.IsNaN(age) || age>=TerminalChecks.LengthMs*.001)return false;
            Text(R(42,36,950,44),"> "+T("BootHeading"),Tint[0]);
            for(int i=0;i<PassageDisplay.StartCues.Length;i++)
            {
                var (key,begin,end)=PassageDisplay.StartCues[i];
                if(age*30<begin)break;
                int state=age*30<end?-1:(bits>>(2*i))&3;
                string result=state switch {-1=>"BootLoading",0=>"BootSuccess",1=>"BootLimited",_=>"BootFault"};
                Text(R(58,116+53*i,656,40),T(key),state<0?Tint[0]:Tint[1]);
                Text(R(730,116+53*i,296,40),"["+T(result)+"]",state switch {1=>NoticeColor,2=>AlertColor,_=>Tint[0]});
            }
            if(age>2.8)GUI.DrawRectangle(batch,R(0,0,1066,(int)(650*(age-2.8)/.15)),Tint[3],isFilled:true);
            return true;
        }
        private bool dockAnnounced;
        private ControlAnalysisReport displayedAnalysis;
        private readonly List<string> analysisLines=new();
        private readonly AnalysisPanel analysisPanel=new();
        private string analysisLanguage="";
        private TerminalCatalog? analysisCatalog;
        private bool showingDetails, awaitingChange, confirmSilent;
        private string feedback="";
        private string page = "Home", voyage = "";
        private JournalView? journal;
        private readonly record struct NumberEditor(OptionKey Key,int Value);
        private readonly record struct MenuRow(string Text,Action? Action,bool? Selected,bool Disabled,string? Tooltip,
            SettingRow? Setting,NumberEditor? Editor,bool Heading);
        private readonly List<MenuRow> rows = new();
        private static string T(string id)=>TerminalText.Get(id);
        private static string S(string raw)=>TerminalText.State(raw);
        private static string Ts(string id,string fallback)=>sonarText(id,fallback);
        private Rectangle R(int x,int y,int w,int h)=>Rect(Body,Scale,x,y,w,h);

        internal void Draw(SpriteBatch b,object terminalState)
        {
            batch=b; state=terminalState;
            try
            {
                if(Timing.TotalTime>=refreshAt || snapshot==null)
                {
                    readout=TacticalReadout.Read(Helm);
                    if(snapshot==null)return;
                    displayedContinue=PrototypeNetwork.CaptureContinue(Helm,snapshot);
                    displayedCatalogue=PrototypeRuntime.MissionCatalogueRevision();
                    options=OperatorControl.Read(Helm);
                    refreshAt=Timing.TotalTime+.20;
                }
                if(Boot())return;
                if(page=="Home")DrawHome();
                else DrawMenu();
            }
            finally
            {
                // Screen state may outlive this draw, including on an exception.
                batch=null!;
                state=null!;
            }
        }

        private void Text(Rectangle area,string text,Color color,float height=.80f,bool heading=false,bool centered=false)
        {
            if(string.IsNullOrEmpty(text)||area.Width<=0 ||area.Height<=0)return;
            var font=heading && TerminalText.Language!="zh"?GUIStyle.SubHeadingFont:TerminalText.Font;
            Vector2 size=font.MeasureString(text);
            float scale=Math.Min(area.Height*height/Math.Max(1,size.Y),area.Width/Math.Max(1,size.X));
            font.DrawString(batch,text,new Vector2(centered?area.Center.X-size.X*scale/2:area.Left,area.Center.Y-size.Y*scale/2),color,0,
                Vector2.Zero,scale,SpriteEffects.None,0);
        }
        private static bool Over(Rectangle rect,bool disabled=false)=>!disabled && rect.Contains(PlayerInput.MousePosition);
        private Color Highlight(Rectangle rect,Color fill)
        {
            if(PlayerInput.PrimaryMouseButtonHeld())fill=TerminalFeedback.Press(fill);
            int inset=Math.Max(1,rect.Height/14);
            rect.Inflate(-inset,-inset);
            GUI.DrawRectangle(batch,rect,fill,isFilled:true);
            return TerminalFeedback.Ink(fill);
        }
        private void LinkText(Rectangle rect,string text,Color color,bool disabled=false)
            =>Text(rect,text,Over(rect,disabled)?Highlight(rect,color):color);
        private bool Button(Rectangle rect,string text,string id,bool? selected=null,bool disabled=false)
        {
            bool over=Over(rect,disabled);
            drawButton(batch,rect,over?"":text,selected==true,disabled,true);
            if(over && text.Length!=0)ButtonLabel(rect,text,Highlight(rect,Tint[0]));
            else if(selected==false && !disabled)
            {
                var shade=rect;
                shade.Inflate(1,1); // The sonar centres its outline on the edge of the hit area.
                GUI.DrawRectangle(batch,shade,Color.Black*.15f,isFilled:true);
            }
            return Click(state,rect,id,disabled);
        }
        private static bool WarningPhase => ((long)(Timing.TotalTime*2)&1)!=0;

        private bool FooterButton(Rectangle rect,string text,string id,bool disabled=false,bool blink=false)
        {
            // Tactical normally truncates a button once the text scale reaches 85%.
            // Fit the full action to both dimensions, retaining its native padding.
            drawButton(batch,rect,"",false,disabled,true);
            var color=disabled?Tint[4]:blink && WarningPhase?NoticeColor:Tint[0];
            ButtonLabel(rect,text,Over(rect,disabled)?Highlight(rect,color):color);
            return Click(state,rect,id,disabled);
        }
        private void ButtonLabel(Rectangle rect,string text,Color color)
        {
            var size=measureLabel(text);
            float scale=Math.Clamp(Math.Min((rect.Width-8f)/Math.Max(1,size.X),(rect.Height-4f)/Math.Max(1,size.Y)),.01f,1f);
            var position=new Vector2((float)Math.Round(rect.Center.X-size.X*scale/2),(float)Math.Round(rect.Center.Y-size.Y*scale/2));
            drawLabel(batch,position,text,color,scale);
        }
        private void Card(Rectangle rect)
        {
            GUI.DrawRectangle(batch,rect,Tint[3]*.5f,isFilled:true);
            GUI.DrawRectangle(batch,rect,Tint[2]);
        }
        private void Gauge(int y,string key,string fallback,string value,string unit)
        {
            Card(R(716,y,338,99));
            Text(R(733,y+4,300,30),Ts(key,fallback),Tint[1],.86f,true);
            Text(R(733,y+35,300,56),value+" "+unit,Tint[0],.93f,true);
        }
        private void DrawHome()
        {
            var sub=Sub;
            int mode=readout.Mode;
            var target=readout.Destination.GetValueOrDefault();
            bool destination=readout.Destination.HasValue && sub!=null;
            string distance=destination?(Vector2.Distance(sub!.WorldPosition,target)*Physics.DisplayToRealWorldRatio)
                .ToString("0",CultureInfo.CurrentCulture)+" "+Ts("unit.meter.short","m"):"—";
            Text(R(30,8,1006,58),T("TerminalTitle"),Tint[0]);
            Card(R(12,75,692,232));Card(R(716,75,338,232));
            var plan=snapshot.Passage;
            int progress=plan?.Percent??-1;
            Text(R(30,80,480,45),T("RouteState"),Tint[0],.78f,true);
            Text(R(567,80,125,45),progress<0?"—":progress+"%",Tint[0],.78f,true,true);
            for(int bar=0;bar<18;bar++)GUI.DrawRectangle(batch,R(30+bar*36,133,34,22),
                bar*100<progress*18?Tint[0]:Tint[2]*.55f,isFilled:true);
            Text(R(30,169,322,37),T("LegDistance"),Tint[1],.78f,true);
            Text(R(371,169,316,37),T("Eta"),Tint[1],.78f,true);
            Text(R(30,207,323,86),plan==null?distance:PassageDisplay.Distance(plan.Metres),Tint[0],.92f,true);
            Text(R(371,207,316,86),PassageDisplay.Arrival(snapshot),Tint[0],.92f,true);
            Tip(R(371,169,316,124),"TipSpeedEstimate");
            Text(R(733,84,300,44),Ts("nav.page.bearing","BEARING"),Tint[1],.76f,true);
            var angle=destination?navigationBearing(target-sub!.WorldPosition):bearing(state);
            Text(R(733,161,299,126),((angle%360+360)%360).ToString("000",CultureInfo.CurrentCulture)+"°",Tint[0],.80f,true);
            string kmh=Ts("unit.kmh","km/h");
            var velocity=sub?.Velocity??Vector2.Zero;
            Gauge(324,velocity.Y>0?"nav.page.ascent":"nav.page.descent","VERTICAL",Math.Abs(velocity.Y*3.6f).ToString("0.0"),kmh);
            Gauge(436,"nav.page.speed","SPEED",Math.Abs(velocity.X*3.6f).ToString("0.0"),kmh);
            Gauge(548,"nav.page.depth","DEPTH",sub==null?"—":depth(sub).ToString("0"),Ts("unit.meter.short","m"));
            Card(R(12,324,692,323));
            var modeRect=R(29,331,656,31);
            LinkText(modeRect,"> "+T("ControlMode")+": ["+PassageDisplay.ActiveMode(snapshot,ModeText(mode==2 && plan?.Single==true?4:mode))+"]",Tint[0]);
            Tip(modeRect,"TipMode");
            if(Click(state,modeRect,"basu-mode"))Go("ControlMode");
            var point=R(29,362,656,31);
            LinkText(point,"> "+T("Destination")+": ["+PassageDisplay.Goal(snapshot,mode==1)+"]",Tint[0],snapshot.Stale);
            Tip(point,"TipDestination");
            if(Click(state,point,"basu-point",snapshot.Stale))OpenStops(mode==2 && plan?.Single!=true);
            var speed=R(29,393,656,31);
            LinkText(speed,"> "+T("SpeedMode")+": ["+(options==null?"—":T(options.Options.Profile.ToString()))+"]",Tint[0]);
            Tip(speed,"TipSpeed");
            if(Click(state,speed,"basu-speed")){speedShortcut=true;Go("SpeedMode");}
            var status=snapshot.PlanningProgress>=0?T("RoutePlanning")+" "+snapshot.PlanningProgress+"%":S(snapshot.Motion);
            var label="> "+T("SystemState")+": ";
            var statusRect=R(29,424,656,31);
            var severity=snapshot.Severity switch {2=>AlertColor,1=>NoticeColor,_=>Tint[0]};
            var font=TerminalText.Font;
            var whole=font.MeasureString(label+status);
            float scale=Math.Min(statusRect.Height*.8f/Math.Max(1,whole.Y),statusRect.Width/Math.Max(1,whole.X));
            var pos=new Vector2(statusRect.Left,statusRect.Center.Y-whole.Y*scale*.5f);
            font.DrawString(batch,label,pos,Tint[0],0,Vector2.Zero,scale,SpriteEffects.None,0);
            font.DrawString(batch,status,pos+new Vector2(font.MeasureString(label).X*scale,0),severity,0,Vector2.Zero,scale,SpriteEffects.None,0);
            string hint=analysisPanel.Hint(Helm,snapshot);
            Text(R(29,455,656,31),"> "+T("HelmManeuver")+": "+PassageDisplay.Motion(plan),Tint[0]);
            var prompt=PassageDisplay.Question(Helm,snapshot);
            bool compact=prompt!=null && (snapshot.CanContinue||snapshot.CrewWarning||snapshot.IceToken>0);
            if(prompt!=null)
            {
                var p=prompt.Value;
                Text(R(29,compact?523:509,656,30),"> "+T("PointNew")+": "+PassageDisplay.Name(snapshot,p.Id)+"  "+
                    PassageDisplay.Distance(p.Metres)+"  "+PassageDisplay.Hazard(p.Difficulty),NoticeColor);
                var skip=R(29,555,303,34);var include=R(352,555,330,34);
                LinkText(skip,"["+T("PointSkip")+"]",Tint[0]); LinkText(include,"["+T("PointAdd")+"]",Tint[0]);
                bool yes=Click(state,include,"basu-include");
                if(yes || Click(state,skip,"basu-ignore"))
                {
                    PrototypeNetwork.SubmitPassage(Helm,plan!,yes?PassageAction.Include:PassageAction.Ignore,p.Id);
                    refreshAt=0;
                }
            }
            else if(hint.Length!=0)Text(R(29,555,656,34),hint,NoticeColor);
            int actionX=29;
            if(snapshot.CanContinue || snapshot.CrewWarning)
            {
                var r=R(actionX,compact?496:507,321,compact?26:37);
                LinkText(r,"["+T(snapshot.CrewWarning?"LeaveCrew":"Continue")+"]",WarningPhase?NoticeColor:Tint[0],snapshot.Stale);
                if(Click(state,r,"basu-continue",snapshot.Stale))
                {
                    if(displayedCatalogue==PrototypeRuntime.MissionCatalogueRevision())
                        PrototypeGui.ContinueRoute(Helm,displayedContinue);
                    refreshAt=0;
                }
                actionX+=333;
            }
            if(snapshot.IceToken>0 && Button(R(actionX,compact?496:507,321,compact?26:37),T("AllowIceFire"),"basu-ice",disabled:snapshot.Stale))
                PrototypeNetwork.RequestIceFire(Helm,snapshot.IceToken);
            var item=Helm.Item;
            var dockPair=PrototypeRuntime.TacticalDockPair(Helm);
            int count=PortSelection.Count(Helm,true,out var single);
            bool choose=count>1,depart=count==1 && single.Undocking;
            bool mayDock=(choose || depart || dockPair.HasValue && canDock(item) && !Helm.DisableControls) &&
                PrototypeNetwork.PortFrameReady(Helm);
            bool announce=mayDock && !depart && dockPair.HasValue;
            OperatorAlertAudio.DockButtonReady(Helm,announce,options?.Options,ref dockAnnounced);
            if(FooterButton(R(23,598,234,40),T(choose?"Ports":depart?"Depart":"Dock"),"basu-dock",disabled:!mayDock,blink:announce))
            {
                var owner=Helm;
                bool Active()=>Helm==owner && !owner.Item.Removed && !owner.DisableControls;
                if(choose)PortSelection.Open(owner,Active,guardDock);
                else if(depart)PortSelection.Invoke(owner,single,Active,guardDock);
                else if(dockPair is {} pair)
                {
                    void Send(){if(Active())DockingController.RequestTacticalDock(owner,pair);}
                    if(guardDock(item,false,Send))Send();
                }
            }
            if(FooterButton(R(266,598,167,40),T("Config"),"basu-config"))Go("System");
            if(FooterButton(R(442,598,247,40),T("BoardJournal"),"basu-journal"))Go("Journal");
        }
        private static string ModeText(int mode)=>mode switch
        {
            1=>T(PassageDisplay.Direct),2=>T("FollowMission"),4=>T("VisitStop"),3=>T("ReturnToCarrier"),_=>"Tactical Sonar"
        };
        private void Go(string next){if(next is not ("SpeedMode" or "SilentWarning"))speedShortcut=false;page=next;offset=0;journalAt=0;refreshAt=0;feedback="";confirmSilent=false;}
        private void Add(string text,Action? action=null,bool? selected=null,bool disabled=false,string? tooltip=null,
            SettingRow? setting=null,NumberEditor? editor=null,bool heading=false)
            =>rows.Add(new(text,action,selected,disabled,tooltip,setting,editor,heading));
        private void Setting(SettingRow row)
        {
            string? block=row.Block??(row.Label=="Audio" && awaitingChange?"Pending":null);
            Add(T(row.Label),disabled:block!=null,tooltip:block==null?null:T(block),setting:row);
            if(row.Label=="Audio" && options!=null)Number(OptionKey.AudioVolume,options.Options.AudioVolume,"AudioVolume");
        }
        private void SelectSetting(SettingRow row)
        {
            if(row.Page is {} target)Go(target.ToString());
            else if(row.Label=="Audio" && options!=null)Change(OptionKey.AudioEnabled,options.Options.AudioEnabled?0:1);
            else if(row.Label=="Tips")feedback=Mod.SetInterfaceHints(!Mod.Settings.InterfaceHints)?"ColorSaved":"ModSettings.ChangeFailed";
        }
        private void Choice(OptionKey key,int index,bool selected,string text)
            =>Add(T(text),()=>Change(key,index),selected,options==null || awaitingChange);

        private void Change(OptionKey key,int value)
        {
            var blocked=TerminalScreens.ChangeBlockReason(options,OperatorControl.Read(Helm),OperatorControl.RequestStatus(Helm),key);
            if (blocked!=null || !OperatorControl.Request(Helm,key,value))
            {
                feedback=blocked??"ModSettings.ChangeFailed";
                refreshAt=0;
                return;
            }
            confirmSilent=page=="SilentWarning";
            awaitingChange=true;
            refreshAt=0;
        }

        private void RefreshChange()
        {
            var status=OperatorControl.RequestStatus(Helm);
            if(status==OptionRequestStatus.Pending){awaitingChange=true;feedback="Pending";return;}
            if(!awaitingChange)return;
            awaitingChange=false;
            options=OperatorControl.Read(Helm);
            bool success=status==OptionRequestStatus.Accepted;
            feedback=success?"ColorSaved":"ModSettings.ChangeFailed";
            if(success && confirmSilent && options?.Options.Profile==FlightProfile.Silent)Go("SpeedMode");
            confirmSilent=false;
        }

        private void AnalysisRows(bool details)
        {
            var report=analysisPanel.Read(Helm);
            var language=TerminalText.Language;
            if(report!=displayedAnalysis || language!=analysisLanguage || analysisCatalog!=TerminalCatalog.Default || details!=showingDetails)
            {
                displayedAnalysis=report;
                analysisCatalog=TerminalCatalog.Default;
                analysisLanguage=language;
                showingDetails=details;
                analysisLines.Clear();
                AnalysisPanel.Rows(report,details,analysisLines.Add);
            }
            foreach(var line in analysisLines)Add(line);
        }

        private void AnalysisActions()
        {
            bool ready=displayedAnalysis.Reason!="AnalysisSync" && PrototypeRuntime.ControlAnalysisAvailable;
            bool cancel=displayedAnalysis.State==ControlAnalysisState.Testing;
            if(FooterButton(R(22,564,502,56),T(AnalysisPanel.ActionKey(displayedAnalysis)),"basu-analysis-run",
                    disabled:!ready || !cancel && (Helm.DisableControls || !Helm.HasPower)))
            {
                analysisPanel.Request(Helm,displayedAnalysis);
                refreshAt=0;
            }
            if(FooterButton(R(541,564,502,56),T("ControlAnalysisDetails"),"basu-analysis-details"))
                Go("ControlAnalysisDetails");
        }

        private void DrawStops(PassageView view)
        {
            if(draft.Refresh(Helm,view)){Go("Home");return;}
            if(draft.Rebased){feedback=PassageDisplay.Refusal(view);draft.Rebased=false;}
            Text(R(26,12,807,54),T(draft.Title),Tint[0]);
            if(Button(R(836,12,209,50),T("Back"),"basu-back"))
            {
                if(!draft.Back())Go(pickerParent);
                offset=0;return;
            }
            bool blocked=draft.Pending || snapshot.Stale || Helm.DisableControls || displayedCatalogue!=PrototypeRuntime.MissionCatalogueRevision() || !draft.CanEdit(view);
            int total=draft.RowCount(view);
            if(total==0 && !blocked)Text(R(31,87,1007,43),T("NoStops"),Tint[0]);
            int last=Math.Max(0,total-1)/7;
            offset=Math.Clamp(offset,0,last);
            void Result(bool? ok)
            {
                if(ok==true)Go("Home");
                else if(ok==false)feedback=PassageDisplay.Refusal(view);
                else {feedback="";if(draft.PickingFirst)offset=0;}
                refreshAt=0;
            }
            for(int j=0;j<7 && j+offset*7<total;j++)
            {
                int index=j+offset*7;
                var row=draft.RowAt(view,index,readout.Mode==1);
                int y=82+j*60;
                var box=R(22,y,1024,53);
                bool disabled=blocked || !draft.Enabled(row);
                drawButton(batch,box,"",draft.Checked(row),disabled,true);
                bool hot=Over(box,disabled);
                var tint=hot?Highlight(box,Tint[0]):disabled?Tint[4]:Tint[0];
                Text(R(31,y+5,43,43),draft.Checked(row)?"[x]":disabled?"":"[ ]",tint);
                Text(R(83,y+5,411,43),PassageDisplay.Name(snapshot,row.Id),tint);
                Text(R(504,y+5,207,43),PassageDisplay.Hazard(row.Difficulty),hot?tint:PassageDisplay.Risk(row.Difficulty,Tint[0]));
                Text(R(721,y+5,181,43),draft.Badge(row),hot?tint:new Color(Tint[0].ToVector3()*.8f));
                Text(R(912,y+5,121,43),PassageDisplay.Distance(row.Metres),tint,centered:true);
                Tip(box,draft.Multi?"TipRoute":"TipVisit");
                if(Click(state,box,"basu-stop-"+index,disabled))
                {
                    if(!draft.Multi && view.Departure.Token>0 && (row.Id==PassageView.End || row.Has(StopState.Delivery)))
                    {
                        PrototypeGui.ContinueRoute(Helm,displayedContinue,()=>Go("Home"));
                        return;
                    }
                    Result(draft.Choose(Helm,view,row,()=>TacticalNetwork.RequestMode(Helm,1)));return;
                }
            }
            string? hint=draft.Pending?"Pending":view.Incomplete?"RouteLimit":
                blocked?snapshot.SyncNotice??"Unavailable":feedback.Length>0?feedback:draft.Notice(view);
            if(hint!=null)Text(R(24,507,1020,39),T(hint),NoticeColor);
            if(last>0)
            {
                if(Button(R(22,562,95,54),"◀","basu-prev",disabled:offset==0))offset--;
                if(Button(R(948,562,95,54),"▶","basu-next",disabled:offset==last))offset++;
            }
            if(!draft.Multi || draft.PickingFirst)return;
            if(FooterButton(R(132,562,357,54),T(draft.All?"ClearStops":"SelectStops"),"basu-check-all",blocked || !view.Stops.Any(PassageDisplay.Eligible)))draft.ToggleAll();
            if(FooterButton(R(506,562,425,54),T("SetCourse"),"basu-apply",blocked || draft.Count==0 || draft.OverLegacyLimit))
                Result(draft.Commit(Helm,view,options?.Options.Order==MissionOrder.Manual));
        }

        private void DrawMenu()
        {
            RefreshChange();
            if(page is "System" or "ControlAnalysis" or "ControlAnalysisDetails")ModSettingsNetwork.Poll();
            bool immersive=ModSettingsNetwork.ReadImmersiveCalibration()==true;
            if(!immersive && page is ("ControlAnalysis" or "ControlAnalysisDetails"))Go("System");
            if(page=="Missions" && snapshot.Passage is {} view){DrawStops(view);return;}
            if(page=="Missions")draft.WithoutView();
            string title=page switch {"Missions"=>"MissionRegister","Journal"=>"BoardJournal","Voyage"=>"BoardJournal","SilentWarning"=>"SilentWarning",_=>page};
            var screen=page=="Voyage"?TerminalScreen.JournalVoyage:Enum.Parse<TerminalScreen>(page);
            var parent=page switch
            {
                "SpeedMode" when speedShortcut=>TerminalScreen.Home,
                "Missions"=>Enum.Parse<TerminalScreen>(pickerParent),
                _=>TerminalScreens.Parent(screen)
            };
            bool homeShortcut=parent!=TerminalScreen.Home && page is not ("Missions" or "Voyage");
            Text(R(26,12,homeShortcut?575:807,54),T(title),Tint[0]);
            if(homeShortcut && FooterButton(R(612,12,213,50),T("ToHome"),"basu-home"))
            {
                Go("Home");
                return;
            }
            if(FooterButton(R(836,12,209,50),T(parent==TerminalScreen.Home?"ToHome":"Back"),"basu-back"))
            {
                Go(parent.ToString());
                return;
            }
            rows.Clear();
            var opt=options?.Options;
            switch(page)
            {
                case "ControlMode":
                    int[] modes=AutopilotScope.Carrier(Helm)!=null?[0,1,2,4,3]:[0,1,2,4];
                    foreach(int mode in modes)
                    {
                        if(mode==4 && snapshot.Passage==null)continue;
                        bool attached=mode==3 && Helm.ControlledSub?.DockedTo.Any()==true;
                        Add(ModeText(mode),()=>
                        {
                            if(mode is 2 or 4 && snapshot.Passage!=null){OpenStops(mode==2);return;}
                            if(mode==1 && snapshot.Passage?.Departure.Token>0)
                            {
                                PrototypeGui.ContinueRoute(Helm,displayedContinue,()=>Go("Home"));
                                return;
                            }
                            if(TacticalNetwork.Mode(Helm)==readout.Mode && TacticalNetwork.RequestMode(Helm,mode))Go("Home");
                            else { feedback="ModSettings.ChangeFailed"; refreshAt=0; }
                        },(readout.Mode==2 && snapshot.Passage?.Single==true?4:readout.Mode)==mode,Helm.DisableControls || snapshot.Stale || attached,attached?T("Status.Carrier.UndockFirst"):null);
                    }
                    break;
                case "Missions":
                    if(snapshot.Stale)Add(T(snapshot.SyncNotice??"Status.Connection.Unstable"));
                    else if(snapshot.Missions.Length==0)Add(T("NoMissions"));
                    var shownMissions=snapshot.Missions;
                    uint shownCatalogue=displayedCatalogue;
                    foreach(var mission in shownMissions)
                    {
                        var name=PrototypeRuntime.IsAuthority?GameMain.GameSession?.Missions.ElementAtOrDefault(mission.Id)?.Name.Value??mission.Name:mission.Name;
                        Add(TerminalText.Upper(name)+" · "+S(mission.State),()=>
                        {
                            if(mission.Selected && mission.State=="Ожидание подтверждения" ||
                               shownCatalogue==PrototypeRuntime.MissionCatalogueRevision() &&
                               PrototypeNetwork.TryRequestDisplayedMission(Helm,shownMissions,mission.Id))Go("Home");
                            else { feedback="MissionSelectionRejected";refreshAt=0; }
                        },
                            mission.Selected,snapshot.Stale || mission.State is "Подтверждено" or "Проваленное задание пропущено");
                    }
                    break;
                case "System":case "Navigation":case "Operations":case "InterfaceSettings":
                    TerminalScreens.Settings(screen,options,immersive,PrototypeRuntime.ControlAnalysisAvailable,
                        snapshot.Passage!=null,true,Mod.Settings.InterfaceHints,PassageDisplay.Finish,Setting);
                    break;
                case "ControlAnalysis":case "ControlAnalysisDetails":AnalysisRows(page=="ControlAnalysisDetails");break;
                case "EmergencyNavigation":
                    if(options==null)break;
                    if(TerminalScreens.DescentBlockReason(options) is {} blocked){Add(T(blocked));break;}
                    TerminalScreens.DescentSettings(options.Options,key=>Add(T(key),heading:true),Choice);
                    Add(TerminalText.Format("DescentResumeHint",T("Continue")));
                    break;
                case "SpeedMode":
                    Add(T("Silent"),()=>Go("SilentWarning"),opt?.Profile==FlightProfile.Silent,opt==null);
                    Choice(OptionKey.Profile,1,opt?.Profile==FlightProfile.Cruise,"Cruise");
                    Choice(OptionKey.Profile,2,opt?.Profile==FlightProfile.Full,"Full");break;
                case "SilentWarning":
                    foreach(string line in T("SilentBody").Split('\n'))Add(line);
                    Add(T("Confirm"),()=>Change(OptionKey.Profile,(int)FlightProfile.Silent),disabled:awaitingChange || opt==null);break;
                case "Docking":
                    Add(T("DockingMode"),heading:true);
                    Choice(OptionKey.Docking,0,opt?.Docking==DockingMode.Manual,"DockManual");
                    if(opt?.Docking==DockingMode.Delayed)
                        Add(T("DockDelayed"),()=>Change(OptionKey.Docking,(int)DockingMode.Delayed),true,awaitingChange,
                            editor:new(OptionKey.DockingDelay,opt.DockingDelay));
                    else Choice(OptionKey.Docking,1,false,"DockDelayed");
                    Choice(OptionKey.Docking,2,opt?.Docking==DockingMode.Immediate,"DockImmediate");
                    Add(T("MissionDocking"),heading:true);
                    if(options?.SupportsMissionDocking!=true){Add(T(options==null?OperatorNetwork.MissingSettingsNotice(Helm,snapshot):"Unavailable"));break;}
                    Choice(OptionKey.MissionDocking,(int)MissionDockingMode.WhenPossible,opt?.MissionDocking==MissionDockingMode.WhenPossible,"DockWhenPossible");
                    Choice(OptionKey.MissionDocking,(int)MissionDockingMode.ApproachOnly,opt?.MissionDocking==MissionDockingMode.ApproachOnly,"ApproachOnly");
                    break;
                case "IceProtocols":
                    if(opt?.Profile==FlightProfile.Silent){Add(T("IceProtocolsUnavailable"));break;}
                    Choice(OptionKey.IceProtocol,0,opt?.IceProtocol==IceProtocol.AvoidObstacles,"IceAvoidObstacles");
                    Choice(OptionKey.IceProtocol,1,opt?.IceProtocol==IceProtocol.ClearRoute,"IceClearRoute");
                    Choice(OptionKey.IceProtocol,2,opt?.IceProtocol==IceProtocol.ProactiveClearance,"IceProactiveClearance");break;
                case "MissionIce":
                    if(options==null){Add(T(OperatorNetwork.MissingSettingsNotice(Helm,snapshot)));break;}
                    if(TerminalScreens.MissionIceBlockReason(options) is {} reason){Add(T(reason));break;}
                    Choice(OptionKey.MissionIce,(int)MissionIceMode.ClearPath,opt?.MissionIce==MissionIceMode.ClearPath,"MissionIceClear");
                    Choice(OptionKey.MissionIce,(int)MissionIceMode.ApproachOnly,opt?.MissionIce==MissionIceMode.ApproachOnly,"MissionIceApproach");
                    break;
                case "Order":Choice(OptionKey.Order,0,opt?.Order==MissionOrder.Nearest,"Nearest");Choice(OptionKey.Order,1,opt?.Order==MissionOrder.Manual,"Manual");break;
                case "Discovery":
                    Choice(OptionKey.Discovery,0,opt?.Discovery==DiscoveryPolicy.Ask,"DiscoveryAsk");
                    Choice(OptionKey.Discovery,1,opt?.Discovery==DiscoveryPolicy.Add,"DiscoveryAdd");
                    Choice(OptionKey.Discovery,2,opt?.Discovery==DiscoveryPolicy.Ignore,"DiscoveryIgnore");break;
                case "Finish":
                    Choice(OptionKey.Finish,0,opt?.Finish==RouteFinish.Destination,PassageDisplay.Finish);
                    Choice(OptionKey.Finish,1,opt?.Finish==RouteFinish.Hold,"PositionHold");break;
                case "Approach":Choice(OptionKey.Approach,0,opt?.Approach==TargetApproach.Minimum,"Minimum");Choice(OptionKey.Approach,1,opt?.Approach==TargetApproach.KeepDistance,"KeepDistance");break;
                case "Resumption":
                    Choice(OptionKey.Resumption,0,opt?.Resumption==RouteResumption.Confirmation,"Confirmation");
                    Choice(OptionKey.Resumption,1,opt?.Resumption==RouteResumption.Automatic,"Automatic");
                    if(opt?.Resumption==RouteResumption.Automatic)Number(OptionKey.DepartureDelay,opt.DepartureDelay,"Delay");
                    break;
                case "Journal":case "Voyage":JournalRows();break;
            }
            // Both groups must remain visible together, including the delay editor.
            bool compact=page is "System" or "EmergencyNavigation" or "Docking";
            int visible=compact?8:6;
            int last=rows.Count==0?0:(rows.Count-1)/visible;
            offset=Math.Clamp(offset,0,last);
            int top=83,height=compact?51:65,pitch=compact?59:74;
            void Heading(string text)
            {
                if(top!=83)top+=8;
                var area=R(21,top,1024,height);
                float unit=area.Height*.76f/Math.Max(1,TerminalText.Font.MeasureString("M").Y);
                TerminalHeading.Draw(batch,area,text,unit,Tint[0]);
                top+=pitch;
            }
            var valueColor=new Color(Tint[0].ToVector3()*.8f);
            for(int i=0;i<visible && offset*visible+i<rows.Count;i++)
            {
                var entry=rows[offset*visible+i];
                if(entry.Heading){Heading(entry.Text);continue;}
                if(entry.Setting?.Group is {} group)Heading(T(group));
                var rect=R(21,top,1024,height);
                string id="basu-row-"+i;
                var choice=entry.Editor!=null?R(21,top,490,height):rect;
                bool highlighted=false;
                bool overChoice=Over(choice,entry.Disabled);
                if(entry.Editor is {} editor)
                {
                    var number=R(530,top+(height-45)/2,244,45);
                    var minus=R(790,top,120,height);
                    var plus=R(925,top,120,height);
                    highlighted=(entry.Selected.HasValue && overChoice) ||
                        Over(minus,AdjustmentDisabled(editor.Key,editor.Value-1)) ||
                        Over(plus,AdjustmentDisabled(editor.Key,editor.Value+1));
                    Text(number,"["+editor.Value+"]",highlighted?Highlight(number,Tint[0]):valueColor);
                    if(editor.Key==OptionKey.DockingDelay)Tip(number,"DockDelay");
                    if(Adjust(minus,editor.Key,editor.Value,-1) || Adjust(plus,editor.Key,editor.Value,1))return;
                }
                if(entry.Setting is {} setting)
                {
                    drawButton(batch,rect,"",false,entry.Disabled,true);
                    var tint=overChoice?Highlight(rect,Tint[0]):entry.Disabled?Tint[4]:Tint[0];
                    int y=top+(height-45)/2;
                    Text(R(39,y,setting.Value==null?985:474,45),entry.Text,tint);
                    if(setting.Value!=null)Text(R(530,y,499,45),T(setting.Value),overChoice?tint:valueColor);
                    if(Click(state,rect,id,entry.Disabled)){SelectSetting(setting);return;}
                    if(Mod.Settings.InterfaceHints && entry.Tooltip!=null)drawTip(batch,rect,entry.Tooltip);
                }
                else if(page=="Docking" && entry.Selected is bool selected)
                {
                    int width=entry.Editor!=null?490:1024;
                    if(Button(choice,"",id,selected,entry.Disabled)){entry.Action!();return;}
                    var tint=overChoice || highlighted?Highlight(choice,Tint[0]):entry.Disabled?Tint[4]:Tint[0];
                    Text(R(36,top+3,62,45),selected?"[x]":"[ ]",tint);
                    Text(R(110,top+3,width-105,45),entry.Text,tint);
                }
                else if(entry.Editor!=null)Text(R(39,top+10,474,45),entry.Text,highlighted?Highlight(choice,Tint[0]):Tint[1]);
                else if(page is "Journal" or "Voyage" or "ControlAnalysis" or "ControlAnalysisDetails")
                {
                    bool selectable=entry.Action!=null;
                    if(selectable)drawButton(batch,rect,"",false,false,true);
                    // Match a 34-unit information line, preserving the original row centre and click area.
                    var label=R(21,83+74*i,1024,34);
                    label.Y=rect.Center.Y-label.Height/2;
                    Text(label,entry.Text,selectable && overChoice?Highlight(rect,Tint[0]):selectable?Tint[0]:Tint[1],centered:selectable);
                    if(selectable && Click(state,rect,id)){entry.Action!();return;}
                }
                else if(entry.Action==null && !entry.Disabled)Text(rect,entry.Text,Tint[1]);
                else
                {
                    if(Button(rect,entry.Text,id,entry.Selected,entry.Disabled)){entry.Action?.Invoke();return;}
                    if(Mod.Settings.InterfaceHints && entry.Tooltip!=null)drawTip(batch,rect,entry.Tooltip);
                }
                top+=pitch;
            }
            if(page=="ControlAnalysis"){AnalysisActions();return;}
            if(last==0)
            {
                string? notice=page switch
                {
                    "ControlMode" when snapshot.Stale=>snapshot.SyncNotice??"Status.Connection.Unstable",
                    "Navigation" or "Operations" or "EmergencyNavigation" or "SpeedMode" or "Docking" or "Approach" or "Resumption" or "Order" or "Discovery" or "Finish" or "IceProtocols" or "InterfaceSettings" or "SilentWarning"
                        when options==null=>OperatorNetwork.MissingSettingsNotice(Helm,snapshot),
                    _=>null
                };
                if(notice!=null)Text(R(24,566,1006,46),T(notice),NoticeColor);
                else if(feedback.Length>0)Text(R(24,566,1006,46),T(feedback),feedback=="ModSettings.ChangeFailed"?AlertColor:Tint[1]);
                return;
            }
            if(Button(R(24,564,120,56),"◀","basu-prev",disabled:offset==0))offset--;
            Text(R(188,566,599,52),$"{offset+1} / {last+1}",Tint[1]);
            if(Button(R(900,564,130,56),"▶","basu-next",disabled:offset>=last))offset++;
        }
        private bool AdjustmentDisabled(OptionKey key,int next)=>awaitingChange || !OperatorOptions.IsSupported(key,next);
        private bool Adjust(Rectangle box,OptionKey key,int value,int delta)
        {
            bool disabled=AdjustmentDisabled(key,value+delta);
            if(!Button(box,delta>0?"+ 1":"− 1",delta>0?"basu-increase":"basu-decrease",disabled:disabled))return false;
            Change(key,value+delta);
            return true;
        }
        private void Number(OptionKey key,int value,string text)=>Add(T(text),editor:new(key,value));
        private void JournalRows()
        {
            if(journal==null || Timing.TotalTime>=journalAt)
            {
                journal=VoyageJournalNetwork.Read(Helm,page=="Voyage"?voyage:"");journalAt=Timing.TotalTime+.5;
            }
            if(journal.Pending){Add(T("AnalysisSync"));return;}
            if(journal.StoragePending)Add(T("JournalStoragePending"));
            if(page=="Voyage")
            {
                foreach(var e in journal.Events)
                {
                    var parts=e.Message.Split('|',2);
                    Add(TimeSpan.FromSeconds(e.Seconds).ToString(@"hh\:mm\:ss")+"   "+string.Join(": ",parts.Select(Translate)));
                }
            }
            else foreach(var v in journal.Headers)
            {
                Add(Translate(v.Start)+" → "+Translate(v.End)+"   "+v.Started.ToLocalTime().ToString("g")+"   "+
                    TimeSpan.FromSeconds(v.Duration).ToString(@"hh\:mm\:ss"),()=>{voyage=v.Id;Go("Voyage");});
            }
            if(rows.Count==0)Add(T("JournalEmpty"));
        }
        private static string Translate(string text)=>TerminalCatalog.Default.Has(text)?T(text):S(text);
    }
}
