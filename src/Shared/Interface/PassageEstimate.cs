using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal readonly record struct LegReading(int Metres, int Seconds, int Percent)
{
    internal static readonly LegReading Unknown = new(-1,-1,-1);
}

// Sample the remaining path at the helm that owns navigation. The speedometer
// includes drift and braking; neither of those is necessarily forward progress.
internal sealed class PassageEstimate
{
    private readonly (double Time,float Progress,float Speed)[] history = new (double,float,float)[13];
    private int count, next;
    private double sampled = double.NaN, lastAdvance, closingRate;
    private float previous, progress, speed;
    private LegReading reading = LegReading.Unknown;
    private bool paused,waitingForPassage;
    private object? destination;
    private Vector2[]? trajectory;
    private int kind;

    internal void Bind(int type,object? target)
    {
        if(kind==type && ReferenceEquals(destination,target))return;
        Reset();
        kind=type;
        destination=target;
    }

    internal void Reset()
    {
        destination=trajectory=null;
        sampled=double.NaN;
        paused=waitingForPassage=false;
        reading=LegReading.Unknown;
        count=next=0;
        speed=progress=0;
    }

    internal bool Due(double now, bool hold, bool conditional=false) => !double.IsFinite(sampled) || now<sampled ||
        now-sampled>=.5 || hold!=paused || conditional!=waitingForPassage;

    internal LegReading Read(bool owner) => owner ? reading : LegReading.Unknown;

    internal void Sample(double now, float left, float measuredSpeed, bool hold, bool arrived,Vector2[]? path=null,bool conditional=false)
    {
        if(!double.IsFinite(now) || !float.IsFinite(left) || left<0)
        {
            Reset();
            return;
        }
        if(now<sampled)Reset();
        float dt=(float)(now-sampled);
        float change=previous-left;
        if(!float.IsFinite(measuredSpeed) || measuredSpeed<0)measuredSpeed=0;
        // A path replacement cannot make us sail the removed length. Keep
        // actual distance already earned, then start a fresh timing window.
        bool replaced=!ReferenceEquals(trajectory,path) && !trajectory.AsSpan().SequenceEqual(path);
        bool discontinuity=count==0 || dt is <=0 or >3 || hold || paused || replaced ||
                           MathF.Abs(change)>MathF.Max(measuredSpeed,speed)*dt+1;
        trajectory=path;
        if(discontinuity)
        {
            next=count=0;
            lastAdvance=now;
        }
        else
        {
            // Once the ETA has expired on a stop or retreat, time the new
            // approach from the last observation without erasing its debt.
            if(sampled-lastAdvance>2)
            {
                history[0]=(sampled,progress,speed);
                next=count=1;
            }
            // Keep the signed debt after a retreat, even at the start of a leg.
            progress+=change;
            if(change>.05f*dt)lastAdvance=now;
        }
        // A conditional leg has real distance but no known opening time. Keep
        // progress and restart timing even if the verified path has identical nodes.
        if(waitingForPassage && !conditional)
        {
            next=count=0;
            lastAdvance=now;
        }
        waitingForPassage=conditional;
        paused=hold;
        previous=left;
        speed=measuredSpeed;
        sampled=now;
        history[next]=(now,progress,speed);
        next=(next+1)%history.Length;
        count=Math.Min(count+1,history.Length);
        // Keep six seconds even when the display polls at an irregular rate.
        while(count>2 && now-history[(next+history.Length-count+1)%history.Length].Time>=6)count--;
        var first=history[(next+history.Length-count)%history.Length];
        double span=now-first.Time;
        double rate=span>0 ? (progress-first.Progress)/span : 0;
        int metres=(int)Math.Min(Math.Round(left),10000000);
        int percent=arrived || metres==0 ? 100 :
            (int)Math.Clamp(MathF.Round(100*Math.Max(0,progress)/Math.Max(1,Math.Max(0,progress)+left)),0,99);
        int seconds=-1;
        // Starting from rest and turning across a leg are poor samples of
        // cruising speed. Allow sustained slow progress to establish an ETA.
        bool accelerating=speed>rate*1.1 && speed-first.Speed>rate*.1;
        bool sideways=rate<.5*speed && span<6;
        if(!conditional && !hold && !arrived && now>=first.Time+1 && rate>=.2 && now-lastAdvance<=2 && metres>0 &&
           (reading.Seconds>=0 || change>0 && !accelerating && !sideways))
        {
            // Smooth progress before division. A brief turn can reduce the
            // closing rate almost to zero without costing the entire leg.
            // Real loss of speed along the course still updates at full rate.
            double efficiency=Math.Clamp(rate/Math.Max(.2f,speed),.25,1);
            closingRate=reading.Seconds<0 ? rate : closingRate+(rate-closingRate)*(1-Math.Exp(-dt*efficiency/3));
            double remainingSeconds=left/closingRate;
            // The wire represents at most one day. Larger estimates are unknown.
            if(remainingSeconds<=86400)seconds=(int)Math.Max(1,Math.Round(remainingSeconds));
        }
        reading=new(metres,seconds,percent);
    }
}
