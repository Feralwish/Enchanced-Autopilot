using Barotrauma;
using System.Globalization;

namespace EnhancedAutopilot.Prototype;

#if SERVER
// Native hold and manual posts may never run the planner. Keep their published
// wire values separately, without creating navigation contexts or retaining packets.
internal sealed class PublicationTrace
{
    private readonly record struct Sample(double Time,uint Frame,float X,float Y,int Sends,string Mode);
    private readonly Sample[] samples=new Sample[256];
    private int count,next;
    internal void Record(double time,uint frame,float x,float y,int sends,string mode)
    {
        if(count>0 && samples[(next+samples.Length-1)%samples.Length].Time>time)count=next=0;
        samples[next]=new(time,frame,x,y,sends,mode);
        next=(next+1)%samples.Length;
        count=Math.Min(count+1,samples.Length);
    }
    internal IEnumerable<string> Lines(double now)
    {
        var buffer=new System.Text.StringBuilder();
        for(int i=0;i<count;i++)
        {
            var sample=samples[(next+samples.Length-1-i)%samples.Length];
            double age=now-sample.Time;
            if(age is <0 or >30)break;
            if(i==0)yield return "frames newest-first frame/ageSec/wireX/wireY/sends/mode (sends do not confirm receipt)";
            if(buffer.Length>0)buffer.Append(' ');
            buffer.Append(CultureInfo.InvariantCulture,$"{sample.Frame}/{age:0.000}/{sample.X:G6}/{sample.Y:G6}/{sample.Sends}/{sample.Mode}");
            if(i%6==5){yield return "frames "+buffer;buffer.Clear();}
        }
        if(buffer.Length>0)yield return "frames "+buffer;
    }
}
#endif

// Per-channel observations only. Never retain player objects, packets, seeds or session tokens.
// The hot path writes scalars. Formatting is deferred until the local console asks for it.
internal sealed class SyncTrace
{
    private struct Sample
    {
        internal long Count;
        internal uint Sequence;
        internal ushort Helm;
        internal double Time;

        internal void Record(ushort helm,uint sequence)
        {
            Count++;
            Helm=helm;
            Sequence=sequence;
            Time=Timing.TotalTime;
        }
        public override readonly string ToString()=>Count==0?"none":
            $"{Count} (helm={Helm}, seq={Sequence}, age={Age(Time)})";
    }

    private Sample sent,received,rejected;
    private readonly DiagnosticTrail<(ushort Helm,string Reason)> refusals=new();
    internal IEnumerable<string> Refusals(string channel,ushort? selected)
    {
        foreach(var (time,entry) in refusals.Chronological())
            if(Timing.TotalTime-time is >=0 and <=180 && (selected==null || entry.Helm==0 || selected==entry.Helm))
                yield return $"{channel} rejectChange={entry.Reason} helm={entry.Helm} age={Age(time)}";
    }
    private string? reason;
    internal static string Age(double time)
    {
        double age=Timing.TotalTime-time;
        return double.IsFinite(age) && age>=0 ? age.ToString("0.00",CultureInfo.InvariantCulture)+"s" : "none";
    }
    internal void Sent(ushort helm,uint sequence)=>sent.Record(helm,sequence);
    internal void Received(ushort helm,uint sequence)=>received.Record(helm,sequence);
    internal bool Reject(string why,ushort helm=0,uint sequence=0)
    {
        rejected.Record(helm,sequence);
        refusals.Observe(Timing.TotalTime,(helm,why));
        reason=why;
        return false;
    }
    internal void Clear()
    {
        sent=received=rejected=default;
        reason=null;
        refusals.Clear();
    }
    public override string ToString()=>$"tx={sent} rx={received} rejected={rejected} lastReason={reason??"none"}";
}
