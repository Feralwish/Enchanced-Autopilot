using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// Some controllers feed vertical speed back into a second helm. Observe
// its input and every downstream level. Never write to the second helm.
internal sealed class DepthLoop(Steering receiver,float neutral,float gain)
{
    internal Steering Receiver=>receiver;
    internal float Neutral=>neutral;
    internal float Gain=>gain;
    internal bool Live=>receiver.Item.NonInteractable && !receiver.Item.Removed &&
        receiver.Item.Condition>0 && receiver.HasPower && receiver.IsActive && receiver.user==null &&
        receiver.NeutralBallastLevel==neutral && Timing.TotalTime-receiver.lastReceivedSteeringSignalTime is >=-.02 and <=.20 &&
        receiver.Item.Submarine is {} vessel && Math.Abs(gain*vessel.Velocity.Y)<99;

    internal float Send(float target,out float expected)
    {
        float bias=gain*receiver.Item.Submarine.Velocity.Y;
        float wire=Math.Clamp(target+bias,-100,100);
        expected=Math.Clamp(wire-bias,-100,100);
        return wire;
    }
}

internal sealed class DepthLoopTrial(Steering receiver,float neutral)
{
    private readonly DepthLoop probe=new(receiver,neutral,0);
    internal bool Live=>probe.Live;
    private float min=float.PositiveInfinity,max=float.NegativeInfinity;
    private double numerator,denominator;
    private int count;
    private bool rise,dive,invalid;
    private readonly List<(float Speed,float Offset)> evidence=[];
    private float Level(float request)=>100*neutral-request*(request>=0?neutral:1-neutral);
    internal bool Observe(float command,float speed,Pump[] pumps,float[] readings,int start)
    {
        float actual=receiver.TargetVelocity.Y;
        if(invalid || !probe.Live || neutral is not (>.04f and <.96f) ||
            !float.IsFinite(speed) || !float.IsFinite(actual) || Math.Abs(actual)>=99 || pumps.Length==0)return false;
        float level=Level(actual);
        foreach(var pump in pumps)
            if(pump.TargetLevel is not float observed || !float.IsFinite(observed) || Math.Abs(observed-level)>.8f)return false;
        // Retain measurement error and the actual pump response. Remove
        // only the offset attributable to the observed secondary command.
        float offset=command-actual;
        evidence.Add((speed,offset));
        numerator+=(double)speed*offset;
        denominator+=(double)speed*speed;
        min=Math.Min(min,speed);
        max=Math.Max(max,speed);
        count++;
        rise|=command>20 && actual>5;
        dive|=command< -20 && actual< -5;
        for(int i=0;i<pumps.Length;i++)readings[start+i]+=Level(command)-level;
        if(count>256)invalid=true;
        return !invalid;
    }

    internal DepthLoop? Finish()
    {
        if(invalid || !rise || !dive || !probe.Live || count<12 || max-min<.25f || denominator<.3)return null;
        float gain=(float)(numerator/denominator);
        if(gain is not (>=0 and <=25))return null;
        foreach(var (speed,offset) in evidence)
            if(Math.Abs(offset-gain*speed)>.8f)return null;
        return new(receiver,neutral,gain);
    }
}
