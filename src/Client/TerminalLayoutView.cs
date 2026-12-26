using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace EnhancedAutopilot;

public static partial class PrototypeGui
{
    private sealed partial class Terminal
    {
        private TerminalLayoutInput? layoutInput;
        private TerminalLayoutPlan layoutPlan;
        private readonly List<TerminalBounds> lowerPanels=new();
        private Point lastWindowOffset;
        private bool windowDragged;
        private int InfoRowHeight=>TerminalLayout.RowHeight(GUI.Scale,TerminalText.Font.MeasureString("M").Y*terminalScale);
        private static int ChromePadding=>TerminalLayout.GroupGap(GUI.Scale);
        private int TextHeight(string text,int width)
        {
            var wrapped=ToolBox.WrapText((LocalizedString)text,Math.Max(1,width),TerminalText.Font,terminalScale);
            return Math.Max(InfoRowHeight,(int)Math.Ceiling(TerminalText.Font.MeasureString(wrapped).Y*terminalScale)+2);
        }
        private static GUIFrame CreateRule(RectTransform parent)
        {
            var rule=new GUIFrame(new RectTransform(Vector2.Zero,parent),style:null)
                {CanBeFocused=false,Color=Color.Transparent};
            _=new GUICustomComponent(new RectTransform(Vector2.One,rule.RectTransform),(batch,line)=>
                GUI.DrawRectangle(batch,line.Rect,Parse(Mod.Settings.ConsoleColor)*.65f,isFilled:true))
                {CanBeFocused=false};
            return rule;
        }

        private static void PlaceControl(GUIComponent component,int x,int y,int width,int height)
        {
            var transform=component.RectTransform;
            PlaceTopLeft(transform);
            transform.RelativeOffset=Vector2.Zero;
            transform.AbsoluteOffset=new Point(x,y);
            ResizeIfChanged(transform,new Point(Math.Max(1,width),Math.Max(1,height)));
        }

        private int LinkWidth(GUIButton button)=>Math.Max(1,
            (int)Math.Ceiling(TerminalText.Font.MeasureString(button.Text.Value).X*terminalScale)+GUI.IntScale(4));

        private void LayoutConsoleChrome()
        {
            int width=interior.Rect.Width, height=interior.Rect.Height;
            int row=InfoRowHeight;
            int rule=Math.Max(1,GUI.IntScale(1)),gap=GUI.IntScale(4);
            int padding=ChromePadding;
            int topLine=row+padding*2;
            int bottom=height-row-padding*2-rule;
            int footerY=bottom+rule+padding;
            PlaceControl(topRule,0,topLine,width,rule);
            PlaceControl(bottomRule,0,bottom,width,rule);
            PlaceControl(title,0,padding,width,row);
            PlaceControl(back,0,padding,Math.Min(width/2,LinkWidth(back)),row);
            int homeWidth=Math.Min(width/2,LinkWidth(home));
            PlaceControl(home,width-homeWidth,padding,homeWidth,row);
            int configWidth=Math.Min(width/3,LinkWidth(config));
            PlaceControl(config,(width-configWidth)/2,footerY,configWidth,row);
            int journalWidth=Math.Min((width-configWidth)/2-gap,LinkWidth(journal));
            PlaceControl(journal,width-journalWidth,footerY,journalWidth,row);
            PlaceControl(selectStops,0,footerY,Math.Min(width/2-gap,LinkWidth(selectStops)),row);
            int registerWidth=Math.Min(width/2-gap,LinkWidth(register));
            PlaceControl(register,width-registerWidth,footerY,registerWidth,row);
            int writeWidth=Math.Min(width/2,LinkWidth(write));
            PlaceControl(write,width-writeWidth,footerY,writeWidth,row);
            int analysisWidth=Math.Min(Math.Max(1,(width-gap)/2),LinkWidth(analysisRepeat));
            PlaceControl(analysisRepeat,0,footerY,analysisWidth,row);
            int detailsWidth=Math.Min(Math.Max(1,width-analysisWidth-gap),LinkWidth(analysisDetails));
            PlaceControl(analysisDetails,width-detailsWidth,footerY,detailsWidth,row);
            // The highlight already has its own vertical inset. Count it once
            // so that the first and last painted rows have the same clearance.
            int margin=Math.Max(1,padding-TerminalFeedback.Inset(row));
            int bodyY=topLine+rule+margin;
            int bodyHeight=Math.Max(1,bottom-bodyY-margin);
            foreach(var content in new GUIComponent[]{menu,settings,missions,statusViewport})
                PlaceControl(content,0,bodyY,width,bodyHeight);

            int contentWidth=Math.Max(1,statusViewport.Content.Rect.Width);
            int y=LayoutPassage(contentWidth,row,padding,out int actionWidth);
            foreach(var action in new GUIComponent[]{departureTimer,resume,iceFire})
            {
                if(!action.Visible)continue;
                PlaceControl(action,0,y,actionWidth,row);
                y+=row;
            }
            y+=padding;
            // LayoutPassage has already measured every child in pixels. Resizing
            // them proportionally here breaks the pitch when a font or line changes.
            var measured=new Point(contentWidth,y);
            if(homeContent.Rect.Size!=measured)
                homeContent.RectTransform.Resize(measured,resizeChildren:false);

            var headerSize=new Point(settings.Content.Rect.Width,row+padding);
            colorHeading.TextAlignment=Alignment.TopLeft;
            colorHeading.RectTransform.MinSize=colorHeading.RectTransform.MaxSize=headerSize;
            ResizeIfChanged(colorHeading.RectTransform,headerSize);
            for(int i=0;i<colorRows.Length;i++)
            {
                int inputWidth=(int)Math.Ceiling(TerminalText.Font.MeasureString("[#FFFFFF]").X*terminalScale)+gap;
                int labelWidth=(int)Math.Ceiling(TerminalText.Font.MeasureString(colorLabels[i].Text.SanitizedValue).X*terminalScale)+gap;
                bool inline=labelWidth+inputWidth<=settings.Content.Rect.Width;
                var size=new Point(settings.Content.Rect.Width,inline?row:row*2);
                colorRows[i].RectTransform.MinSize=colorRows[i].RectTransform.MaxSize=size;
                ResizeIfChanged(colorRows[i].RectTransform,size);
                PlaceControl(colorLabels[i],0,0,Math.Min(size.X,labelWidth),row);
                PlaceControl(colorInputs[i],inline?labelWidth:0,inline?0:row,inputWidth,row);
            }
            colorResult.RectTransform.MinSize=new Point(0,row);
        }
        private static void ResizeIfChanged(RectTransform transform,Point size)
        {
            if(transform.Rect.Size!=size)transform.Resize(size);
        }
        private static void PlaceTopLeft(RectTransform transform)
        {
            if(transform.Anchor!=Anchor.TopLeft || transform.Pivot!=Pivot.TopLeft || transform.ScreenSpaceOffset!=Point.Zero)
                transform.SetPosition(Anchor.TopLeft);
        }
        private void Layout()
        {
            // Reserve the right two thirds of the screen, above the inventory.
            // Native item frames otherwise constrain the new console to a small legacy footprint.
            var root = helm.GuiFrame.RectTransform;
            if (!originals.Any(s => ReferenceEquals(s.Transform, root))) originals.Add(new TransformState(root));
            root.ScaleBasis = ScaleBasis.Normal;
            PlaceTopLeft(root);
            root.RelativeOffset = Vector2.Zero;
            var input=new TerminalLayoutInput(GameMain.GraphicsWidth,GameMain.GraphicsHeight,
                GUI.IntScale(20),GUI.IntScale(8),TerminalText.Font.MeasureString("M").Y,GUI.IntScale(4));
            if(layoutInput!=input)
            {
                layoutPlan=TerminalLayout.Calculate(input);
                layoutInput=input;
            }
            var plan=layoutPlan;
            var targetSize=new Point(plan.Root.Width,plan.Root.Height);
            ResizeIfChanged(root,targetSize);
            root.AbsoluteOffset=new Point(plan.Root.X-(root.Parent?.Rect.X ?? 0),plan.Root.Y-(root.Parent?.Rect.Y ?? 0));
            var content=TerminalLayout.Content(plan.Console.Width,plan.Console.Height,GUI.IntScale(20),GUI.IntScale(8),TerminalText.Font.MeasureString("M").Y);
            LayoutWindow(plan,content);
            ResizeIfChanged(interior.RectTransform,new Point(content.Bounds.Width,content.Bounds.Height));
            interior.RectTransform.RelativeOffset=Vector2.Zero;
            interior.RectTransform.AbsoluteOffset=new Point(content.Bounds.X,content.Bounds.Y);
            terminalScale=content.TextScale;
            var sonar = helm.Item.GetComponent<Sonar>();
            var positionedSonar = sonar?.sonarView != null ? sonar : null;
            if (!ReferenceEquals(overlapSonar, positionedSonar))
            {
                if (overlapSonar != null && nativeOverlap.Remove(overlapSonar, out bool priorOverlap))
                    overlapSonar.AllowUIOverlap = priorOverlap;
                overlapSonar = positionedSonar;
            }
            OwnOverlap(helm);
            if (positionedSonar != null) OwnOverlap(positionedSonar);
            if (sonar != null && sonar.sonarView != null)
            {
                sonarControl = sonar.controlContainer; sonarView = sonar.sonarView;
                PositionAbsolute(sonarView, NativeRectangle(plan.Sonar));
                PositionAbsolute(sonarControl, NativeRectangle(plan.SonarControls));
            }
            PositionAbsolute(helm.steerArea, NativeRectangle(plan.Sonar));
            PositionAbsolute(helm.ControlContainer, NativeRectangle(plan.SteeringControls));
            PositionTelemetry();
            helm.levelStartTickBox.Visible = helm.levelEndTickBox.Visible = false;
            // Keep native manual/autopilot and holding controls, without the two vacant rows.
            CompactControl(helm.steeringModeSwitch.Parent, 0, 0, 1, .58f);
            CompactControl(helm.maintainPosTickBox.Parent?.Parent, .125f, .65f, .75f, .32f);
            var holdTransform = helm.maintainPosTickBox.RectTransform;
            Remember(holdTransform);
            holdTransform.MinSize = Point.Zero;
            holdTransform.MaxSize = new Point(int.MaxValue, int.MaxValue);
            holdTransform.SetPosition(Anchor.Center);
            holdTransform.RelativeOffset = Vector2.Zero;
            holdTransform.AbsoluteOffset = Point.Zero;
            ResizeIfChanged(holdTransform, holdTransform.Parent.Rect.Size);
            var holdLabel = helm.maintainPosTickBox.TextBlock;
            Remember(holdLabel.RectTransform);
            holdLabel.Wrap = true;
            holdLabel.AutoScaleHorizontal = holdLabel.AutoScaleVertical = true;
            holdLabel.RectTransform.MinSize = Point.Zero;
            holdLabel.RectTransform.MaxSize = new Point(int.MaxValue, int.MaxValue);
            int holdWidth = Math.Max(1, helm.maintainPosTickBox.Rect.Right - holdLabel.Rect.Left - GUI.IntScale(5));
            ResizeIfChanged(holdLabel.RectTransform, new Point(holdWidth, Math.Max(1, helm.maintainPosTickBox.Rect.Height)));
            foreach (var outer in new[] { sonarControl, helm.ControlContainer, helm.statusContainer, helm.dockingContainer })
            {
                var padded = outer?.Children.OfType<GUIFrame>().FirstOrDefault();
                if (padded == null) continue;
                if (!originals.Any(s => ReferenceEquals(s.Transform, padded.RectTransform))) originals.Add(new TransformState(padded.RectTransform));
                var size = outer!.Rect.Size - GUIStyle.ItemFrameMargin;
                if (padded.Rect.Size != size) padded.RectTransform.Resize(size);
            }
            FitTelemetryCaptions();
        }
        // Steering normalizes these labels before the terminal resizes the panel.
        // Native wrapping can then split a single word across several lines.
        private sealed class TelemetryCaption(GUITextBlock label)
        {
            internal readonly GUITextBlock Label=label;
            internal readonly Vector4 Padding=label.Padding;
            internal readonly float Scale=label.TextScale;
            private (Point Size,string Text,object? Font,bool Wrap) measured;

            internal bool Changed()
            {
                string text=Label.Text.SanitizedValue;
                var current=(Label.Rect.Size,text,(object?)Label.Font.GetFontForStr(text),Label.Wrap);
                if(measured==current)return false;
                measured=current;
                return true;
            }
            internal float Fit()
            {
                float widest=0;
                if(Label.Wrap)
                {
                    foreach(var word in measured.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries))
                        widest=Math.Max(widest,Label.Font.MeasureString(word).X);
                }
                else widest=Label.Font.MeasureString(measured.Text).X;

                // Right-aligned labels can borrow their leading inset without
                // moving the column next to the units. Keep a pixel for rounding.
                var padding=Padding;
                float width=measured.Size.X-padding.Z-1;
                padding.X=Math.Clamp(width-MathF.Ceiling(widest*Scale),0,Math.Max(0,Padding.X));
                if(Label.Padding!=padding)Label.Padding=padding;
                Label.TextScale=Math.Min(Scale,Math.Max(1,width-padding.X)/Math.Max(1,widest));
                float height=Math.Max(1,measured.Size.Y-padding.Y-padding.W);
                return Math.Min(Label.TextScale,height/Math.Max(1,Label.TextSize.Y));
            }
            internal void Restore()
            {
                if(Label.Padding!=Padding)Label.Padding=Padding;
                Label.TextScale=Scale;
            }
        }
        private TelemetryCaption[]? telemetryCaptions;
        private void FitTelemetryCaptions()
        {
            telemetryCaptions??=helm.statusContainer.GetAllChildren().OfType<GUITextBlock>()
                .Where(t=>t.TextGetter==null && t.TextAlignment==Alignment.CenterRight)
                .Select(t=>new TelemetryCaption(t)).ToArray();
            bool changed=false;
            foreach(var caption in telemetryCaptions)changed|=caption.Changed();
            if(!changed)return;
            float scale=float.MaxValue;
            foreach(var caption in telemetryCaptions)scale=Math.Min(scale,caption.Fit());
            foreach(var caption in telemetryCaptions)caption.Label.TextScale=scale;
        }
        private static Rectangle NativeRectangle(TerminalBounds b)=>new(b.X,b.Y,b.Width,b.Height);
        private void ToggleFold()
        {
            folded=!folded;
            if(folded)
            {
                foreach(var input in colorInputs)input.Deselect();
                delayInput?.Deselect();
                volumeInput?.Deselect();
                interior.RemoveFromGUIUpdateList();
                helm.statusContainer.RemoveFromGUIUpdateList();
                dockingAction.RemoveFromGUIUpdateList();
            }
            Update();
        }

        private int ClearAdjacentPanels(TerminalLayoutPlan plan,int width,int height,int previousOffset)
        {
            lowerPanels.Clear();
            int gap=GUI.IntScale(4);
            foreach(var component in helm.Item.ActiveHUDs)
            {
                if(component is Steering or Sonar or Repairable or ConnectionPanel ||
                    component.GuiFrame is not {Visible:true} panel || panel==frame || panel==helm.GuiFrame)continue;
                var r=panel.Rect;
                if(r.Width<=0 || r.Height<=0 || r.Bottom<=plan.Console.Y-gap ||
                    r.Y>=plan.Console.Y+height+gap || r.Right<=0 || r.Left>=GameMain.GraphicsWidth ||
                    (r.Width>=GameMain.GraphicsWidth*.9f && r.Height>=GameMain.GraphicsHeight*.9f))continue;
                lowerPanels.Add(new(r.X,r.Y,r.Width,r.Height));
            }
            return TerminalLayout.FreeStripOffset(plan,GameMain.GraphicsWidth,gap,lowerPanels,folded?width:null,previousOffset);
        }

        private void LayoutWindow(TerminalLayoutPlan plan,TerminalContentLayout content)
        {
            var t=frame.RectTransform;
            int header=folded?Math.Max(GUI.IntScale(28),InfoRowHeight+GUI.IntScale(6)):content.Bounds.Y;
            int width=folded?Math.Min(plan.Console.Width,GUI.IntScale(180)):plan.Console.Width;
            int height=folded?header:plan.Console.Height;
            // ScreenSpaceOffset belongs to the native drag handle. AbsoluteOffset anchors
            // the default position independently, including after a HUD scale change.
            if(t.Anchor!=Anchor.TopLeft||t.Pivot!=Pivot.TopLeft)t.SetPosition(Anchor.TopLeft);
            t.ScaleBasis=ScaleBasis.Normal;
            t.RelativeOffset=Vector2.Zero;
            t.AbsoluteOffset=new Point(plan.Console.X,plan.Console.Y)-t.Parent.Rect.Location;
            ResizeIfChanged(t,new Point(width,height));
            int areaWidth=GameMain.GraphicsWidth-(folded?0:plan.Telemetry.Width);
            windowHandle.DragArea=new Rectangle(0,0,areaWidth,GameMain.GraphicsHeight);
            var offset=t.ScreenSpaceOffset;
            if(offset!=lastWindowOffset)windowDragged=true;
            if(!windowDragged)offset=new Point(ClearAdjacentPanels(plan,width,height,offset.X),0);
            var (dx,dy)=TerminalLayout.ClampWindowOffset(plan.Console,offset.X,offset.Y,width,height,areaWidth,GameMain.GraphicsHeight);
            t.ScreenSpaceOffset=lastWindowOffset=new Point(dx,dy);
            int buttonWidth=Math.Max(header,GUI.IntScale(32));
            PlaceControl(windowHandle,0,0,width-buttonWidth,header);
            PlaceControl(foldButton,width-buttonWidth,0,buttonWidth,header);
            foldButton.ToolTip=TerminalText.Get(folded?"ExpandWindow":"CollapseWindow");
            foldedTitle.Visible=folded;
            foldedTitle.Text=TerminalText.Get("WindowName");
            foldedTitle.Font=TerminalText.Font;
            foldedTitle.TextScale=content.TextScale;
            var tint=Parse(Mod.Settings.ConsoleColor);
            ApplyTextTint(foldedTitle,tint);
        }

        private void DrawFoldButton(SpriteBatch batch,GUICustomComponent icon)
        {
            if(windowControls==null || windowControls.IsDisposed)
            {
                using var stream=typeof(PrototypeGui).Assembly.GetManifestResourceStream("EnhancedAutopilot.WindowControls.png")
                    ?? throw new InvalidOperationException("Missing terminal window controls texture.");
                windowControls=Texture2D.FromStream(batch.GraphicsDevice,stream);
            }
            const int width=24,height=18;
            var bounds=icon.Rect;
            float scale=Math.Min(GUI.IntScale(height)/(float)height,
                Math.Min(bounds.Width/(float)width,bounds.Height/(float)height));
            int w=Math.Max(1,(int)Math.Round(width*scale)),h=Math.Max(1,(int)Math.Round(height*scale));
            var destination=new Rectangle(bounds.X+(bounds.Width-w)/2,bounds.Y+(bounds.Height-h)/2,w,h);
            bool pressed=foldButton.State==GUIComponent.ComponentState.Pressed;
            var source=new Rectangle(folded?width:0,pressed?height:0,width,height);
            batch.Draw(windowControls,destination,source,Color.White);
        }

        private void PositionTelemetry()
        {
            var rect=NativeRectangle(layoutPlan.Telemetry);
            rect.Location+=frame.RectTransform.ScreenSpaceOffset;
            PositionAbsolute(helm.statusContainer,rect);
            PositionAbsolute(helm.dockingContainer,rect);
        }
        private void OwnOverlap(ItemComponent component)
        {
            // Native SetHUDLayout must not run its overlap solver over this manually
            // positioned geometry. Capture the original once, including GUI recreation.
            nativeOverlap.TryAdd(component, component.AllowUIOverlap);
            component.AllowUIOverlap = true;
        }
        private void Remember(RectTransform transform)
        {
            if (!originals.Any(state => ReferenceEquals(state.Transform, transform))) originals.Add(new TransformState(transform));
        }
        private void CompactControl(GUIComponent? component, float x, float y, float width, float height)
        {
            if (component?.RectTransform.Parent == null) return;
            var transform = component.RectTransform;
            Remember(transform); PlaceTopLeft(transform);
            transform.RelativeOffset = new Vector2(x, y);
            transform.AbsoluteOffset = Point.Zero;
            var parent = transform.Parent.Rect.Size;
            ResizeIfChanged(transform, new Point((int)(parent.X * width), (int)(parent.Y * height)));
        }
        private void PositionAbsolute(GUIComponent component, Rectangle bounds)
        {
            var transform = component.RectTransform;
            if (transform.Parent == null) return;
            if (!ReferenceEquals(component, frame)) Remember(transform);
            transform.ScaleBasis = ScaleBasis.Normal;
            PlaceTopLeft(transform);
            transform.RelativeOffset = Vector2.Zero;
            ResizeIfChanged(transform, bounds.Size);
            transform.AbsoluteOffset = bounds.Location - transform.Parent.Rect.Location;
        }
    }
}
