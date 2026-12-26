namespace EnhancedAutopilot;

// Pure geometry, with no dependency on native GUI objects or navigation state.
internal readonly record struct TerminalBounds(int X,int Y,int Width,int Height)
{
    internal int Right=>X+Width;
    internal int Bottom=>Y+Height;
}
internal readonly record struct TerminalLayoutPlan(TerminalBounds Root,TerminalBounds Console,TerminalBounds Telemetry,
    TerminalBounds Sonar,TerminalBounds SonarControls,TerminalBounds SteeringControls);
internal readonly record struct TerminalContentLayout(TerminalBounds Bounds,float TextScale);
internal readonly record struct TerminalLayoutInput(int Width,int Height,int SidePadding,int BottomPadding,float GlyphHeight,int Gap);

internal static class TerminalLayout
{
    // At 2560×1440 / 90% HUD Barotrauma's GUI.Scale is 1.2.
    internal const int GroupCells=36;
    internal static int RowHeight(float scale,float textHeight) =>
        Math.Max((int)MathF.Round(24*scale/1.2f),(int)MathF.Ceiling(textHeight)+2);
    internal static int GroupGap(float scale)=>Math.Max(1,(int)MathF.Round(8*scale/1.2f));

    internal static (int Width,int TextWidth,int Dashes) Strip(int available,float cell,float text)
    {
        int width=Math.Clamp((int)MathF.Round(GroupCells*cell),1,Math.Max(1,available));
        // Reserve a space and three dashes per side even on narrow panels.
        int max=Math.Max(1,width-2*(int)MathF.Round(width*4f/GroupCells));
        int title=Math.Clamp((int)MathF.Round(text),1,max);
        int dashes=Math.Max(3,(int)MathF.Floor((width-title)*.5f*GroupCells/width+.001f)-1);
        return (width,title,dashes);
    }

    internal static bool WholeRow(int y,int height,int viewport,int following=0)
    {
        if(height>viewport)return y<viewport && y+height>0;
        int need=height+following<=viewport ? height+following : height;
        return y>=0 && y+need<=viewport;
    }

    // Keep the console and telemetry together in the lower strip. Outside
    // this strip we would cover the sonar, helm controls or inventory.
    internal static int FreeStripOffset(TerminalLayoutPlan plan,int screenWidth,int gap,
        List<TerminalBounds> panels,int? foldedWidth=null,int previousOffset=0)
    {
        var console=plan.Console;
        int right=foldedWidth.HasValue ? console.X+foldedWidth.Value : plan.Telemetry.Right;
        int limit=(int)(screenWidth*.89f);
        // Keep the handle under the cursor after folding, unless an adjacent
        // panel covers it. An explicit drag bypasses this solver entirely.
        int preferred=foldedWidth.HasValue ? Math.Clamp(previousOffset,-console.X,Math.Max(-console.X,limit-right)) : 0;
        if(panels.Count==0)return preferred;
        bool Fits(int dx)
        {
            if(console.X+dx<0 || right+dx>limit)return false;
            foreach(var p in panels)
                if(console.X+dx<p.Right+gap && right+dx>p.X-gap)return false;
            return true;
        }
        if(Fits(preferred))return preferred;
        int best=preferred;
        void Try(int dx)
        {
            if((best==preferred || Math.Abs(dx-preferred)<Math.Abs(best-preferred)) && Fits(dx))best=dx;
        }
        foreach(var p in panels)
        {
            Try(p.X-gap-right);
            Try(p.Right+gap-console.X);
        }
        return best;
    }

    internal static (int X,int Y) ClampWindowOffset(TerminalBounds console,int dx,int dy,
        int width,int height,int dragWidth,int dragHeight)
    {
        int x=Math.Clamp(console.X+dx,0,Math.Max(0,dragWidth-width));
        int y=Math.Clamp(console.Y+dy,0,Math.Max(0,dragHeight-height));
        return (x-console.X,y-console.Y);
    }

    internal static TerminalLayoutPlan Calculate(int width,int height)
        => Calculate(new(width,height,0,0,0,0));

    internal static TerminalLayoutPlan Calculate(TerminalLayoutInput input)
    {
        var (width,height,padding,bottom,glyph,gap)=input;
        if(width<=0 || height<=0)throw new ArgumentOutOfRangeException(nameof(width));
        if(padding<0 || bottom<0 || gap<0 || !float.IsFinite(glyph) || glyph<0)
            throw new ArgumentOutOfRangeException(nameof(input));
        var root=new TerminalBounds((int)(width*.32f),(int)(height*.10f),(int)(width*.66f),(int)(height*.76f));
        int statsWidth=(int)(width*.15f);
        // Keep the approved anchors, but reserve enough space for eight text rows
        // at 75% font size before resorting to the existing page scrollbars.
        // The bottom-right character HUD occupies the last 11% on small screens.
        // Extra console width must not grow into that slot.
        int consoleWidth=Math.Min((int)(width*.89f)-root.X-statsWidth,
            Math.Max((int)(width*.375f),glyph>0 ? 525+padding*2 : 0));
        int consoleHeight=Math.Max((int)(height*.225f),(int)Math.Ceiling(glyph*8*.75f)+padding+bottom);
        int lowerBottom=(int)(height*.69f)+(int)(height*.225f);
        consoleHeight=Math.Min(consoleHeight,(int)(height*.35f));
        var console=new TerminalBounds(root.X,lowerBottom-consoleHeight,consoleWidth,consoleHeight);
        var telemetry=new TerminalBounds(console.Right,console.Y,statsWidth,console.Height);
        TerminalBounds Panel(float x,float y,float w,float h,bool square=false)
        {
            int px=root.X+(int)(root.Width*x),py=root.Y+(int)(root.Height*y);
            int pw=(int)(root.Width*w),ph=Math.Min((int)(root.Height*h),console.Y-gap-py);
            if(square)pw=ph=Math.Min(pw,ph);
            return new(px,py,Math.Max(1,pw),Math.Max(1,ph));
        }
        var sonar=Panel(.04f,-.05f,.52f,.77f,true);
        var sonarControls=Panel(.59f,-.04f,.24f,.31f);
        var steering=Panel(.59f,.28f,.24f,.23f);
        // A very tall HUD can shorten the upper belt. Keep the two control
        // panels disjoint instead of allowing independent clamping to overlap.
        if(sonarControls.Bottom+gap>steering.Y)
            sonarControls=sonarControls with { Height=Math.Max(1,steering.Y-gap-sonarControls.Y) };
        return new(root,console,telemetry,sonar,sonarControls,steering);
    }
    internal static TerminalContentLayout Content(int width,int height,int minSideTop,int minBottom,float glyphHeight)
    {
        int side=Math.Max(minSideTop,width/32),top=Math.Max(minSideTop,height/10),bottom=Math.Max(minBottom,width/70);
        var bounds=new TerminalBounds(side,top,width-side*2,height-top-bottom);
        float scale=Math.Min(1f,Math.Min(bounds.Width/700f,bounds.Height/Math.Max(1f,glyphHeight*8f)));
        return new(bounds,scale);
    }
}
