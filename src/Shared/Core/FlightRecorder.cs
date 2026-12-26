namespace EnhancedAutopilot.Prototype;

// Values only. No links to a game session, vessels, players, device lists or network packets.
[Flags]
internal enum FlightFlags : uint
{
    NoPower=1, PowerCheck=2, PowerHold=4, Emergency=8, Descent=16, Waiting=32, DockReady=64,
    Settled=128, Approach=256, KeepDistance=512, IcePending=1024, Calibrated=2048,
    SupplyLimited=4096, HoldClearance=8192, Closing=16384, TransitBlocked=32768, Blocked=65536,
    LocalRoute=131072, Budget=262144, Incomplete=524288, CarrierLimit=1048576, Suspended=2097152,
    Standby=4194304, Stale=8388608, ModeMismatch=16777216, CanContinue=33554432, Attached=67108864,
    ControlFault=134217728, AnalysisDrive=268435456, AnalysisBallast=536870912, Manual=1073741824,
    Hold=2147483648
}

[Flags]
internal enum HelmSignals : byte
{
    // Bot describes the game's last user. Operating proves that user is still at this console.
    Start=1, End=2, Anchor=4, Tactical=8, Ram=16, Disabled=32, Bot=64, Operating=128
}

internal readonly record struct FlightState
{
    internal HelmSignals Selector {get;init;}
    internal FlightFlags Flags {get;init;}
    internal ushort Helm {get;init;}
    internal int Objective {get;init;}
    internal int Retry {get;init;}
    internal int Route {get;init;}
    internal ushort OwnPort {get;init;}
    internal ushort TargetPort {get;init;}
    internal byte Order {get;init;}
    internal byte Phase {get;init;}
    internal byte Source {get;init;}
    internal byte Priority {get;init;}
    internal byte Planner {get;init;}
    internal byte Sonar {get;init;}
    internal byte Profile {get;init;}
    internal byte Study {get;init;}
    internal byte StudyStep {get;init;}
    internal byte Obstruction {get;init;}
    internal byte PowerProblem {get;init;}
}

internal struct FlightSample
{
    internal double At;
    internal float X,Y,VX,VY,SendX,SendY,Voltage,Draw;
    internal float EngineVoltage,PumpVoltage,DriveDraw;
    internal float SignalX,SignalY;
    internal float DemandX,DemandY,Engine,Lift,Ballast,Water,GoalX,GoalY,PortX,PortY;
    internal float SurveyMs,PlanMs,ConflictSeconds,ConflictMetres;
    internal int Node,Edges,Ice,Timer,Evaluated,Rejected;
    internal uint Sequence;
    internal float Age;
}

internal sealed class FlightRecorder
{
    internal const int Seconds=180, Hz=4, Capacity=Seconds*Hz, Changes=256;
    private const int Lead=20*Hz, LeadChanges=32;
    private const FlightFlags Severe=FlightFlags.Emergency|FlightFlags.Descent|FlightFlags.PowerHold|
        FlightFlags.NoPower|FlightFlags.Stale|FlightFlags.ControlFault|FlightFlags.ModeMismatch;
    internal readonly record struct Change(double At,FlightState State);
    private readonly FlightSample[] frames=new FlightSample[Capacity];
    private readonly Change[] events=new Change[Changes];
    private readonly FlightSample[] before=new FlightSample[Lead];
    private readonly Change[] incident=new Change[LeadChanges];
    private const int TailSeconds=10;
    private readonly FlightSample[] after=new FlightSample[TailSeconds*Hz+1];
    private readonly Change[] recovery=new Change[LeadChanges];
    private int afterCount,recoveryCount;
    internal bool RecoveryOverflow {get;private set;}
    private int next,first,count,changeCount,priorCount,incidentCount;
    private double last=double.NegativeInfinity,due=double.NegativeInfinity;
    internal double IncidentAt {get;private set;}=double.NaN;
    internal FlightFlags IncidentCause {get;private set;}
    internal bool WasUnderway
    {
        get
        {
            if(priorCount==0 || incidentCount==0)return false;
            var state=incident[incidentCount-1].State;
            if((state.Flags&(FlightFlags.Manual|FlightFlags.Standby|FlightFlags.Attached))!=0)return false;
            if((state.Selector&(HelmSignals.Start|HelmSignals.End))!=0)return true;
            for(int i=priorCount-1;i>=0 && before[i].At>=IncidentAt-2;i--)
                if(Math.Abs(before[i].VX)>.1f || Math.Abs(before[i].VY)>.1f)return true;
            return false;
        }
    }
    internal bool Overflow {get;private set;}

    // Polling an idle recorder never catches up by inventing missing frames.
    internal bool Due(double now)=>double.IsFinite(now) && (now<last || now+1e-7>=due);
    private void Advance(double now)
    {
        if(now<last)
        {
            next=first=count=changeCount=priorCount=incidentCount=0;
            afterCount=recoveryCount=0;
            RecoveryOverflow=false;
            IncidentAt=double.NaN;
            IncidentCause=0;
            due=double.NegativeInfinity;
            Overflow=false;
        }
        last=now;
    }

    internal void Record(in FlightSample frame)
    {
        if(!Due(frame.At))return;
        Advance(frame.At);
        frames[next]=frame;
        if(frame.At-IncidentAt is >=0 and <=TailSeconds && afterCount<after.Length)
            after[afterCount++]=frame;
        next=(next+1)%Capacity;
        if(count<Capacity)count++;
        due=(frame.At-due>=1d/Hz?frame.At:due)+1d/Hz;
    }

    internal void Observe(double now,in FlightState state)
    {
        if(!double.IsFinite(now))return;
        Advance(now);
        var previous=changeCount==0?default:events[(first+changeCount-1)%Changes].State;
        if(changeCount!=0 && previous==state)return;
        if(changeCount==Changes)
        {
            if(events[first].At>now-Seconds)Overflow=true;
            first=(first+1)%Changes;
            changeCount--;
        }
        events[(first+changeCount++)%Changes]=new(now,state);
        var raised=state.Flags & ~previous.Flags & Severe;
        if(raised!=0)Pin(now,raised);
        else if(now-IncidentAt is >=0 and <=TailSeconds)
        {
            if(recoveryCount==recovery.Length)RecoveryOverflow=true;
            else recovery[recoveryCount++]=new(now,state);
        }
    }

    // Keep the last failure even if the player opens the menu much later in this round.
    internal void Pin(double now,FlightFlags cause=FlightFlags.Suspended)
    {
        if(!double.IsFinite(now))return;
        Advance(now);
        priorCount=incidentCount=0;
        afterCount=recoveryCount=0;
        RecoveryOverflow=false;
        IncidentAt=now;
        IncidentCause=cause;
        for(int i=Math.Min(count,Lead);i>0;i--)
        {
            ref readonly var sample=ref frames[(next+Capacity-i)%Capacity];
            if(sample.At>=now-20)before[priorCount++]=sample;
        }
        int keep=0;
        // Include the state already in effect when the pre-incident window began.
        while(keep<Math.Min(changeCount,LeadChanges))
            if(events[(first+changeCount-1-keep++)%Changes].At<=now-20)break;
        for(int i=keep;i>0;i--)incident[incidentCount++]=events[(first+changeCount-i)%Changes];
    }

    internal (FlightSample[] Frames,Change[] Events) AfterIncident(double now) =>
        double.IsFinite(now) && now>=last ? (after[..afterCount],recovery[..recoveryCount]) : ([],[]);

    // An automatic capture may precede the next pin. Take the current window without mutating the recorder.
    internal (FlightSample[] Frames,Change[] Events,FlightSample[] Before,Change[] Incident) Read(double now,bool recentOnly=false)
    {
        if(!double.IsFinite(now) || now<last)return ([],[],[],[]);
        int take=recentOnly?Math.Min(Lead,count):count;
        double from=now-(recentOnly?20:Seconds);
        var samples=new List<FlightSample>(take);
        for(int i=take;i>0;i--)
        {
            ref readonly var f=ref frames[(next+Capacity-i)%Capacity];
            if(f.At>=from)samples.Add(f);
        }
        int start=recentOnly?Math.Max(0,changeCount-LeadChanges):0;
        var changes=new List<Change>(changeCount-start);
        for(int i=start;i<changeCount;i++)
        {
            var change=events[(first+i)%Changes];
            if(change.At<=from)changes.Clear();
            changes.Add(change);
        }
        return (samples.ToArray(),changes.ToArray(),recentOnly?[]:before[..priorCount],recentOnly?[]:incident[..incidentCount]);
    }
}
