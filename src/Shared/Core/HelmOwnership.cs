namespace EnhancedAutopilot.Prototype;

// One arbiter per controlled vessel. Repeated native path updates, including
// network retransmissions, do not constitute a change of destination.
internal sealed class HelmOwnership<T> where T:class
{
    private readonly Dictionary<T,bool> routes=new();
    private readonly HashSet<T> assigned=new();
    internal void Assigned(T terminal)=>assigned.Add(terminal);
    internal bool WasOwner(T terminal)=>assigned.Contains(terminal);
    private readonly Dictionary<T,(double Time,bool Powered)> alerts=new();
    internal bool PollAlerts(T terminal,double now,bool power)
    {
        if(alerts.TryGetValue(terminal,out var old) && old.Powered==power && now>=old.Time && now-old.Time<.1)return false;
        alerts[terminal]=(now,power);
        return true;
    }
    private double lastTransfer = double.NegativeInfinity;

    internal void Observe(T terminal,bool active,bool mission)
    {
        if(active)routes[terminal]=mission;
        else routes.Remove(terminal);
    }

    internal bool Changed(T terminal,bool mission)
    {
        if(routes.TryGetValue(terminal,out bool wasMission) && wasMission==mission)return false;
        routes[terminal]=mission;
        return true;
    }

    // A native update may be a repeated selector after restoring power.
    // Only an explicit order (or the active pilot bot) can restart a stop.
    // A flood hold still needs the owning post to keep stabilising the boat.
    internal bool Grant(T? current,T request,bool deliberate,bool emergency,double time,
        bool descentHold=false,bool bot=false)
    {
        if(!deliberate && (emergency && !bot || descentHold && current!=request))return false;
        if(current==request)
        {
            if(deliberate)lastTransfer=time;
            return true;
        }
        if(!deliberate && (emergency || current!=null))return false;
        if(lastTransfer==time)return false;
        if(deliberate)lastTransfer=time;
        return true;
    }
}
