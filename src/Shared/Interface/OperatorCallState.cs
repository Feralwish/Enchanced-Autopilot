namespace EnhancedAutopilot.Prototype;

// Authority owns the clock. The client only renders a new sequence once.
internal sealed class OperatorCallState
{
    internal int Sequence {get;private set;}
    internal byte Kind {get;private set;}
    private int key;
    private double next=double.NaN;
    internal void Update(int request,byte kind,double now,bool enabled,bool occupied)
    {
        if(!enabled || occupied || request<=0 || kind is not (1 or 2) || !double.IsFinite(now))
        {key=0;Kind=0;next=double.NaN;return;}
        if(key!=request || Kind!=kind || double.IsNaN(next) || now>=next || next-now>15)
        {Sequence=Sequence==int.MaxValue?1:Sequence+1;next=now+15;}
        key=request;Kind=kind;
    }
}
