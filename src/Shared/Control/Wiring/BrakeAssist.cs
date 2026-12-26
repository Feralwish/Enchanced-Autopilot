using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal static partial class ControlWiring
{
    // The throttle can select a branch via set_state without providing
    // the force value itself. Do not mix selector edges into normal tracing.
    internal static bool SpeedSelected(Steering helm,HashSet<Submarine> owned,Connection pin,
        List<(MemoryComponent Source,string Value)>? constants=null)
    {
        if(helm.Item.connections is not {} ports || !ports.TryGetValue(ControlPaths.Drive,out var x) ||
            !ports.TryGetValue("current_velocity_x",out var speed) ||
            !new CalibrationGraph(owned).Trace([pin],true).Contains(speed))return false;
        var path=new CalibrationGraph(owned,selectors:true).Trace([pin],true);
        if(!path.Contains(x))return false;
        foreach(var part in path)
        {
            if(!part.IsOutput || part==x || part==speed)continue;
            var item=part.Item;
            if(item.Submarine!=helm.Item.Submarine || item.GetComponent<Steering>()!=null ||
                item.GetComponent<WifiComponent>()!=null || item.GetComponent<Engine>()!=null ||
                item.GetComponent<Pump>()!=null || item.GetComponent<Door>()!=null ||
                item.GetComponent<WaterDetector>()!=null)return false;
            if(item.GetComponent<MemoryComponent>() is {} memory)
            {
                if(!float.TryParse(memory.Value,System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,out float value) || value!=0 ||
                    item.connections==null || item.connections.Values.Any(p=>!p.IsOutput && !p.IsPower &&
                        p.Recipients.Any(q=>q.IsOutput)))return false;
                constants?.Add((memory,memory.Value));
                continue;
            }
            if(item.connections==null || !item.connections.Values.Any(p=>!p.IsOutput &&
                !p.IsPower && path.Contains(p) && p.Recipients.Any(q=>q.IsOutput)))return false;
        }
        return true;
    }
}

// An otherwise idle drive may oppose motion on demand. It never replaces
// a missing primary, earns propulsion authority or changes saved curves.
internal sealed class BrakeAssist
{
    internal Connection Pin { get; }
    private readonly Engine brake,primary;
    private readonly Steering helm;
    private readonly List<(MemoryComponent Source,string Value)> constants=[];
    private bool positive,negative,released,invalid;
    private double? unexpected;
    private double lastOpposition=double.NegativeInfinity;
    private bool crossedZero;
    internal bool Proved=>positive && negative && released && !invalid && unexpected==null;
    private float lastForce,lastTarget;
    private double lastActive=double.NegativeInfinity;
    private BrakeAssist(Steering owner,Connection pin,Engine motor,Engine main)
        =>(helm,Pin,brake,primary)=(owner,pin,motor,main);

    internal static BrakeAssist? Capture(Steering helm,HashSet<Submarine> owned,ControlPaths paths,
        ControlCalibration profile,Connection[] standby)
    {
        if(standby.Length==0 || !profile.CanScaleDrive() || profile.HasVerticalDrive)return null;
        return Find(helm,owned,paths,profile.HorizontalInputs[0],standby);
    }

    internal static BrakeAssist? ForTrial(Steering helm,HashSet<Submarine> owned,ControlPaths paths)
    {
        var drives=paths.Pins.Where(p=>p.Name=="set_force").ToArray();
        if(drives.Length!=2 || drives.Any(p=>paths.DepthSource(p)!=false) ||
            drives.Count(paths.IsDirect)!=1)return null;
        return Find(helm,owned,paths,drives.Single(paths.IsDirect),drives);
    }

    private static BrakeAssist? Find(Steering helm,HashSet<Submarine> owned,ControlPaths paths,
        Connection drive,Connection[] candidates)
    {
        if(drive.Item.Submarine!=helm.Item.Submarine || !paths.IsDirect(drive) ||
            drive.Item.GetComponent<Engine>() is not {} main || !DriveDirection.IsStandard(main) ||
            drive.Recipients.Count(p=>p.IsOutput)!=1 ||
            !drive.Recipients.Any(p=>p.IsOutput && p.Item==helm.Item && p.Name==ControlPaths.Drive))return null;
        BrakeAssist? result=null;
        foreach(var pin in candidates)
        {
            if(pin==drive || pin.Name!="set_force" || pin.Item.Submarine!=helm.Item.Submarine ||
                paths.DepthSource(pin)!=false || pin.Item.GetComponent<Engine>() is not {} engine ||
                !DriveDirection.IsStandard(engine))continue;
            var candidate=new BrakeAssist(helm,pin,engine,main);
            if(!ControlWiring.SpeedSelected(helm,owned,pin,candidate.constants))continue;
            if(result!=null)return null;
            result=candidate;
        }
        return result;
    }

    private void EndPulse()
    {
        lastActive=lastOpposition=double.NegativeInfinity;
        crossedZero=false;
        unexpected=null;
    }

    internal void Reset()
    {
        EndPulse();
        invalid=false;
    }

    internal bool TakeViolation()
    {
        if(!invalid)return false;
        Reset();
        return true;
    }

    // Sample before writing the next command. A whole pulse can start and
    // finish between planner updates. No graph traversal in this path.
    internal void Observe(double now,bool trial=false)
    {
        if(ControlStandby.Idle(brake))
        {
            if(trial && (positive || negative) && brake.HasPower && brake.lastReceivedTargetForce!=null)released=true;
            EndPulse();
        }
        else if(!Confirmed(now))
        {
            // A relay may trail its selector by a frame. Keep a sustained
            // mismatch visible even if it ends between two planner updates.
            unexpected??=now;
            invalid|=now-unexpected.Value>.12;
            return;
        }
        unexpected=null;
    }

    internal bool Confirmed(double now)
    {
        foreach(var (source,value) in constants)if(source.Value!=value)return false;
        float force=brake.Force;
        if(!float.IsFinite(force) || !DriveDirection.IsStandard(brake) || !DriveDirection.IsStandard(primary) ||
            !helm.HasPower || !primary.HasPower || !ControlWiring.Serviceable(Pin) ||
            brake.lastReceivedTargetForce is not float target || !float.IsFinite(target))return false;
        if(!brake.HasPower || Math.Abs(target)<=.5f)return Releasing(force,now);
        float speed=helm.Item.Submarine.Velocity.X;
        float sign=helm.Item.Submarine.FlippedX?-1:1;
        float command=helm.TargetVelocity.X;
        if(primary.lastReceivedTargetForce is not float main || !float.IsFinite(command) ||
            !(Math.Abs(sign*main-command)<=.5f) || !float.IsFinite(speed) ||
            Math.Abs(target)>100 || Math.Abs(force)>100)return false;
        // A relay can deliver its next target after the engine has already
        // integrated the preceding one. Only the immediately preceding
        // pulse can explain that step. Reading it never renews its age.
        if(target*lastTarget<0 && force*lastForce>0 && force*lastTarget>0 &&
            Math.Abs(speed)<=.20f && force*sign*command>=0 && now-lastOpposition<=.25 &&
            now>=lastActive && now-lastActive<=Timing.Step*1.5 &&
            Math.Abs(force)<=Math.Abs(lastTarget) && Math.Abs(force)>=Math.Abs(lastForce))
        {
            lastForce=force;
            return true;
        }
        if(target*sign*command<0)return false;
        // A reversing motor must first shed its previously observed force.
        // The new target must oppose motion and the old force must decay.
        bool opposing=target*sign*speed<0;
        if(force*target<0)return opposing && Releasing(force,now);
        bool continuing=force*lastForce>0 && now-lastActive is >=0 and <=.25;
        if(opposing && (Math.Abs(speed)>=.05f || continuing && !crossedZero))
        {
            crossedZero=false;
            lastOpposition=now;
            if(Math.Abs(force)>1 && Math.Abs(speed)>.15f)
            {
                positive|=force>0;
                negative|=force<0;
            }
        }
        else
        {
            // After a crossing, only measurable opposing motion can renew
            // this pulse. Sign jitter in the speed deadband cannot do so.
            if(!continuing || Math.Abs(speed)>.20f || !(now-lastOpposition is >=0 and <=.25))return false;
            crossedZero=true;
        }
        lastActive=now;
        lastTarget=target;
        lastForce=force;
        return true;
    }

    private bool Releasing(float force,double now)
    {
        // A residual can only be inherited from a witnessed pulse. Sampling
        // it cannot renew the deadline or change its direction.
        if(!(now-lastActive is >=0 and <=.65) || force*lastForce<0 ||
            Math.Abs(force)>Math.Abs(lastForce)+.01f)return false;
        lastForce=force;
        return true;
    }
}
