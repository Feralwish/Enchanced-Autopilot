using Barotrauma;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace EnhancedAutopilot;

public static partial class PrototypeGui
{
    private sealed partial class Terminal
    {
        private PassageView? lastPlan;
        private string arrivalText="—";
        private readonly PassageDisplay draft=new();
        private readonly GUIButton destinationLink,speedLink,selectStops,addStop,skipStop;
        private readonly GUITextBlock askLine;
        private readonly GUICustomComponent legPanel;
        private bool speedShortcut;
        private TerminalScreen pickerParent;
        private int promptId;
        private string stopSignature="";
        private readonly List<(GUITextBlock Label,int Grade)> columnColors=new();
        private readonly Dictionary<int,GUITextBlock> distances=new();
        private StopInfo[]? displayedStops;
        private uint draftCatalogue;
        private double answerUntil;
        private void UpdatePassageHome(ConsoleSnapshot current,string protocol,bool ready,bool planning,string text)
        {
            bool main=screen==TerminalScreen.Home;
            if(main)arrivalText=PassageDisplay.Arrival(current);
            destinationLink.Visible=speedLink.Visible=legPanel.Visible=main;
            destinationLink.Enabled=ready && !helm.DisableControls && !current.Stale;
            speedLink.Enabled=ready;
            modeLink.ToolTip=PassageDisplay.Tip("TipMode");
            destinationLink.ToolTip=PassageDisplay.Tip("TipDestination");
            speedLink.ToolTip=PassageDisplay.Tip("TipSpeed");
            destinationLink.Text="> "+TerminalText.Get("Destination")+": ["+PassageDisplay.Goal(current,CurrentMode()==1)+"]";
            speedLink.Text="> "+TerminalText.Get("SpeedMode")+": ["+protocol+"]";
            status.Text=planning?PlanningText(current):RichString.Rich("> "+TerminalText.Get("SystemState")+": "+text);
            maneuverLine.Visible=main && !planning;
            extraStatus.Visible=maneuverLine.Visible && !string.IsNullOrWhiteSpace(current.Status);
            if(maneuverLine.Visible)maneuverLine.Text="> "+TerminalText.Get("HelmManeuver")+": "+PassageDisplay.Motion(lastPlan);
            if(extraStatus.Visible)extraStatus.Text=RichString.Rich("> "+TerminalText.State(current.Status));
            var pending=main?PassageDisplay.Question(helm,current):null;
            askLine.Visible=addStop.Visible=skipStop.Visible=pending!=null;
            if(pending is {} point)
            {
                promptId=point.Id;
                int count=lastPlan!.Stops.Count(s=>s.Has(StopState.Pending|StopState.Available));
                askLine.Text="> "+TerminalText.Get("PointNew")+(count>1?" (1/"+count+")":"")+": "+
                    PassageDisplay.Name(current,point.Id)+"  "+PassageDisplay.Distance(point.Metres)+
                    (point.Difficulty>0?"  "+PassageDisplay.Hazard(point.Difficulty):"");
                addStop.Text="["+TerminalText.Get("PointAdd")+"]";
                skipStop.Text="["+TerminalText.Get("PointSkip")+"]";
                addStop.Enabled=skipStop.Enabled=ready && !helm.DisableControls && Timing.TotalTime>=answerUntil;
            }
        }
        private void Answer(bool yes)
        {
            if(lastPlan!=null && PrototypeNetwork.SubmitPassage(helm,lastPlan,yes?PassageAction.Include:PassageAction.Ignore,promptId))
            { answerUntil=Timing.TotalTime+.6;addStop.Enabled=skipStop.Enabled=false; }
        }
        private int LayoutPassage(int width,int row,int gap,out int left)
        {
            int side=Math.Min(width/3,Math.Max(width*28/100,(int)(TerminalText.Font.MeasureString(TerminalText.Get("Eta")+": ~00:00").X*terminalScale)+3*gap));
            left=Math.Max(1,width-side-gap);
            int y=0;
            foreach(var link in new[]{modeLink,destinationLink,speedLink})
            {
                int h=TextHeight(link.Text.Value,left);
                PlaceControl(link,0,y,left,h);
                y+=h;
            }
            void StatusLine(GUITextBlock line,int width)
            {
                if(!line.Visible)return;
                int height=TextHeight(line.Text.SanitizedValue,width);
                line.TextAlignment=Alignment.Left;
                PlaceControl(line,0,y,width,height);
                y+=height;
            }
            StatusLine(status,left);
            StatusLine(maneuverLine,left);
            StatusLine(extraStatus,left);
            y=Math.Max(y,5*row);
            PlaceControl(legPanel,left+gap,0,side,y);
            if(askLine.Visible)
            {
                width=left;
                y+=gap;
                int h=TextHeight(askLine.Text.SanitizedValue,width);
                PlaceControl(askLine,0,y,width,h);
                y+=h;
                int skip=Math.Min(width/2,LinkWidth(skipStop)+gap);
                PlaceControl(skipStop,0,y,skip,row);
                PlaceControl(addStop,skip+gap,y,width-skip-gap,row);
                y+=row;
            }
            return y;
        }
        // Draw in the stationary frame. The scrolling body clips children to its
        // padded viewport, so it cannot draw a rule that reaches both borders.
        private void DrawLegRule(SpriteBatch batch,GUICustomComponent panel)
        {
            if(!statusViewport.Visible || !legPanel.Visible || screen!=TerminalScreen.Home)return;
            int x=legPanel.Rect.Left, top=topRule.Rect.Bottom, h=bottomRule.Rect.Top-top;
            if(h>0 && x>panel.Rect.Left && x<panel.Rect.Right)
                GUI.DrawRectangle(batch,new Rectangle(x,top,topRule.Rect.Height,h),Parse(Mod.Settings.ConsoleColor)*.65f,isFilled:true);
        }
        private void DrawLeg(SpriteBatch batch,GUICustomComponent panel)
        {
            var r=panel.Rect;
            if(r.Width<30 || r.Height<20)return;
            var tint=Parse(Mod.Settings.ConsoleColor);
            var font=TerminalText.Font;
            int row=InfoRowHeight,gap=Math.Max(4,r.Width/16),w=r.Width-2*gap,x=r.Left+gap;
            void Line(string s,int y)
            {
                float scale=Math.Min(terminalScale,w/Math.Max(1,font.MeasureString(s).X));
                font.DrawString(batch,s,new Vector2(x,y),tint,0,Vector2.Zero,scale,SpriteEffects.None,0);
            }
            int progress=lastPlan?.Percent??-1;
            Line("> "+TerminalText.Get("RouteState")+"  "+(progress<0?"—":progress+"%"),r.Top);
            int cells=Math.Clamp(w/9,8,28);
            for(int j=0;j<cells;j++)
            {
                int a=j*w/cells,b=(j+1)*w/cells;
                GUI.DrawRectangle(batch,new Rectangle(x+a,r.Top+row+row/6,Math.Max(1,b-a-2),Math.Max(1,row/2)),
                    tint*(progress>0 && j*100<progress*cells?1:.22f),isFilled:true);
            }
            Line(TerminalText.Get("LegDistance")+": "+PassageDisplay.Distance(lastPlan?.Metres??-1),r.Top+row*5/2);
            Line(TerminalText.Get("Eta")+": "+arrivalText,r.Top+row*7/2);
        }

        private void OpenStops(bool multi)
        {
            pickerParent=screen;
            draft.Open(helm,lastPlan,multi);
            draftCatalogue=displayedCatalogue;
            stopSignature="";
            missionRegister=default;
            Navigate(TerminalScreen.Missions);
        }
        private void ApplyDraft()
        {
            if(lastPlan!=null)AfterChoice(draft.Commit(helm,lastPlan,OperatorControl.Read(helm)?.Options.Order==MissionOrder.Manual));
        }
        private void AfterChoice(bool? result)
        {
            if(result==true)Navigate(TerminalScreen.Home);
            else if(result==false)missionRequestRejectedUntil=Timing.TotalTime+3;
        }
        private void UpdateStops(ConsoleSnapshot current,bool ready)
        {
            // Both renderers own the same list. Replacing legacy rows invalidates
            // their cached signature even when the next v7 frame is unchanged.
            missionRegister=default;
            var view=lastPlan!;
            if(draft.Refresh(helm,view)){Navigate(TerminalScreen.Home);return;}
            if(draft.Rebased){missionRequestRejectedUntil=Timing.TotalTime+3;draft.Rebased=false;}
            register.Visible=selectStops.Visible=draft.Multi && !draft.PickingFirst;
            selectStops.Text="["+TerminalText.Get(draft.All?"ClearStops":"SelectStops")+"]";
            // The server catalogue counter belongs to its process. Compare local generations only with local generations.
            if(draftCatalogue!=displayedCatalogue)
            {
                draftCatalogue=displayedCatalogue;
                stopSignature="";
            }
            bool enabled=!draft.Pending && ready && !current.Stale && !helm.DisableControls && draft.CanEdit(view);
            register.Enabled=enabled && draft.Count>0 && !draft.OverLegacyLimit;
            selectStops.Enabled=enabled && view.Stops.Any(PassageDisplay.Eligible);
            int width=missions.Content.Rect.Width;
            string signature=$"{draft.Version}/{width}/{TerminalText.FontRevision}/{terminalScale}/{enabled}/{draft.Pending}/{Timing.TotalTime<missionRequestRejectedUntil}/{CurrentMode()}";
            if(signature==stopSignature)
            {
                if(!ReferenceEquals(displayedStops,view.Stops))
                {
                    displayedStops=view.Stops;
                    foreach(var s in view.Stops)
                        if(distances.TryGetValue(s.Id,out var cell))cell.Text=PassageDisplay.Distance(s.Metres);
                    if(distances.TryGetValue(PassageView.End,out var endCell))endCell.Text=PassageDisplay.Distance(view.EndDistance);
                }
                return;
            }
            displayedStops=view.Stops;distances.Clear();
            stopSignature=signature;
            ClearRows(missions);columnColors.Clear();
            GUIFrame Row(int height)=>new TerminalRow(missions,height);
            void Heading(string s)=>Label(Row(InfoRowHeight+ChromePadding).RectTransform,0,0,1,1,"> "+s).TextAlignment=Alignment.TopLeft;
            Heading(TerminalText.Get(draft.Title));
            if(draft.Pending)Heading(TerminalText.Get("Pending"));
            else if(view.Incomplete)Heading(TerminalText.Get("RouteLimit"));
            else if(!enabled)Heading(TerminalText.Get(connectionNotice??"Unavailable"));
            else if(Timing.TotalTime<missionRequestRejectedUntil)Heading(TerminalText.Get(PassageDisplay.Refusal(view)));
            else if(draft.Notice(view) is {} notice)Heading(TerminalText.Get(notice));
            int Measure(string s)=>(int)Math.Ceiling(TerminalText.Font.MeasureString(s).X*terminalScale)+GUI.IntScale(8);
            int mark=Measure("[x]"),badge=Math.Max(Measure(TerminalText.Get("PointCurrent")),Measure(TerminalText.Get("PointNew")));
            int risk=Measure(PassageDisplay.Hazard(3)),distance=Measure(PassageDisplay.Distance(10000));
            bool compact=width<mark+risk+distance+badge+Measure("MMMMMMMMMMMM");
            int nameWidth=Math.Max(1,width-mark-distance-(compact?0:risk+badge));
            int rowCount=draft.RowCount(view);
            if(rowCount==0 && enabled)Heading(TerminalText.Get("NoStops"));
            bool direct=CurrentMode()==1;
            for(int index=0;index<rowCount;index++)
            {
                var row=draft.RowAt(view,index,direct);
                if(draft.PickingFirst && !draft.Enabled(row))continue;
                string name=PassageDisplay.Name(current,row.Id),tag=draft.Badge(row),hazard=PassageDisplay.Hazard(row.Difficulty);
                int h=TextHeight(name,nameWidth);
                int total=h+(compact && (tag!=""||hazard!="")?InfoRowHeight:0);
                var button=Link(Row(total).RectTransform,0,0,1,1,"",()=>
                {
                    if(lastPlan==null || !view.Matches(lastPlan) || !view.SameRows(lastPlan) ||
                        draftCatalogue!=PrototypeRuntime.MissionCatalogueRevision())return;
                    if(!draft.Multi && lastPlan.Departure.Token>0 && (row.Id==PassageView.End || row.Has(StopState.Delivery)))
                    {
                        ContinueRoute(helm,displayedContinue,()=>Navigate(TerminalScreen.Home));
                        return;
                    }
                    AfterChoice(draft.Choose(helm,lastPlan,row,()=>{SelectMode(1);return screen==TerminalScreen.Home;}));
                });
                button.Enabled=enabled && draft.Enabled(row);
                button.ToolTip=PassageDisplay.Tip(draft.Multi?"TipRoute":"TipVisit");
                void Cell(string s,int x,int w,int grade=0,bool lower=false,bool right=false)
                {
                    if(s.Length==0)return;
                    var text=Label(button.RectTransform,0,0,1,1,s);
                    text.Wrap=x==mark && !lower;
                    text.TextAlignment=right?Alignment.Right:Alignment.Left;
                    PlaceControl(text,x,lower?h:0,w,lower?InfoRowHeight:h);
                    if(right)distances[row.Id]=text;
                    if(grade!=0)columnColors.Add((text,grade));
                }
                Cell(draft.Checked(row)?"[x]":draft.Enabled(row)?"[ ]":"",0,mark);
                Cell(name,mark,nameWidth);
                Cell(hazard,compact?mark:mark+nameWidth,risk,row.Difficulty,compact);
                Cell(tag,compact?mark+risk:width-distance-badge,badge,-1,compact);
                Cell(PassageDisplay.Distance(row.Metres),width-distance,distance,0,false,true);
            }
        }
        private void TintStops(Color tint)
        {
            if(askLine.Visible)ApplyTextTint(askLine,Parse(Mod.Settings.WarningColor));
            if(missions.Visible && lastPlan!=null)
                foreach(var (label,grade) in columnColors)
                    ApplyTextTint(label,grade<0?new Color(tint.ToVector3()*.8f):PassageDisplay.Risk(grade,tint));
        }
    }
}
