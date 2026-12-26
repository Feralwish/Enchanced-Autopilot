using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// A steerable booster can rectify its input and carry the sign in the
// angle. Its measured projection is useful feedback, but cannot guarantee
// braking while the mount is still turning.
internal readonly record struct VectorDrive(Engine Motor,float X,float Y)
{
    internal bool Valid => Motor.turret!=null && !Motor.Item.Removed &&
        X is >=0 and <=1.05f && Y is >=0 and <=1.55f && (X>=.08f || Y>=.08f);

    internal NVector Project(XVector wire)
    {
        var target=new NVector(wire.X*X,wire.Y*Y);
        float length=target.Length();
        if(length>100)target*=100/length;
        return target;
    }

    internal bool Matches(XVector wire,NVector measured)=>NVector.DistanceSquared(Project(wire),measured)<=9;

    internal bool Follows(Queue<(double Time,float Drive,XVector Command)> recent,out NVector observed)
    {
        observed=default;
        if(!Motor.HasPower)return ControlStandby.Idle(Motor);
        if(Motor.lastReceivedTargetForce is not float value || !float.IsFinite(value) ||
            !float.IsFinite(Motor.Force) || !Motor.AllowBackwardsThrust && value< -2)return false;
        observed=DriveDirection.World(Motor)*value;
        foreach(var step in recent)
            if(Matches(step.Command,observed))return true;
        return false;
    }
}

// A motor can take longer to turn than its signal takes to arrive. Only
// credit measured progress toward the requested vector at the right power.
internal struct VectorSlew
{
    private NVector previous;
    private double? started;

    internal bool Approaching(double now,NVector target,NVector observed,bool matches)
    {
        var old=previous;
        previous=observed;
        if(matches){started=null;return false;}
        started??=now;
        return now>=started.Value && now-started.Value<CalibrationSampleWindow.ExtendedLimit &&
            target.LengthSquared()>9 && Math.Abs(target.Length()-observed.Length())<=3 &&
            old!=NVector.Zero && NVector.DistanceSquared(target,observed)<NVector.DistanceSquared(target,old);
    }
}

internal sealed class SteerableTrial(Engine motor,int phases,bool pairedAxis)
{
    internal bool PairedAxis=>pairedAxis;
    private readonly NVector[] directions=new NVector[phases];
    private readonly bool[] acted=new bool[phases];
    internal bool Moved {get;set;}
    internal bool Vector {get;private set;}
    internal NVector At(int phase)=>directions[phase];
    private NVector previous;

    internal bool Turning()
    {
        if(pairedAxis)return false;
        var current=DriveDirection.World(motor);
        bool moving=previous!=NVector.Zero && NVector.DistanceSquared(previous,current)>.0004f;
        previous=current;
        return moving && motor.HasPower && Math.Abs(motor.lastReceivedTargetForce??0)>2;
    }

    internal void Record(int phase)
    {
        previous=default;
        directions[phase]=DriveDirection.World(motor);
        acted[phase]=motor.HasPower && motor.Item.Condition>0 && motor.lastReceivedTargetForce is float target &&
            float.IsFinite(motor.Force) && motor.Force*target>1 && (target>0 || motor.AllowBackwardsThrust);
    }

    internal VectorDrive? Fit(int index,bool flipped,XVector[] commands,List<float[]> samples)
    {
        Vector=false;
        if(!Moved || pairedAxis || samples.Count!=commands.Length)return null;
        NVector Reading(int step)=>directions[step]*(flipped?-samples[step][index]:samples[step][index]);
        float x=0,y=0,xx=0,yy=0;
        for(int p=0;p<commands.Length;p++)
        {
            var c=commands[p];
            if(c.X!=0 && c.Y!=0)continue;
            var r=Reading(p);
            x+=r.X*c.X;xx+=c.X*c.X;
            y+=r.Y*c.Y;yy+=c.Y*c.Y;
        }
        float Gain(float g)=>Math.Abs(g)<.02f?0:g;
        var drive=new VectorDrive(motor,Gain(x/xx),Gain(y/yy));
        if(!drive.Valid)return null;
        for(int p=0;p<commands.Length;p++)
        {
            if(Math.Abs(samples[p][index])>2 && !acted[p] || !drive.Matches(commands[p],Reading(p)))return null;
        }
        Vector=true;
        return drive;
    }
}
