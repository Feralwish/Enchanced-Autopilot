namespace EnhancedAutopilot.Prototype;

[Flags]
internal enum StopState : byte { Available=1, Included=2, New=4, Pending=8, Current=16, Delivery=32 }
internal readonly record struct StopInfo(int Id,StopState State,int Metres,int Difficulty)
{
    // Instance keys survive a reordering of the catalogue, never a new network stream.
    internal uint Instance {get;init;}
    internal string? Prefab {get;init;}
    internal string? Label {get;init;}
    internal bool Has(StopState flag)=>(State & flag)==flag;
}
internal sealed record PassageView(uint Catalogue,uint Revision,bool Single,bool Holding,int Metres,int Eta,int Percent,
    byte Maneuver,StopInfo[] Stops,int EndDistance,int BootMs,int Health)
{
    internal const int End=-1, Beacon=-3, BootLengthMs=2950;
    internal const int MaxMissions=254;
    internal bool Receipts {get;init;}
    internal (uint Token,int Count) Departure {get;init;}
    internal bool ExitOnly {get;init;}
    internal ushort[] AbsentIds {get;init;}=[];
    internal PassageBlock Block {get;init;}
    internal bool Incomplete {get;init;}
    internal string? Source {get;init;}
    // Client-only provenance, independent of changes to catalogue or stop state.
    internal uint Frame {get;init;}
    internal bool Matches(PassageView? other)=>other!=null && Source==other.Source && Catalogue==other.Catalogue &&
        Revision==other.Revision && Receipts==other.Receipts && Incomplete==other.Incomplete;
    // The active stop and eligibility can change while the operator's plan is unchanged.
    // Keep distances out of the comparison so the list can update them in place.
    internal bool SameRows(PassageView other)
    {
        if(ReferenceEquals(Stops,other.Stops))return true;
        if(Stops.Length!=other.Stops.Length)return false;
        for(int i=0;i<Stops.Length;i++)
        {
            var a=Stops[i];var b=other.Stops[i];
            if(a.Id!=b.Id || a.Instance!=b.Instance || a.State!=b.State || a.Difficulty!=b.Difficulty ||
                a.Label!=b.Label || a.Prefab!=b.Prefab)return false;
        }
        return true;
    }
}
internal enum PassageBlock : byte { None, Stabilizing, Reconnect, Grounded, Trial, Crew }
internal enum PassageAction : byte { StartDisplay=8, Route, Visit, Include, Ignore, Direct, LeaveCrew=16, LeaveForExit }
internal sealed record ConsoleMission(int Id,string Name,string State,bool Selected);
internal sealed record ConsoleSnapshot(string Mode,string Goal,string Motion,string Mission,string Status,
    bool CanContinue,ConsoleMission[] Missions,int IceToken=0,int DepartureSeconds=-1,int AlertSequence=0,byte AlertKind=0,int AlertVolume=100,
    int PlanningProgress=-1,string PlanningStage="",string PlanningNotice="")
{
    internal const string RecoveredMotion="УПРАВЛЯЕМОСТЬ ВОССТАНОВЛЕНА. ОЖИДАНИЕ КОМАНДЫ";
    internal const string ExtensionHold="Extension.Hold",ExtensionWaypoint="Extension.Waypoint";
    internal bool ExtensionActive=>!Stale && Mode is ExtensionHold or ExtensionWaypoint;
    internal bool IsEmergencyResume=>CanContinue && Motion==RecoveredMotion;
    internal bool CrewWarning=>!Stale && Passage is {Block:PassageBlock.Crew,ExitOnly:false,Departure.Token:>0,Departure.Count:>0};

    internal PassageView? Passage {get;init;}
    // Client-only presentation state; not sent over the wire.
    internal byte Severity {get;init;}
    internal bool Stale { get; init; }
    // A client presentation hint. Never trust a message from the wire as a UI key.
    internal string? SyncNotice { get; init; }
}
