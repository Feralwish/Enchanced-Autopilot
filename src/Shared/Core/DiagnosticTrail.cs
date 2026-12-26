namespace EnhancedAutopilot.Prototype;

// Keep only state transitions. No formatting, file access or retained game objects in the hot path.
internal sealed class DiagnosticTrail<T> where T:struct,IEquatable<T>
{
    internal const int Limit=20;
    private readonly (double At,T State)[] entries=new (double,T)[Limit];
    private int next;
    internal int Count {get;private set;}
    internal void Clear(){Array.Clear(entries);next=Count=0;}
    internal void Observe(double now,T state)
    {
        if(!double.IsFinite(now))return;
        if(Count>0)
        {
            var last=entries[(next+Limit-1)%Limit];
            if(now<last.At)Count=next=0;
            else if(state.Equals(last.State))return;
        }
        entries[next]=(now,state);
        next=(next+1)%Limit;
        Count=Math.Min(Count+1,Limit);
    }

    internal IEnumerable<(double At,T State)> Chronological()
    {
        for(int i=0;i<Count;i++)yield return entries[(next+Limit-Count+i)%Limit];
    }
}

// One complete survey, excluding repeated output frames. Geometry work is spread across ticks.
internal readonly record struct SurveyCost(double Propulsion,double World,double Plan,double Output,double Geometry)
{
    internal double Total=>Propulsion+World+Plan+Output+Geometry;
}

internal sealed class SurveyCosts
{
    private readonly SurveyCost[] samples=new SurveyCost[100];
    private int next;
    internal int Count {get;private set;}
    internal void Add(SurveyCost cost)
    {
        if(!double.IsFinite(cost.Total) || cost.Propulsion<0 || cost.World<0 || cost.Plan<0 ||
           cost.Output<0 || cost.Geometry<0)return;
        samples[next]=cost;
        next=(next+1)%samples.Length;
        Count=Math.Min(Count+1,samples.Length);
    }
    internal (double Last,double Mean,double Peak) Read(Func<SurveyCost,double> select)
    {
        if(Count==0)return default;
        double total=0,peak=0;
        for(int i=0;i<Count;i++)
        {
            var value=select(samples[i]);
            total+=value;
            peak=Math.Max(peak,value);
        }
        return (select(samples[(next+samples.Length-1)%samples.Length]),total/Count,peak);
    }
}
