using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace EnhancedAutopilot;

internal static partial class TacticalUi
{
    internal static void ReleaseBindings()
    {
        // Reset must restore the current page before dropping the accessors.
        try { Reset(); }
        finally
        {
            drawButton=null!; measureLabel=null!; drawLabel=null!; click=null!;
            pressSound=null!; readPage=null!; setPage=null!; setPicker=null!;
            hasAlert=null!; sonarText=null!; drawTip=null!; drawAlert=null!;
            depth=null!; bearing=null!; navigationBearing=null!; canDock=null!; guardDock=null!;
        }
    }

    // Tactical 2.0's four existing page numbers are also used by its background
    // spectrum/hydrophone updates. Give our page a new value and keep those updates.
    private const int BasuPage = 4;
    private static readonly int[] TabOrder = { 0, BasuPage, 1, 2, 3 };
    private static readonly string[] TabKeys = { "nav", "status", "spectrum", "hydrophone" };
    private static readonly string[] TabFallbacks = { "NAV", "STATUS", "SPECTRUM", "HYDROPHONE" };
    private static readonly string[] TabClicks = { "rightpage-nav", "rightpage-status", "rightpage-spectrum", "rightpage-hydrophone", "basu-tab" };
    private static readonly ConditionalWeakTable<object, Screen> Screens = new();
    private sealed record DrawFailure(double At);
    private static readonly ConditionalWeakTable<object, DrawFailure> Failures = new();
    private static readonly string[] PaletteFields = {
        "RightScreenText","RightScreenCaption","RightScreenOutline","RightScreenFill",
        "RightScreenGreyText","RightScreenGreyBorder","RightScreenGreyFill"
    };
    private static Action<SpriteBatch, Rectangle, string, bool, bool, bool> drawButton = null!;
    private static Func<string,Vector2> measureLabel = null!;
    private static Action<SpriteBatch,Vector2,string,Color,float> drawLabel = null!;
    private static Func<object, Rectangle, string, bool, bool> click = null!;
    private static Action<float> pressSound = null!;
    private static Func<object, int> readPage = null!;
    private static Action<object, int> setPage = null!;
    private static Action<object, bool> setPicker = null!;
    private static Func<object, int, bool> hasAlert = null!;
    private static Func<string, string, string> sonarText = null!;
    private static Action<SpriteBatch, Rectangle, string> drawTip = null!;
    private static Action<SpriteBatch, Vector2, int, Color> drawAlert = null!;
    private static Func<Submarine, float> depth = null!;
    private static Func<object, float> bearing = null!;
    private static Func<Vector2,float> navigationBearing = null!;
    private static Func<Item,bool> canDock = null!;
    private static Func<Item,bool,Action,bool> guardDock = null!;

    private static readonly Color[] Tint = new Color[7];
    private static readonly Color AlertColor = new(255,74,58);
    private static readonly Color NoticeColor = new(255,176,32);

    internal static void Install(Harmony harmony, Type tacticalUiType)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        MethodInfo Method(string name, int count = -1) => tacticalUiType.GetMethods(flags)
            .Single(m => m.Name == name && (count < 0 || m.GetParameters().Length == count));
        Type state = tacticalUiType.GetNestedType("TerminalState", BindingFlags.NonPublic)
            ?? throw new MissingMemberException("Tactical Sonar TerminalState");
        var page = AccessTools.Field(state,"RightPage");
        readPage = Getter<int>(page);
        setPage = Setter<int>(page);
        setPicker = Setter<bool>(AccessTools.Field(state,"DestinationPickerOpen"));
        bearing = Getter<float>(AccessTools.Field(state,"NavigationTargetBearingDegrees"));

        canDock=Method("IsDockingAvailable",1).CreateDelegate<Func<Item,bool>>();
        guardDock=Method("PassVanillaDockingGuards",3).CreateDelegate<Func<Item,bool,Action,bool>>();

        drawButton = Method("DrawRightScreenButton").CreateDelegate<Action<SpriteBatch, Rectangle, string, bool, bool, bool>>();
        measureLabel = Method("MeasureOswaldString",1).CreateDelegate<Func<string,Vector2>>();
        drawLabel = Method("DrawOswaldStringScaled",5).CreateDelegate<Action<SpriteBatch,Vector2,string,Color,float>>();
        click = Adapter<Func<object, Rectangle, string, bool, bool>>(Method("ConsumeVanillaButtonClick",4));
        pressSound = Method("PlayEnhancedButtonPressSoundAtCursor").CreateDelegate<Action<float>>();
        hasAlert = Adapter<Func<object,int,bool>>(Method("HasRightScreenAlert"));
        drawTip = Method("DrawHoverTooltip").CreateDelegate<Action<SpriteBatch,Rectangle,string>>();
        drawAlert = Method("DrawFilledCircle").CreateDelegate<Action<SpriteBatch,Vector2,int,Color>>();
        sonarText = AccessTools.Method(tacticalUiType.Assembly.GetType("EnhancedSonar.EnhancedSonarText",true), "Get",
            new[]{typeof(string),typeof(string)}).CreateDelegate<Func<string,string,string>>();
        depth = Method("GetDepthMeters",1).CreateDelegate<Func<Submarine,float>>();
        navigationBearing = Method("GetNavigationBearingDegrees",1).CreateDelegate<Func<Vector2,float>>();
        for (int i = 0; i < PaletteFields.Length; i++)
            Tint[i] = (Color)(AccessTools.Field(tacticalUiType, PaletteFields[i])?.GetValue(null)
                ?? throw new MissingFieldException(tacticalUiType.FullName, PaletteFields[i]));
        HarmonyMethod Patch(string name) => new(typeof(TacticalUi),name);
        harmony.Patch(Method("DrawRightScreen"),prefix:Patch(nameof(Prepare)));
        harmony.Patch(Method("DrawRightScreenTabs"),prefix:Patch(nameof(Tabs)));
    }

    internal static void Reset()
    {
        foreach (var pair in Screens)RestorePage(pair.Key);
        Screens.Clear();
        Failures.Clear();
    }

    private static void RestorePage(object state)
    {
        try { if(readPage(state)==BasuPage)setPage(state,0); }
        catch(Exception error){ Mod.Log("Tactical Sonar restore page: "+error.Message); }
    }

    // These prefixes run inside a third-party draw call. A broken theme or
    // renderer must not strand an unknown page index or interrupt other helms.
    private static void Suspend(object state,Exception error)
    {
        Screens.Remove(state);
        Failures.AddOrUpdate(state,new(Timing.TotalTime));
        RestorePage(state);
        Mod.Log("Tactical Sonar panel suspended: "+error);
    }

    // Bind private third-party types once. No object[] boxing or Invoke per UI row.
    private static T Adapter<T>(MethodInfo m) where T:Delegate
    {
        var p=typeof(T).GetMethod("Invoke")!.GetParameters().Select(x=>Expression.Parameter(x.ParameterType)).ToArray();
        var call=Expression.Call(m,m.GetParameters().Select((x,i)=>Expression.Convert(p[i],x.ParameterType)));
        return Expression.Lambda<T>(call,p).Compile();
    }
    private static Func<object,T> Getter<T>(FieldInfo f)
    {
        var obj=Expression.Parameter(typeof(object));
        var field=Expression.Field(Expression.Convert(obj,f.DeclaringType!),f);
        return Expression.Lambda<Func<object,T>>(Expression.Convert(field,typeof(T)),obj).Compile();
    }
    private static Action<object,T> Setter<T>(FieldInfo f)
    {
        var obj=Expression.Parameter(typeof(object)); var value=Expression.Parameter(typeof(T));
        var field=Expression.Field(Expression.Convert(obj,f.DeclaringType!),f);
        return Expression.Lambda<Action<object,T>>(Expression.Assign(field,Expression.Convert(value,f.FieldType)),obj,value).Compile();
    }
    private static void Prepare(Rectangle monitor,float layoutScale,object state,Item item,Submarine sub)
    {
        if(state==null)return;
        if(Failures.TryGetValue(state,out var failure))
        {
            if(Timing.TotalTime-failure.At is >=0 and <5)return;
            Failures.Remove(state);
        }
        try { Bind(monitor,layoutScale,state,item,sub); }
        catch(Exception error){ Suspend(state,error); }
    }

    private static void Bind(Rectangle monitor,float layoutScale,object state,Item item,Submarine sub)
    {
        var helm=Mod.Active?TacticalBridge.GetHelm(item):null;
        if(helm==null || TerminalBinding.LinkedDisplay(item))
        {
            if(readPage(state)==BasuPage)setPage(state,0);
            Screens.Remove(state);
            return;
        }
        if(Screens.TryGetValue(state,out var previous) && (!previous.Binding.Matches(helm) || previous.Sub!=sub))
            Screens.Remove(state);
        var screen=Screens.GetOrCreateValue(state);
        screen.Helm=helm; screen.Binding=new(helm); screen.Sub=sub; screen.Scale=layoutScale;
        screen.Body=Rect(monitor,layoutScale,1286,201,1067,661);
        screen.Strip=Rect(monitor,layoutScale,1286,862,1067,64);
    }
    private static Rectangle Rect(Rectangle origin,float scale,int x,int y,int w,int h)=>
        new(origin.X+(int)Math.Round(x*scale),origin.Y+(int)Math.Round(y*scale),
            Math.Max(1,(int)Math.Round(w*scale)),Math.Max(1,(int)Math.Round(h*scale)));
    private static bool Tabs(SpriteBatch spriteBatch,object state,bool hydrophoneAvailable,double now)
    {
        if(state==null || !Mod.Active || !Screens.TryGetValue(state,out var screen))return true;
        try
        {
            if(!screen.Binding.Matches(screen.Helm))
            {
                Screens.Remove(state);
                RestorePage(state);
                return true;
            }
            return DrawTabs(spriteBatch,state,screen,hydrophoneAvailable,now);
        }
        catch(Exception error)
        {
            Suspend(state,error);
            return true;
        }
    }

    private static bool DrawTabs(SpriteBatch spriteBatch,object state,Screen screen,bool hydrophoneAvailable,double now)
    {
        if(readPage(state)==BasuPage)screen.Draw(spriteBatch,state);
        Rectangle strip=screen.Strip;
        int gap=Math.Max(2,(int)Math.Round(8*screen.Scale)), w=(strip.Width-gap*6)/5;
        for(int i=0;i<TabOrder.Length;i++)
        {
            int id=TabOrder[i];
            var tab=new Rectangle(strip.X+gap+i*(w+gap),strip.Y+gap,w,Math.Max(1,strip.Height-gap*2));
            bool disabled=id==3&&!hydrophoneAvailable,selected=readPage(state)==id;
            string text=id==BasuPage?Brand:sonarText("rightscreen.tab."+TabKeys[id],TabFallbacks[id]);
            drawButton(spriteBatch,tab,text,selected,disabled,true);
            if(disabled)drawTip(spriteBatch,tab,sonarText("tooltip.hydrophone.requires_spw","Soundproof Walls 2.0"));
            if(id!=BasuPage && !disabled && !selected && (now*1.6)%1<.6 && hasAlert(state,id))
            {
                int radius=Math.Max(2,(int)Math.Round(5*screen.Scale));
                drawAlert(spriteBatch,new Vector2(tab.Right-radius-2,tab.Top+radius+2),radius,
                    id==1?AlertColor:NoticeColor);
            }
            if(!Click(state,tab,TabClicks[id],disabled))continue;
            setPage(state,id); setPicker(state,false);
        }
        return false;
    }
    private static string Brand=>TerminalText.Language=="ru"?"БАСУ":"BASU";
    private static bool Click(object state,Rectangle rect,string name,bool disabled=false)
    {
        if(!click(state,rect,name,disabled) || disabled)return false;
        pressSound(1);return true;
    }
}
