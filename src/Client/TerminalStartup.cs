using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Runtime.CompilerServices;

namespace EnhancedAutopilot;

public static partial class PrototypeGui
{
    private sealed partial class Terminal
    {
        // Display cues at 30 Hz, independent of the simulation and render rates.
        private int bootHealth;
        private const int StartupRate=30;
        private static readonly (string Key,int Start,int End)[] StartCues = PassageDisplay.StartCues;
        private static readonly double RevealStart=(StartCues[^1].End+12)/(double)StartupRate;
        private const double RevealDuration=0.15;
        private static readonly double StartupDuration=RevealStart+RevealDuration;
        private float homeReveal;
        private StartupCopy? startupCopy;
        private sealed class StartupCopy(GUIFont font,int revision)
        {
            public readonly int Revision=revision;
            public readonly string Heading="> "+TerminalText.Get("BootHeading");
            public readonly string Loading="["+TerminalText.Get("BootLoading")+"]";
            public readonly string Limited="["+TerminalText.Get("BootLimited")+"]";
            public readonly string Fault="["+TerminalText.Get("BootFault")+"]";
            public readonly string Success="["+TerminalText.Get("BootSuccess")+"]";
            public readonly (string Label,float Width)[] Rows=StartCues.Select(c=>
            {
                string label=TerminalText.Get(c.Key);
                return (label,font.MeasureString(label).X);
            }).ToArray();
        }

        private void DrawStartup(SpriteBatch batch,GUICustomComponent display)
        {
            if (double.IsNaN(bootStarted) || folded || !helm.HasPower) return;
            int f=(int)Math.Max(0,(Timing.TotalTime-bootStarted)*StartupRate);
            var area=display.Rect;
            if(area.Width<80 || area.Height<48)return;
            var tint=Parse(Mod.Settings.ConsoleColor);
            // The HUD can queue newly visible controls after the startup layer for one frame.
            // Keep the live page and the scan in the same draw call until control is handed back.
            if(homeReveal>0)interior.DrawManually(batch,alsoChildren:true);
            int scanY=area.Y+(int)Math.Round(area.Height*homeReveal);
            if(scanY>=area.Bottom)return;
            GUI.DrawRectangle(batch,new Rectangle(area.X,scanY,area.Width,area.Bottom-scanY),
                homeReveal>0 ? Color.Black : Color.Black*.82f,isFilled:true);
            void Fill(int x,int y,int width,int height,float level)
            {
                if(width>0 && height>0)
                    GUI.DrawRectangle(batch,new Rectangle(x,y,width,height),tint*level,isFilled:true);
            }
            var font=TerminalText.Font;
            if(startupCopy==null || startupCopy.Revision!=TerminalText.FontRevision)
                startupCopy=new StartupCopy(font,TerminalText.FontRevision);
            var copy=startupCopy;
            void Text(string s,int x,int y,float scale,float ink) =>
                font.DrawString(batch,s,new Vector2(x,y),tint*ink,0,Vector2.Zero,scale,SpriteEffects.None,0);

            float em=Math.Max(1,font.MeasureString("M").Y);
            int left=area.X+area.Width/24;
            float available=area.Width*.91f;
            float widest=copy.Rows.Max(r=>r.Width);
            float tail=Math.Max(Math.Max(font.MeasureString(copy.Loading).X,font.MeasureString(copy.Success).X),Math.Max(font.MeasureString(copy.Limited).X,font.MeasureString(copy.Fault).X));
            // Fit the completed list, leaving a blank line after the heading and at each edge.
            const float lineSpacing=1.1f;
            const int firstRow=2;
            float blockHeight=1+(firstRow+copy.Rows.Length-1)*lineSpacing;
            float scale=Math.Min(area.Height/((blockHeight+2*lineSpacing)*em),available/Math.Max(1,
                Math.Max(font.MeasureString(copy.Heading).X,widest+tail+em*4)));
            float height=em*scale;
            int top=area.Y+(int)Math.Round((area.Height-blockHeight*height)/2);
            int indent=(int)Math.Ceiling(height*1.12f);
            int stateX=left+(int)Math.Min(available-tail*scale-height,
                Math.Max(available*.51f,widest*scale+indent+height));
            float Remaining(int y)=>homeReveal<=0 ? 1 : Math.Clamp((y-scanY)/height,0,1);
            Text(copy.Heading,left,top,scale,.87f*Remaining(top));
            for(int i=0;i<StartCues.Length && f>=StartCues[i].Start;i++)
            {
                var (label,labelWidth)=copy.Rows[i];
                int age=f-StartCues[i].Start;
                bool ready=f>=StartCues[i].End;
                int y=top+(int)Math.Round((i+firstRow)*lineSpacing*height);
                float ink=Remaining(y);
                if(ink<=0)continue;
                if(!ready)Text(">",left,y,scale,ink);
                Text(label,left+indent,y,scale,(ready ? .68f : 1)*ink);
                int pitch=Math.Max(4,(int)(height*.52f));
                for(int x=stateX-pitch;x>left+indent+labelWidth*scale+pitch/2;x-=pitch)
                    Fill(x,y+(int)(height*.69f),Math.Max(1,pitch/6),1,(ready ? .27f : .52f)*ink);
                var verdict=((bootHealth>>(2*i))&3) switch {0=>copy.Success,1=>copy.Limited,_=>copy.Fault};
                Text(ready?verdict:copy.Loading,stateX,y,scale,(ready ? .81f : 1)*ink);
                if(!ready && age%12<9)
                    Fill(stateX+(int)(tail*scale+height*.3f),y+(int)(height*.17f),(int)(height*.44f),(int)(height*.72f),.95f);
            }
            if(homeReveal>0)
            {
                int trail=Math.Min(scanY-area.Y,Math.Max(2,area.Height/45));
                for(int i=1;i<=trail;i++)
                    Fill(area.X,scanY-i,area.Width,1,.16f*(trail-i+1)/trail);
                Fill(area.X,scanY,area.Width,1,.76f);
            }
        }
    }
}
