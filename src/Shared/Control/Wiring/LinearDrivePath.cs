using System.Globalization;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// Prove a single linear path from the same helm to a measured receiver.
// Gates and links are tracked by ControlWiring. Written memory values can
// change without a circuit revision, so keep their references separately.
internal sealed class LinearDrivePath
{
    private readonly List<(MemoryComponent Source,string Value)> parameters=[];
    private List<(ArithmeticComponent Operation,int Input)>? quiet;
    internal bool Unchanged
    {
        get
        {
            foreach(var (source,value) in parameters)
                if(source.Value!=value)return false;
            if(quiet!=null)
                foreach(var (op,index) in quiet)
                    if(!(op.timeSinceReceived[index]>op.TimeFrame))return false;
            return true;
        }
    }

    internal float? Gain { get; private set; }
    internal bool Direct { get; private set; }
    private bool conflict;

    internal static LinearDrivePath? Capture(Steering helm,Connection motor)
    {
        var path=new LinearDrivePath();
        if(!path.Trace(helm,motor,0,out var gain))return path.conflict?path:null;
        if(path.conflict)return path;
        if(gain is >=.08f and <=1.00001f)path.Gain=Math.Min(1,gain);
        return path;
    }

    // Unknown, competing or stale arithmetic signals are never treated
    // as a speed selector. A negative multiplier can reverse the drive.
    private bool Trace(Steering helm,Connection input,int depth,out float gain)
    {
        gain=0;
        if(depth>12)return false;
        var source=Sender(helm,input);
        if(source==null || source.Item.Submarine!=helm.Item.Submarine)return false;
        var item=source.Item;
        if(item==helm.Item && source.Name==ControlPaths.Drive){Direct=depth==0;gain=1;return true;}
        var ports=item.connections;
        if(ports==null)return false;
        if(item.GetComponent<RelayComponent>() is {IsOn:true})
        {
            string port=source.Name switch
            {"signal_out"=>"signal_in","signal_out1"=>"signal_in1","signal_out2"=>"signal_in2",_=>""};
            return ports.TryGetValue(port,out var prior) && Trace(helm,prior,depth+1,out gain);
        }
        if(source.Name!="signal_out" || item.GetComponent<ArithmeticComponent>() is not {} op ||
            op is not (MultiplyComponent or DivideComponent) ||
            !ports.TryGetValue("signal_in1",out var a) || !ports.TryGetValue("signal_in2",out var b))return false;
        if(op is MultiplyComponent && Sender(helm,a)?.Item.GetComponent<MemoryComponent>()!=null)(a,b)=(b,a);
        if(Sender(helm,b) is not {Name:"signal_out"} factor || factor.Item.Submarine!=item.Submarine ||
            factor.Item.GetComponent<MemoryComponent>() is not {} memory ||
            !Trace(helm,a,depth+1,out float previous))return false;
        string value=memory.Value;
        parameters.Add((memory,value));
        if(!float.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out float scale) ||
            !float.IsFinite(scale) || scale<=0)return true;
        float result=op is DivideComponent?previous/scale:previous*scale;
        if(float.IsFinite(result) && op.ClampMin<=-100*result && op.ClampMax>=100*result)gain=result;
        return true;
    }

    private Connection? Sender(Steering helm,Connection pin)
    {
        Connection? only=null;
        bool multiple=false;
        foreach(var peer in pin.Recipients)
        {
            if(!peer.IsOutput)continue;
            if(ControlWiring.RelayOutputClosed(peer) || ControlWiring.DriveSignalExpired(helm,peer) ||
                Drained(peer,0))continue;
            if(only!=null)
            {
                // Multiple live sources at an arithmetic operand or in
                // parallel with a limiter preclude a unique scale. Separate
                // measured mixers without a limiter keep their own model.
                multiple=true;
                conflict|=pin.Name!="set_force" || IsLimiter(only) || IsLimiter(peer);
                if(conflict)return null;
                continue;
            }
            if(peer.Item.Removed || !(peer.Item.Condition>0))return null;
            only=peer;
        }
        return multiple?null:only;
        static bool IsLimiter(Connection p)=>p.Item.GetComponent<ArithmeticComponent>() is MultiplyComponent or DivideComponent;
    }

    // A chain of limiters may still be emitting stored values. Only
    // discount a single-source leg if every stage back to the closed gate
    // has timed out. A live or ambiguous upstream leg disproves silence.
    private bool Drained(Connection source,int depth)
    {
        if(depth>12)return false;
        if(ControlWiring.RelayOutputClosed(source))return true;
        if(source.Name!="signal_out" || source.Item.GetComponent<ArithmeticComponent>() is not {} op ||
            op is not (MultiplyComponent or DivideComponent))return false;
        for(int i=0;i<2;i++)
        {
            if(!(op.timeSinceReceived[i]>op.TimeFrame) ||
               !source.Item.connections.TryGetValue(i==0?"signal_in1":"signal_in2",out var pin))continue;
            Connection? prior=null;
            foreach(var peer in pin.Recipients)
            {
                if(!peer.IsOutput)continue;
                if(prior!=null){prior=null;break;}
                prior=peer;
            }
            if(prior==null || !Drained(prior,depth+1))continue;
            (quiet??=[]).Add((op,i));
            return true;
        }
        return false;
    }
}
