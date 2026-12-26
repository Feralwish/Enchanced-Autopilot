using Barotrauma;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace EnhancedAutopilot;

internal static class TerminalFeedback
{
    internal static int Inset(int row)=>Math.Max(1,row/12);
    internal static Color Press(Color fill)=>new(fill.ToVector3()*.65f);
    internal static Color Ink(Color fill)=>fill.R*299+fill.G*587+fill.B*114>=97000 ? Color.Black : Color.White;
}

// One measuring and drawing path for both skins. The pitch stays fixed for the
// whole page, even when the translated heading uses proportional glyphs.
internal static class TerminalHeading
{
    internal static void Draw(SpriteBatch batch,Rectangle area,string title,float scale,Color tint)
    {
        if(area.Width<=0 || area.Height<=0)return;
        var font=TerminalText.Font;
        var size=font.MeasureString(title);
        if(size.X<=0 || size.Y<=0)return;
        scale=Math.Min(scale,area.Height/size.Y);
        var strip=TerminalLayout.Strip(area.Width,font.MeasureString("0").X*scale,size.X*scale);
        scale=Math.Min(scale,strip.TextWidth/size.X);
        var center=area.Center.Y;
        var origin=new Vector2(area.Left+(strip.Width-size.X*scale)*.5f,center-size.Y*scale*.5f);
        font.DrawString(batch,title,origin,new Color(tint.ToVector3()*.8f),0,Vector2.Zero,scale,SpriteEffects.None,0);
        float pitch=strip.Width/(float)TerminalLayout.GroupCells;
        int w=Math.Max(1,(int)MathF.Round(pitch*.7f)),h=Math.Max(1,(int)MathF.Round(pitch*.1f));
        var dash=new Color(tint.ToVector3()*.5f);
        for(int i=0;i<strip.Dashes;i++)
        {
            int dx=(int)MathF.Round((i+.5f)*pitch-w*.5f);
            GUI.DrawRectangle(batch,new Rectangle(area.Left+dx,center-h/2,w,h),dash,isFilled:true);
            GUI.DrawRectangle(batch,new Rectangle(area.Left+strip.Width-dx-w,center-h/2,w,h),dash,isFilled:true);
        }
    }
}

public static partial class PrototypeGui
{
    private sealed partial class Terminal
    {
        // Leave the native scroll bar and layout intact. A row outside the
        // viewport must be excluded from input and rendering together.
        private sealed class TerminalRow : GUIFrame
        {
            private readonly GUIListBox list;
            private readonly int following;
            internal TerminalRow(GUIListBox list,int height,int following=0)
                : base(new RectTransform(new Vector2(1,0),list.Content.RectTransform)
                    {MinSize=new Point(0,height),MaxSize=new Point(int.MaxValue,height)},style:null)
            {
                this.list=list;
                this.following=following;
                Color=Color.Transparent;
                CanBeFocused=false;
            }
            internal bool InView
            {
                get
                {
                    var viewport=list.Content.Rect;
                    return TerminalLayout.WholeRow(Rect.Y-viewport.Y,Rect.Height,viewport.Height,following);
                }
            }
            public override void AddToGUIUpdateList(bool ignoreChildren=false,int order=0)
            {
                if(InView)base.AddToGUIUpdateList(ignoreChildren,order);
            }
            public override void DrawManually(SpriteBatch spriteBatch,bool alsoChildren=false,bool recursive=true)
            {
                if(InView)base.DrawManually(spriteBatch,alsoChildren,recursive);
            }
        }

        private sealed class TerminalList : GUIListBox
        {
            private float previous;
            internal TerminalList(RectTransform area):base(area,style:null)
            {
                Padding=Vector4.Zero;
                Spacing=0;
                SmoothScroll=false;
                PlaySoundOnSelect=false;
                MakeTransparent(this);
                MakeTransparent(ContentBackground);
                // Keep the game's wheel, hit box and drag handling. Only the
                // track and thumb are drawn by the terminal.
                foreach(var part in ScrollBar.GetAllChildren().Prepend(ScrollBar))
                {
                    MakeTransparent(part);
                    part.DisabledColor=Color.Transparent;
                }
                ScrollBar.Bar.PlaySoundOnSelect=false;
            }
            public override void Draw(SpriteBatch batch)
            {
                base.Draw(batch);
                if(!Visible || !ScrollBarVisible || BarSize>=1)return;
                var area=ScrollBar.Rect;
                if(area.Width<=0 || area.Height<=0)return;
                bool hot=GUIScrollBar.DraggingBar==ScrollBar || GUI.IsMouseOn(ScrollBar);
                int width=Math.Clamp(GUI.IntScale(hot?4:2.5f),1,area.Width);
                int height=Math.Clamp((int)MathF.Round(area.Height*BarSize),1,area.Height);
                var strip=new Rectangle(area.Center.X-width/2,area.Y,width,area.Height);
                var tint=Parse(Mod.Settings.ConsoleColor).ToVector3();
                GUI.DrawRectangle(batch,strip,new Color(tint*.12f),isFilled:true);
                strip.Y+=(int)MathF.Round((area.Height-height)*Math.Clamp(BarScroll,0,1));
                strip.Height=height;
                GUI.DrawRectangle(batch,strip,new Color(tint*(hot?.8f:.36f)),isFilled:true);
            }
            public override void AddToGUIUpdateList(bool ignoreChildren=false,int order=0)
            {
                // Wheel movement in the game is fractional. Advance to an
                // actual boundary, including the gaps and multi-line entries.
                float scroll=BarScroll;
                int range=(int)TotalSize-Content.Rect.Height;
                if(GUIScrollBar.DraggingBar==ScrollBar){base.AddToGUIUpdateList(ignoreChildren,order);return;}
                if(Visible && range>0 && scroll!=previous && scroll>0 && scroll<1)
                {
                    int target=(int)MathF.Round(scroll*range),start=0;
                    foreach(var child in Content.Children)
                    {
                        if(!child.Visible)continue;
                        int end=start+child.Rect.Height;
                        if(end>=target)
                        {
                            if(child.Rect.Height>Content.Rect.Height)break;
                            int offset=scroll>previous ? end : start;
                            if(target==end && scroll<previous && (int)(previous*range)>end)offset=end;
                            BarScroll=offset>=range ? 1f : (offset+.01f)/range;
                            break;
                        }
                        start=end;
                    }
                }
                previous=BarScroll;
                base.AddToGUIUpdateList(ignoreChildren,order);
            }
        }

        private GUIButton? delayChoice;

        private static void SetFill(GUIComponent component,Color fill)
        {
            component.Color=component.HoverColor=component.SelectedColor=component.PressedColor=fill;
        }

        // All text belonging to a native button receives its state, including
        // markers, current values, route cells and the extra journal columns.
        private void Feedback(Color tint)
        {
            var ink=TerminalFeedback.Ink(tint);
            int padding=TerminalFeedback.Inset(InfoRowHeight);
            foreach(var button in links)
            {
                if(button==foldButton)continue;
                bool active=!powerMasked && button.Enabled && button.CanBeFocused && button.CanBeSelected;
                var fill=button==dockingAction || button==resume ? button.TextColor : tint;
                button.HoverColor=active?fill:Color.Transparent;
                button.PressedColor=active?TerminalFeedback.Press(fill):Color.Transparent;
                button.Frame.DisabledColor=Color.Transparent;
                var r=button.Rect;
                int inset=Math.Min(r.Height/4,padding);
                if(r.Width>0 && r.Height>2*inset)PlaceControl(button.Frame,0,inset,r.Width,r.Height-2*inset);
            }
            foreach(var label in panelText!)
            {
                if(label.Parent is not GUIButton button || button.HoverColor.A==0)continue;
                var foreground=button==dockingAction || button==resume ? TerminalFeedback.Ink(button.HoverColor) : ink;
                label.HoverTextColor=label.HoverSelectedTextColor=foreground;
                label.PressedTextColor=TerminalFeedback.Ink(button.PressedColor);
            }
            if(menu.Visible && (delayInput??volumeInput) is {} input)
            {
                // A sibling editor owns its clicks. Its parent button must not
                // submit another mode change when the user places the caret.
                var choice=delayChoice;
                var row=input.Parent;
                bool available=!powerMasked && write.Enabled && (choice==null || choice.Enabled);
                input.Enabled=available;
                bool overInput=GUI.IsMouseOn(input);
                bool overChoice=choice!=null && GUI.IsMouseOn(choice);
                bool on=available && (input.Selected || overInput || overChoice);
                bool down=on && (overInput || overChoice) && PlayerInput.PrimaryMouseButtonHeld();
                var fill=down?TerminalFeedback.Press(tint):tint;
                var foreground=on?TerminalFeedback.Ink(fill):tint;
                if(choice!=null)
                {
                    // Carry the highlight across the field and the space
                    // between it and the caption, including keyboard focus.
                    choice.Color=choice.SelectedColor=on?fill:Color.Transparent;
                }
                else SetFill(row,on?fill:Color.Transparent);
                if(on)
                {
                    foreach(var label in panelText!)
                        if(label.Parent==row || choice!=null && label.Parent==choice)ApplyTextTint(label,foreground);
                }
                input.TextColor=foreground;
                ApplyTextTint(input.TextBlock,foreground);
                input.CaretColor=foreground;
                input.SelectionColor=foreground*.35f;
            }
            if(settings.Visible)
            {
                // The digits are themselves the colour preview, so keep them
                // in their exact RGB colour and mark focus on the field edge.
                foreach(var field in colorInputs)
                {
                    bool focus=!powerMasked && field.Enabled && (field.Selected || GUI.IsMouseOn(field));
                    field.Frame.OutlineColor=focus?tint:Color.Transparent;
                    field.CaretColor=tint;
                }
            }
        }

        private void Group(string key)
        {
            string title=TerminalText.Get(key);
            var row=new TerminalRow(menu,InfoRowHeight,InfoRowHeight){UserData=key};
            _=new GUICustomComponent(new RectTransform(Vector2.One,row.RectTransform),
                (batch,part)=>TerminalHeading.Draw(batch,part.Rect,title,terminalScale,Parse(Mod.Settings.ConsoleColor)))
                {CanBeFocused=false};
        }
    }
}
