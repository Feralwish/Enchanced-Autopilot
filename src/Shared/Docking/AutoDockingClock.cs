namespace EnhancedAutopilot.Prototype;

// Continuous physical readiness is required; an interrupted count never resumes.
internal sealed class AutoDockingClock
{
    private DockingMode mode;
    private int delay;
    private long pair;
    private float elapsed;
    private bool issued;
    internal int Remaining {get;private set;}=-1;
    internal void Reset(){elapsed=0;issued=false;Remaining=-1;pair=0;}
    internal bool Update(DockingMode selected,int seconds,long ports,bool ready,float dt,bool clearToCouple=true)
    {
        if(mode!=selected || delay!=seconds || pair!=ports)Reset();
        mode=selected;delay=seconds;pair=ports;
        if(!ready || selected==DockingMode.Manual || seconds is <1 or >99 || !float.IsFinite(dt) || dt<=0 || dt>.5f)
        {Reset();return false;}
        if(issued)return false;
        // A veto on a predicted manoeuvre never starts a countdown and
        // never authorizes coupling. Keep an existing clock only while the
        // actual ports remain continuously ready and every interlock holds.
        if(!clearToCouple && Remaining<0)return false;
        if(selected==DockingMode.Delayed)
        {
            // Show the full interval on the first ready observation.
            if(Remaining>=0)elapsed+=dt;
            Remaining=Math.Max(0,(int)MathF.Ceiling(seconds-elapsed-.0001f));
            if(Remaining>0 || !clearToCouple)return false;
        }
        else if(selected!=DockingMode.Immediate){Reset();return false;}
        issued=true;Remaining=-1;return true;
    }
}
