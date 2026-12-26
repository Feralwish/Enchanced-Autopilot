using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
namespace EnhancedAutopilot.Prototype;

// Commands and console state originate on the server. Requests carry identities, never coordinates.
internal static partial class PrototypeNetwork
{
    private const byte Version = 7;
    private const byte StandbyFlag = 2;
    // Older v7 peers ignore unknown requests. Never overload the legacy
    // mission confirmation (1) with authority to release an emergency hold.
    private const byte ResumeAfterDescent = 7;
    private const byte CouplePort=14,ReleasePort=15;
    private static bool active;
    private static readonly SyncTrace Trace=new();
    internal static IEnumerable<string> Rejections(ushort? helm)=>Trace.Refusals("nav",helm);
    private static readonly string Stream = Guid.NewGuid().ToString("N");
    private static object? session, level;
    // Two distinct clicks can arrive in one update. Keep the sustained rate
    // at four requests/second, including malformed packets on the server.
    private sealed class RequestWindow
    {
        private double next=double.NegativeInfinity;
#if SERVER
        public uint Sequence,ModeSequence;
#endif
        public bool Take(double now)
        {
            if(!double.IsFinite(now) || next>now+.25)return false;
            next=Math.Max(next,now)+.25;
            return true;
        }
    }
    private static string Text(string? value, int limit = 256) => value is null ? "" : value.Length <= limit ? value : value[..limit];
    private static bool ValidPlanningKey(string value) => value.Length <= 128 && (value.Length == 0 ||
        char.IsAsciiLetter(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));
    private static int SelectedId(ConsoleSnapshot snapshot)
    {
        foreach(var row in snapshot.Missions)if(row.Selected)return row.Id;
        return -1;
    }
    private static readonly ConsoleSnapshot Waiting = new("Синхронизация", "—", "ОЖИДАНИЕ (СИНХРОНИЗАЦИЯ)", "—", "", false, Array.Empty<ConsoleMission>()) { Stale=true,SyncNotice="Status.Synchronizing" };
    // At most seven alignment bits follow the final value. A Tactical payload
    // starts with a mode (possibly 2), two floats and three presence/state bits.
    // Never interpret that first byte alone as a native standby indication.
    internal static bool TryReadHelmState(IReadMessage message,bool isTactical,out TacticalState? tactical,out bool standby)
    {
        tactical=null;
        standby=false;
        int remaining=message.LengthBits-message.BitPosition;
        if (isTactical)
        {
            if (remaining<8+32+32+3)return false;
            var value=TacticalState.Read(message);
            if (message.LengthBits-message.BitPosition is <0 or >=8)return false;
            tactical=value;
            standby=value.Standby;
            return true;
        }
        if (remaining is <0 or >=16)return false;
        if (remaining<8)return true;
        standby=message.ReadByte()==StandbyFlag;
        return standby;
    }

    private static ConsoleMission[] PublishedRows(ConsoleSnapshot snapshot)
    {
        if(snapshot.Missions.Length<=32)return snapshot.Missions;
        var rows = snapshot.Missions.Take(32).ToArray();
        if (snapshot.Missions.FirstOrDefault(m => m.Selected) is { } selected && !rows.Any(m => m.Id == selected.Id))
            rows[^1] = selected;
        return rows;
    }

    internal static void WriteSnapshot(IWriteMessage message, ConsoleSnapshot snapshot)
    {
        var rows=PublishedRows(snapshot);
        message.WriteString(Text(snapshot.Mode)); message.WriteString(Text(snapshot.Goal)); message.WriteString(Text(snapshot.Motion));
        message.WriteString(Text(snapshot.Mission)); message.WriteString(Text(snapshot.Status)); message.WriteBoolean(snapshot.CanContinue);
        message.WriteByte((byte)rows.Length);
        foreach (var row in rows)
        { message.WriteInt32(row.Id); message.WriteString(Text(row.Name, 128)); message.WriteString(Text(row.State, 128)); message.WriteBoolean(row.Selected); }
        message.WriteInt32(Math.Max(0,snapshot.IceToken));
        message.WriteInt32(Math.Clamp(snapshot.DepartureSeconds,-1,99));
        message.WriteInt32(Math.Max(0,snapshot.AlertSequence));message.WriteByte(snapshot.AlertKind);
        message.WriteByte((byte)Math.Clamp(snapshot.AlertVolume,0,100));
        message.WriteInt32(Math.Clamp(snapshot.PlanningProgress,-1,100));
        message.WriteString(Text(snapshot.PlanningStage,128));message.WriteString(Text(snapshot.PlanningNotice,128));
        message.WriteByte(snapshot.Severity);
    }
    internal static ConsoleSnapshot ReadSnapshot(IReadMessage message)
    {
        string mode = message.ReadString(), goal = message.ReadString(), motion = message.ReadString(), mission = message.ReadString(), status = message.ReadString();
        bool canContinue = message.ReadBoolean(); int count = message.ReadByte();
        if (count > 32 || new[] { mode, goal, motion, mission, status }.Any(s => s.Length > 256))
            throw new System.IO.InvalidDataException("Oversized navigation snapshot");
        var rows = new ConsoleMission[count];
        var ids = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int id = message.ReadInt32(); string name = message.ReadString(), state = message.ReadString(); bool selected = message.ReadBoolean();
            if (name.Length > 128 || state.Length > 128 || !ids.Add(id)) throw new System.IO.InvalidDataException("Invalid navigation row");
            rows[i] = new(id, name, state, selected);
        }
        if (rows.Count(r => r.Selected) > 1) throw new System.IO.InvalidDataException("Ambiguous navigation objective");
        int iceToken=message.ReadInt32();
        if(iceToken<0)throw new System.IO.InvalidDataException("Invalid ice authorization token");
        int departure=message.ReadInt32(),alert=message.ReadInt32();byte kind=message.ReadByte(),volume=message.ReadByte();
        if(departure is < -1 or > 99 || alert<0 || kind>2 || kind>0 && alert==0 || volume>100)
            throw new System.IO.InvalidDataException("Invalid departure/alert state");
        int planning=message.ReadInt32();string stage=message.ReadString(),notice=message.ReadString();
        if(planning is < -1 or > 100 || !ValidPlanningKey(stage) || !ValidPlanningKey(notice))
            throw new System.IO.InvalidDataException("Invalid route planning state");
        byte severity=message.ReadByte();
        if(severity>2)throw new System.IO.InvalidDataException("Invalid status severity");
        return new(mode, goal, motion, mission, status, canContinue, rows,iceToken,departure,alert,kind,volume,planning,stage,notice)
            {Severity=severity};
    }
#if CLIENT
    internal readonly record struct DisplayChange(string Mode,string Motion,int Objective,bool CanContinue,bool Standby);
    private sealed record Entry(string Stream, uint Sequence, ushort Vessel, bool MissionMode, Vector2 Command, ConsoleSnapshot Console,
        double Received, TacticalState? Tactical, bool Standby, Steering Helm, Submarine Hull)
    {
        // IDs order packets. A replacement entity can reuse them during the same round.
        internal bool BoundTo(Steering post)=>ReferenceEquals(Helm,post) && ReferenceEquals(Hull,post.ControlledSub) && Hull.ID==Vessel;
        internal DiagnosticTrail<DisplayChange>? History {get;init;}
        internal FlightRecorder? Recorder;
    }
    // Diagnostics may read the last samples even while a broken console has
    // no usable frame. This lookup never starts a recorder or renews a frame.
    internal static FlightRecorder? ReportFlightLog(Steering helm) =>
        ReportContext && !helm.Item.Removed && Cache.TryGetValue(helm.Item.ID,out var entry) &&
        entry.BoundTo(helm) ? entry.Recorder : null;

    internal static FlightRecorder? FlightLog(Steering helm,bool create,out double received,out uint number)
    {
        received=double.NegativeInfinity;number=0;
        if(!ReportContext || helm.Item.Removed || helm.Item.Condition<=0 || !Cache.TryGetValue(helm.Item.ID,out var entry) ||
            !entry.BoundTo(helm) || !double.IsFinite(entry.Received))return null;
        received=entry.Received;number=entry.Sequence;
        if(create)entry.Recorder??=new();
        return entry.Recorder;
    }
    // Unlike the UI reader, this never starts a wait timer or synthesizes a fallback.
    internal static (ConsoleSnapshot? View,Vector2 Command,bool Standby,DiagnosticTrail<DisplayChange>? History) Inspect(Steering helm)
    {
        if(!ReportContext)return default;
        bool fresh=State(helm)=="fresh";
        if(!Cache.TryGetValue(helm.Item.ID,out var entry) || !entry.BoundTo(helm))return default;
        return fresh ? (entry.Console,entry.Command,entry.Standby,entry.History) : (null,default,false,entry.History);
    }
    private static readonly Dictionary<ushort, Entry> Cache = new();
    private static readonly Dictionary<Steering,(Submarine Vessel,object Token)> ResumeBindings=new();
    private static readonly Dictionary<ushort,double> WaitingSince=new();
    private static readonly ConsoleSnapshot Disconnected=NetworkTiming.StaleView(Waiting) with {Severity=1,SyncNotice=null};
    private static readonly ConsoleSnapshot NoResponse=Disconnected with {Motion="НЕТ ОТВЕТА БАСУ ОТ СЕРВЕРА",SyncNotice="Status.Connection.CheckServer"};
    private static readonly ConsoleSnapshot NoVessel=Waiting with {Motion="НЕ ОПРЕДЕЛЕНА УПРАВЛЯЕМАЯ ПОДЛОДКА",Severity=1,SyncNotice="Control.VesselMissing"};
    private static readonly ConsoleSnapshot BrokenPost=Waiting with {Motion="ТРЕБУЕТСЯ РЕМОНТ ТЕРМИНАЛА",Severity=1,SyncNotice="Control.TerminalBroken"};
    private static readonly HashSet<string> Retired = new();
    private static readonly Queue<string> RetiredOrder = new();
    private static string? serverStream;
    internal static string? AlertStream => serverStream;
    private static object? connection;
    private static uint latestFrame;
    private static uint? contextBoundary;
    private static double lastFrame=double.NegativeInfinity;
    private static (string Stream,uint Sequence,double Time)? candidate;
    private static RequestWindow window=new();
    private static uint requestSequence;
    private static (ushort Helm,byte Action,int Target,double Time) lastClick;
    private static void ResetConnection()
    {
        Trace.Clear();
        editorTickets.Clear();
        ResumeBindings.Clear();
        Cache.Clear(); WaitingSince.Clear(); Retired.Clear(); RetiredOrder.Clear(); serverStream=null;candidate=null;
        contextBoundary=null;latestFrame=0;lastFrame=double.NegativeInfinity;window=new();lastClick=default;
    }
    private static void Context()
    {
        if(!ReferenceEquals(connection,GameMain.Client))
        {
            connection=GameMain.Client;
            ResetConnection();
        }
        if (ReferenceEquals(session, GameMain.GameSession) && ReferenceEquals(level, Level.Loaded)) return;
        // Joining a round can replace GameSession while the authoritative stream
        // remains the same. Clear entity bindings but keep that stream eligible.
        ReleaseRound();
        session = GameMain.GameSession; level = Level.Loaded;
    }
    private static bool Newer(uint current,uint previous)=>unchecked((int)(current-previous))>0;
    private static bool CanSwitchStream(string stream,uint sequence)
    {
        if(serverStream==null)return true;
        // The first GUID identifies a server instance. Its clock is global
        // across helms and rounds, including returns to the same seed.
        if(serverStream.AsSpan(0,32).SequenceEqual(stream.AsSpan(0,32)))return Newer(sequence,latestFrame);
        // A server-side reload can replace the GUID and restart its clock
        // without reconnecting. Never retire a live stream on a stray packet.
        if(NetworkTiming.Fresh(Timing.TotalTime,lastFrame))return false;
        // Two validated, advancing frames prove the identity of a restarted server.
        // Their spacing is not the lifetime of a drive command. At 1 Hz using Fresh
        // here permanently stranded every packet as a new candidate.
        if(candidate is {} pending && pending.Stream==stream && NetworkTiming.Displayable(Timing.TotalTime,pending.Time))
            return Newer(sequence,pending.Sequence);
        candidate=(stream,sequence,Timing.TotalTime);
        return false;
    }

    // A reply to this operator's explicit read can identify a new source, but
    // only a subsequent, newer, fully validated v7 frame can supply commands.
    internal static void ConfirmSource(string stream,uint frame)
    {
        Context();
        if(stream.Length!=64 || Retired.Contains(stream) || serverStream==stream ||
           NetworkTiming.Fresh(Timing.TotalTime,lastFrame))return;
        if(candidate is {} pending && pending.Stream==stream && NetworkTiming.Displayable(Timing.TotalTime,pending.Time)
            && !Newer(frame,pending.Sequence))return;
        candidate=(stream,frame,Timing.TotalTime);
    }
    internal static string State(Steering helm)
    {
        if(helm.Item.Condition<=0)return "terminal-broken";
        if(!ReportContext)return "waiting";
        return !Cache.TryGetValue(helm.Item.ID,out var entry) ? "waiting" :
            !entry.BoundTo(helm) ? "vessel-changed" :
            !NetworkTiming.Fresh(Timing.TotalTime,entry.Received) ? "stale" :
            !Matches(helm,entry) ? "mode-mismatch" : "fresh";
    }
#else
    private readonly record struct Publication(Steering Helm,Submarine Vessel,bool Powered,double Time,bool ResumeReady,uint Frame,PublicationTrace? History);
    internal static IEnumerable<string> PublishedFrames(Steering helm) =>
        ReportContext && Sent.TryGetValue(helm.Item.ID,out var last) && last.Helm==helm &&
        last.Vessel==helm.ControlledSub && last.History is {} history ? history.Lines(Timing.TotalTime) : [];
    internal static uint LastPublication(Steering helm) =>
        ReferenceEquals(session,GameMain.GameSession) && ReferenceEquals(level,Level.Loaded) &&
        Sent.TryGetValue(helm.Item.ID,out var last) && last.Helm==helm && last.Vessel==helm.ControlledSub ? last.Frame : 0;
    private static readonly Dictionary<ushort, Publication> Sent = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Client, RequestWindow> Received = new();
    private sealed record ModeRequest(Client Client, Character Actor, Steering Helm, Submarine Vessel, uint Sequence, int Mode, double Time, uint? Frame);
    private static readonly Dictionary<ushort, ModeRequest> PendingModes = new();
    // Only the new carrier order has no independent native checkbox event.
    // Bind it to a recently issued snapshot from this exact helm and fleet.
    private readonly record struct ReturnOffer(uint Sequence, Steering Helm, Submarine Vessel, Submarine Carrier, double Time);
    private static readonly List<ReturnOffer> ReturnOffers = new();
    private sealed record RestoredSelector(Client Client,Character Actor,int Mode);
    private readonly record struct ConsoleOffer(uint Sequence,Steering Helm,Submarine Vessel,bool Tactical,uint Revision,
        ConsoleSnapshot View,double Time,List<(Client,Character)>? ResumeOperators,bool Manual,RestoredSelector? Restored=null);
    private static readonly List<ConsoleOffer> ConsoleOffers = new();
    private static uint sequence;
    private static string round = Guid.NewGuid().ToString("N");
    private static void Context()
    {
        if (ReferenceEquals(session, GameMain.GameSession) && ReferenceEquals(level, Level.Loaded)) return;
        ReleaseRound();
        session = GameMain.GameSession; level = Level.Loaded;
    }
    internal static void WriteSource(IWriteMessage reply)
    {
        Context();
        reply.WriteString(Stream+round);
        reply.WriteUInt32(sequence);
    }
#endif
    // Opaque, round-scoped join key. Never export raw network session identifiers.
    internal static string ReportTag(string stream) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stream)).AsSpan(0,8));

    private static bool ReportContext=>ReferenceEquals(session,GameMain.GameSession) && ReferenceEquals(level,Level.Loaded)
#if CLIENT
        && ReferenceEquals(connection,GameMain.Client)
#endif
        ;
    internal static string Describe(Steering? helm)
    {
        if(!ReportContext)return $"nav v{Version} active={active} context=changed";
        string info=$"nav v{Version} active={active} {Trace}"+NetworkChannels.Describe();
#if CLIENT
        if(helm==null || !Cache.TryGetValue(helm.Item.ID,out var entry) || !entry.BoundTo(helm))
        {
            return helm==null?info:info+" selected=waiting";
        }
        info+=$" roundTag={ReportTag(entry.Stream)} tagSource=nav";
        info+=$" selected={State(helm)} frame={entry.Sequence} age={SyncTrace.Age(entry.Received)} standby={entry.Standby}";
#else
        info+=$" frame={sequence} helms={Sent.Count} roundTag={ReportTag(Stream+round)}";
        if(helm!=null)info+=$" helmFrame={LastPublication(helm)}";
        if(helm!=null)info+=Sent.TryGetValue(helm.Item.ID,out var last) && last.Helm==helm && last.Vessel==helm.ControlledSub
            ? $" published={SyncTrace.Age(last.Time)}" : " published=none";
#endif
        return info;
    }
    public static void Initialize()
    {
        if (active) return;
#if CLIENT
        NativeTransport.Listen(NativeHeader.NavigationState, Receive);
#else
        NativeTransport.Listen(NativeHeader.NavigationQuery, ReceiveRequest);
#endif
        active = true;
    }
    public static void Dispose()
    {
        active = false;
        ReleaseRound();
#if CLIENT
        connection=null;ResetConnection();
#endif
    }

    internal static void ReleaseRound()
    {
        session=level=null;
        Trace.Clear();
#if CLIENT
        // Preserve the connection clock so delayed frames cannot cross rounds.
        contextBoundary=serverStream==null ? null : latestFrame;
        editorTickets.Clear(); ResumeBindings.Clear();
        Cache.Clear(); WaitingSince.Clear();candidate=null; window=new();lastClick=default;
#else
        Sent.Clear(); Received.Clear(); PendingModes.Clear(); ReturnOffers.Clear(); ConsoleOffers.Clear();
        round=Guid.NewGuid().ToString("N");
#endif
    }
    // Ordering within a single client's request stream is insufficient when
    // another helm takes command or an emergency stop supersedes all helms.
    internal static void InvalidateModeRequests(Submarine vessel, Steering? preserveMissionOffers=null)
    {
#if CLIENT
        foreach(var pair in ResumeBindings)
            if(pair.Value.Vessel==vessel)ResumeBindings.Remove(pair.Key);
#else
        if (ReturnOffers.Count!=0) ReturnOffers.RemoveAll(o=>o.Vessel==vessel);
        if (ConsoleOffers.Count!=0)
        {
            ConsoleOffers.RemoveAll(o=>o.Vessel==vessel && o.Helm!=preserveMissionOffers);
            if(preserveMissionOffers!=null)
            {
                RevokeResumeOffers(preserveMissionOffers);
                for(int i=0;i<ConsoleOffers.Count;i++)
                    if(ConsoleOffers[i] is { Restored:not null } old && old.Helm==preserveMissionOffers && old.Vessel==vessel)
                        ConsoleOffers[i]=old with { Restored=null };
            }
        }
        if (PendingModes.Count==0)return;
        foreach (var pair in PendingModes)
            if (ReferenceEquals(pair.Value.Vessel,vessel))PendingModes.Remove(pair.Key);
#endif
    }

    public static Vector2 Read(Steering terminal)
    {
        if (!AutopilotScope.Allows(terminal)) return Vector2.Zero;
#if CLIENT
        Context();
        if (TryBoundFrame(terminal,out var entry) && Matches(terminal, entry) && NetworkTiming.Fresh(Timing.TotalTime,entry.Received))
            return entry.Command;
#endif
        return Vector2.Zero;
    }

    // Losing the transducer ends the authority of previously displayed actions,
    // even if the same hull reconnects inside a single freshness window.
    // Keep other posts on the vessel independent and preserve the route itself.
    internal static void DetachPost(Steering terminal)
    {
        ushort id=terminal.Item.ID;
#if SERVER
        if(PendingModes.TryGetValue(id,out var pending) && ReferenceEquals(pending.Helm,terminal))PendingModes.Remove(id);
        if(!Sent.TryGetValue(id,out var sent) || !ReferenceEquals(sent.Helm,terminal))return;
        Sent.Remove(id);
        ReturnOffers.RemoveAll(o=>ReferenceEquals(o.Helm,terminal));
        ConsoleOffers.RemoveAll(o=>ReferenceEquals(o.Helm,terminal));
#else
        ResumeBindings.Remove(terminal);
        // Retain the sequence as a watermark for delayed copies of this frame.
        if(!Cache.TryGetValue(id,out var entry) || !ReferenceEquals(entry.Helm,terminal))return;
        editorTickets.Remove(id);
        if(double.IsFinite(entry.Received))Cache[id]=entry with {Received=double.NegativeInfinity};
#endif
    }

    public static ConsoleSnapshot ReadConsole(Steering terminal)
    {
        if (!AutopilotScope.Allows(terminal)) return Waiting;
#if CLIENT
        Context();
        // The game stops ticking broken items. A silent post with voltage
        // can be a local hardware failure even on a healthy connection.
        if(terminal.Item.Condition<=0)
        {
            DetachPost(terminal);
            return BrokenPost;
        }
        if(terminal.ControlledSub==null)
        {
            DetachPost(terminal);
            return NoVessel;
        }
        if (TryBoundFrame(terminal,out var entry))
        {
            if(NetworkTiming.Fresh(Timing.TotalTime,entry.Received))
            {
                // Native checkbox replication may lag a genuine server snapshot.
                // Keep the catalogue and status visible, but never borrow a drive
                // command, confirmation or authorization from a different mode.
                if(!Matches(terminal,entry) && (entry.Console.CanContinue || entry.Console.IceToken!=0 ||
                    entry.Console.Passage?.Departure.Token>0))
                    return entry.Console with { CanContinue=false,IceToken=0,
                        Passage=entry.Console.Passage is {} p ? p with {Departure=default} : null };
                return entry.Console;
            }
            if(NetworkTiming.Displayable(Timing.TotalTime,entry.Received))
                return NetworkTiming.StaleView(entry.Console);
            return Disconnected;
        }
        if(!WaitingSince.TryGetValue(terminal.Item.ID,out var since))WaitingSince[terminal.Item.ID]=Timing.TotalTime;
        // A live settings reply or a broadcast for another helm already proves
        // that the server plugin is responding. Never suggest setup for a dropout.
        else if(Timing.TotalTime-since>=NetworkTiming.DisplaySeconds)
            return Cache.Count==0 && !OperatorNetwork.HasReply ? NoResponse : Disconnected;
#endif
        return Waiting;
    }
    public static void RequestContinue(Steering terminal)
    {
        if (!AutopilotScope.Allows(terminal)) return;
#if CLIENT
        if (GameMain.Client != null) { Request(terminal, 1, -1); return; }
#endif
        PrototypeRuntime.Continue(terminal);
    }
#if CLIENT
    // Buttons may outlive the snapshot that supplied their row IDs. Compare
    // values, not array identity: unchanged rows are re-created on every packet.
    internal static bool TryRequestDisplayedMission(Steering terminal,ConsoleMission[] displayed,int mission)
    {
        if(!AutopilotScope.Allows(terminal) || !terminal.HasPower)return false;
        var current=GameMain.Client==null?PrototypeRuntime.GetConsole(terminal):ReadConsole(terminal);
        if(current.Stale || !current.Missions.SequenceEqual(displayed))return false;
        return TryRequestMission(terminal,mission);
    }
    // The page can refresh more slowly than the network. A later emergency
    // with an identical label must never inherit an earlier click.
    internal readonly record struct ContinueButton(ConsoleSnapshot? View, Steering? Helm, Submarine? Vessel,
        Character? Actor, double Received, string? Stream, uint? Frame, object? Binding);
    internal static ContinueButton CaptureContinue(Steering terminal,ConsoleSnapshot displayed)
    {
        if(!displayed.IsEmergencyResume)ResumeBindings.Remove(terminal);
        if(displayed.Stale || !displayed.CanContinue && displayed.Passage is not {Departure.Token:>0} ||
            terminal.ControlledSub is not {} vessel)return default;
        var actor=Character.Controlled;
        if(!displayed.IsEmergencyResume)return new(displayed,terminal,vessel,actor,0,null,null,null);
        Context();
        if(!ResumeBindings.TryGetValue(terminal,out var binding) || binding.Vessel!=vessel)
            ResumeBindings[terminal]=binding=(vessel,new object());
        if(GameMain.Client==null)
            return new(displayed,terminal,vessel,actor,Timing.TotalTime,null,null,binding.Token);
        if(!Cache.TryGetValue(terminal.Item.ID,out var entry) || !ReferenceEquals(entry.Console,displayed) ||
            entry.Standby || !Matches(terminal,entry))return default;
        return new(displayed,terminal,vessel,actor,entry.Received,entry.Stream,entry.Sequence,binding.Token);
    }
    internal static bool TryRequestDisplayedContinue(Steering terminal,ContinueButton button)
    {
        if(button.View is not {} displayed || terminal!=button.Helm || terminal.ControlledSub!=button.Vessel ||
            !AutopilotScope.Allows(terminal) || !terminal.HasPower)return false;
        var current=GameMain.Client==null?PrototypeRuntime.GetConsole(terminal):ReadConsole(terminal);
        if(current.Stale || displayed.CrewWarning || current.CrewWarning || !current.CanContinue || current.IsEmergencyResume!=displayed.IsEmergencyResume ||
            !current.Missions.SequenceEqual(displayed.Missions))return false;
        if(displayed.IsEmergencyResume)
        {
            Context();
            if(!ResumeBindings.TryGetValue(terminal,out var binding) || binding.Token!=button.Binding ||
                !NetworkTiming.Fresh(Timing.TotalTime,button.Received) || button.Actor!=Character.Controlled ||
                !OperatorNetwork.IsCurrentOperator(terminal,button.Actor) || terminal.DisableControls ||
                !AutopilotScope.Recheck(terminal) || PrototypeRuntime.Standby(terminal) ||
                displayed.Mode!=current.Mode || displayed.Goal!=current.Goal)return false;
            if(GameMain.Client!=null)
                return button.Stream==serverStream && Request(terminal,ResumeAfterDescent,-1,button.Frame);
            return PrototypeRuntime.ResumeAfterDescent(terminal);
        }
        if(GameMain.Client!=null)return Request(terminal,1,-1);
        PrototypeRuntime.Continue(terminal);
        return true;
    }
    internal static bool ConfirmCrewDeparture(Steering terminal,ContinueButton button,bool direct,Action refused)
    {
        if(button.View is not {Stale:false,Passage:{Departure.Token:>0} shown} displayed || button.Helm!=terminal ||
            terminal.ControlledSub!=button.Vessel || button.Actor!=Character.Controlled ||
            !OperatorNetwork.IsCurrentOperator(terminal,button.Actor) || !terminal.HasPower ||
            terminal.DisableControls || !AutopilotScope.Recheck(terminal) ||
            !direct && (!displayed.CrewWarning || (GameMain.Client!=null && TacticalBridge.IsTactical(terminal)
                ? ReadTactical(terminal)?.Mode!=2 : !PrototypeRuntime.MissionSelected(terminal))) ||
            PrototypeRuntime.Standby(terminal))return false;
        var current=GameMain.Client==null?PrototypeRuntime.GetConsole(terminal):ReadConsole(terminal);
        // The user may take time reading the warning. Submit only a fresh
        // frame with the same roster, plan and objective as the original.
        if(current is not {Stale:false,Passage:{} now} || !shown.Matches(now) || displayed.Mode!=current.Mode ||
            shown.Block!=now.Block || shown.ExitOnly!=now.ExitOnly || shown.Departure!=now.Departure ||
            !shown.SameRows(now))return false;
        var result=SubmitEditor(terminal,now,direct?PassageAction.LeaveForExit:PassageAction.LeaveCrew,
            PassageView.End,[],out var ticket);
        if(ticket!=null)ticket.OnDepartureRefused=refused;
        return result!=false;
    }
#endif
    public static void RequestMission(Steering terminal, int mission)=>TryRequestMission(terminal,mission);
    internal static bool TryRequestMission(Steering terminal, int mission)
    {
        if (mission<0 || !AutopilotScope.Allows(terminal) || !terminal.HasPower || terminal.ControlledSub==null || Level.Loaded==null)return false;
#if CLIENT
        if (GameMain.Client != null)return Request(terminal, 2, mission);
#endif
        return PrototypeRuntime.SelectMission(terminal,mission);
    }
    public static void RequestIceFire(Steering terminal,int token)
    {
        if (!AutopilotScope.Allows(terminal)) return;
        if(token<=0)return;
#if CLIENT
        if(GameMain.Client!=null){Request(terminal,3,token);return;}
#endif
        PrototypeRuntime.ApproveIceFire(terminal,token);
    }
    public static void Publish(Steering terminal, Vector2 command)
    {
#if SERVER
        if (!active || GameMain.Server == null || Level.Loaded == null) return;
        Context();
        if(!AutopilotScope.Allows(terminal) || terminal.ControlledSub is not {} vessel)
        {
            DetachPost(terminal);
            return;
        }
        bool same=Sent.TryGetValue(terminal.Item.ID,out var last);
        if(same && (last.Helm!=terminal || last.Vessel!=vessel || last.Powered!=terminal.HasPower))
        {
            DetachPost(last.Helm);
            same=false;
        }
        bool applied=ApplyPendingMode(terminal);
        if (!applied && same && Timing.TotalTime-last.Time is >=0 and <.1) return;
        var snapshot = PrototypeRuntime.GetConsole(terminal);
        // The live grounding check can hide the button even while the
        // descent monitor still reports a stable hull.
        if(same && last.ResumeReady && !snapshot.IsEmergencyResume)RevokeResumeOffers(terminal);
        TacticalState? tactical = TacticalBridge.IsTactical(terminal) ? TacticalNetwork.Capture(terminal) : null;
        bool nativeStandby = tactical==null && PrototypeRuntime.Standby(terminal);
        // The native selector can arrive between computing a wire command
        // and publishing it. Bind the first frame to the accepted post and
        // order, even if the previous snapshot was just sent.
        if(nativeStandby || tactical is {Standby:true})command=Vector2.Zero;
        else if(applied)command=PrototypeRuntime.PublishedCommand(terminal);
        uint current = ++sequence;
        var history=last.Helm==terminal && last.Vessel==vessel?last.History:null;
        if(GameMain.Server.ConnectedClients.Count!=0)history??=new();
        Sent[terminal.Item.ID] = new(terminal,vessel,terminal.HasPower,Timing.TotalTime,snapshot.IsEmergencyResume,current,history);
        if(ConsoleOffers.Count!=0)ConsoleOffers.RemoveAll(static o=>!NetworkTiming.Fresh(Timing.TotalTime,o.Time));
        List<(Client,Character)>? resumeOperators=null;
        if(terminal.HasPower && GameMain.Server.ConnectedClients.Count!=0)
        {
            uint revision=snapshot.Missions.Length!=0 || snapshot.CanContinue ? PrototypeRuntime.MissionCatalogueRevision() : 0;
            if(snapshot.IsEmergencyResume || snapshot.Passage?.Departure.Token>0)resumeOperators=new();
            ConsoleOffers.Add(new(current,terminal,terminal.ControlledSub,tactical.HasValue,revision,snapshot,Timing.TotalTime,resumeOperators,!terminal.AutoPilot));
        }
        if (terminal.HasPower && AutopilotScope.Carrier(terminal) is {} carrier)
        {
            ReturnOffers.RemoveAll(static o=>!NetworkTiming.Fresh(Timing.TotalTime,o.Time));
            ReturnOffers.Add(new(current, terminal, terminal.ControlledSub, carrier, Timing.TotalTime));
        }
        int sends=0;
        foreach (var client in GameMain.Server.ConnectedClients)
        {
            try
            {
                var message = new WriteOnlyMessage();
                bool extended=snapshot.Passage!=null && OperatorNetwork.SupportsItinerary(client);
                bool detailed=extended && OperatorNetwork.SupportsReceipts(client);
                bool departure=detailed && OperatorNetwork.SupportsDeparture(client);
                message.WriteByte(departure?DepartureVersion:detailed?DetailedPassageVersion:extended?PassageVersion:Version); message.WriteString(Stream + round); message.WriteString(Level.Loaded.Seed);
                message.WriteUInt32(current); message.WriteUInt16(terminal.Item.ID); message.WriteUInt16(terminal.ControlledSub.ID);
                message.WriteSingle(command.X); message.WriteSingle(command.Y);
                message.WriteBoolean(PrototypeRuntime.MissionSelected(terminal));
                WriteSnapshot(message, snapshot);
                if(extended)WritePassage(message,snapshot.Passage!,detailed);
                if(departure)WriteDeparture(message,snapshot.Passage!);
                if (tactical is {} extension) extension.Write(message);
                else if (nativeStandby) message.WriteByte(StandbyFlag);
                NativeTransport.SendToClient(client, NativeHeader.NavigationState, message);
                sends++;
                // A bystander can also see the broadcast. Taking the post
                // later does not authorize a click from before the handover.
                if(resumeOperators!=null && client.Character is {} actor && OperatorNetwork.IsCurrentOperator(terminal,actor))
                    resumeOperators.Add((client,actor));
                Trace.Sent(terminal.Item.ID,current);
            }
            catch (Exception error) { Trace.Reject("publish-error",terminal.Item.ID,current);PrototypeDiagnostics.Error("network-publish", error); }
        }
        history?.Record(Timing.TotalTime,current,command.X,command.Y,sends,
            !terminal.HasPower?"off":nativeStandby || tactical is {Standby:true}?"standby":
            !terminal.AutoPilot?"manual":terminal.MaintainPos?"hold":terminal.LevelStartSelected?"mission":
            terminal.LevelEndSelected?"passage":"other");
#endif
    }
#if CLIENT
    private static bool TryBoundFrame(Steering post,[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Entry? entry)
    {
        if(!Cache.TryGetValue(post.Item.ID,out entry))return false;
        if(entry.BoundTo(post))return true;
        // A remote post can go A -> B -> A faster than the next broadcast.
        // Revoke its frame on the first change, keeping the sequence watermark.
        if(ReferenceEquals(entry.Helm,post))DetachPost(post);
        return false;
    }

    private static bool Matches(Steering terminal, Entry entry) =>
        entry.BoundTo(terminal) &&
        (entry.Tactical.HasValue || entry.MissionMode == PrototypeRuntime.MissionSelected(terminal));

    internal static bool IsStandby(Steering terminal)
    {
        if (!active || GameMain.Client?.GameStarted!=true || terminal.Item.Removed || !AutopilotScope.Allows(terminal))return false;
        Context();
        // A standby post can have a different local route selector. Authority
        // belongs to the vessel and post, independently of that selector.
        return TryBoundFrame(terminal,out var entry) && entry.Standby && NetworkTiming.Fresh(Timing.TotalTime,entry.Received);
    }

    internal static TacticalState? ReadTactical(Steering terminal)
    {
        Context();
        return TryBoundFrame(terminal,out var entry) &&
            NetworkTiming.Fresh(Timing.TotalTime, entry.Received) ? entry.Tactical : null;
    }

    internal static bool RequestTacticalMode(Steering terminal, int mode) => Request(terminal, 4, mode);
    internal static bool RequestTacticalDock(Steering terminal, int pair) => Request(terminal, 5, pair);
    internal static bool PortFrameReady(Steering terminal)
    {
        if(GameMain.Client==null)return true;
        Context();
        return active && GameMain.Client.GameStarted && Level.Loaded!=null &&
            OperatorNetwork.IsCurrentOperator(terminal,Character.Controlled) && TryBoundFrame(terminal,out var entry) &&
            Matches(terminal,entry) && NetworkTiming.Fresh(Timing.TotalTime,entry.Received);
    }
    internal static bool RequestPort(Steering terminal,int pair,bool depart) =>
        Request(terminal,depart?ReleasePort:CouplePort,pair);
    internal static bool RequestNativeMode(Steering terminal, int mode)
    {
        if(!Request(terminal,6,mode))return false;
        // Re-selecting a checked native control does not trigger a change event.
        // Replicate the operator's actual flags, never manufacture a server mode.
        if (mode!=3 && Cache.TryGetValue(terminal.Item.ID,out var entry) && !Matches(terminal,entry) &&
            (mode==2 && PrototypeRuntime.MissionSelected(terminal) ||
             mode==1 && PrototypeRuntime.Selected(terminal) && terminal.LevelEndSelected && !terminal.LevelStartSelected ||
             mode==0 && terminal.AutoPilot && terminal.MaintainPos))
            terminal.unsentChanges=true;
        return true;
    }

    private static bool Request(Steering terminal, byte action, int mission, uint? resumeFrame=null,PassageView? plan=null,int[]? stops=null,
        PassageTicket? ticket=null)
    {
        Context();
        ushort id=terminal.Item.ID;
        if (!AutopilotScope.Allows(terminal) || !OperatorNetwork.IsCurrentOperator(terminal,Character.Controlled))
            return Trace.Reject("not-operator",id);
        if(!active || GameMain.Client?.GameStarted!=true || Level.Loaded==null)return Trace.Reject("offline",id);
        if(!TryBoundFrame(terminal,out var entry) ||
            !NetworkTiming.Fresh(Timing.TotalTime,entry.Received))return Trace.Reject("no-fresh-frame",id);
        if(plan!=null && (!plan.Matches(entry.Console.Passage) || !plan.SameRows(entry.Console.Passage!) ||
            stops?.Length>(plan.Receipts?byte.MaxValue:32) ||
            ticket!=null && ticket.Request!=unchecked(requestSequence+1)))return false;
        if(plan==null && !Matches(terminal,entry) && action!=2 && !(action==6 && mission is >=0 and <=2))return Trace.Reject("mode-mismatch",id);
        if(action==1 && (!entry.MissionMode || !entry.Console.CanContinue || entry.Console.IsEmergencyResume))return false;
        if(action==ResumeAfterDescent && (!resumeFrame.HasValue || entry.Standby || !entry.Console.IsEmergencyResume))return false;
        if(action==3 && (!(entry.Tactical is {} state ? state.Mode != 0 : PrototypeRuntime.Selected(terminal)) || mission<=0 || entry.Console.IceToken!=mission))return false;
        if (action == 2 && !entry.Console.Missions.Any(m => m.Id == mission)) return false;
        if (action == 4 && (entry.Tactical == null || mission is < 0 or > 3)) return false;
        if (action == 5 && entry.Tactical == null) return false;
        if (action == 6 && (entry.Tactical != null || !terminal.HasPower || mission is < 0 or > 3)) return false;
        Submarine? carrier=null;
        if (action is 4 or 6 && mission==3 &&
            (!terminal.HasPower || (carrier=AutopilotScope.Carrier(terminal))==null)) return false;
        if((lastClick.Helm==terminal.Item.ID && lastClick.Action==action && lastClick.Target==mission &&
           Timing.TotalTime-lastClick.Time<.25) || !window.Take(Timing.TotalTime))return Trace.Reject("repeat-or-rate-limit",id);
        lastClick=(terminal.Item.ID,action,mission,Timing.TotalTime);
        try
        {
            var message = new WriteOnlyMessage();
            message.WriteByte(Version); message.WriteString(entry.Stream); message.WriteString(Level.Loaded.Seed);
            message.WriteUInt32(++requestSequence); message.WriteUInt16(terminal.Item.ID); message.WriteUInt16(entry.Vessel);
            message.WriteByte(action); message.WriteInt32(SelectedId(entry.Console)); message.WriteInt32(mission);
            if(plan!=null)
            {
                // A frame arriving between draw and click cannot authorize an older
                // selection after a handover or an emergency hold revoked its offer.
                message.WriteUInt32(plan.Frame);
                message.WriteByte((byte)(stops?.Length??0));
                if(stops!=null)foreach(int stop in stops)message.WriteInt32(stop);
            }
            if (action == 4) message.WriteByte(entry.Tactical!.Value.Mode);
            if (carrier!=null)message.WriteUInt16(carrier.ID);
            // A return request carries the carrier ID immediately before the frame.
            if(action is 1 or 2 or 4 or 6 or CouplePort or ReleasePort)message.WriteUInt32(entry.Sequence);
            else if(action==ResumeAfterDescent)message.WriteUInt32(resumeFrame!.Value);
            if(ticket!=null)editorTickets[id]=ticket;
            NativeTransport.Send(NativeHeader.NavigationQuery, message);
        }
        catch(Exception error)
        {
            ticket?.Release();
            Trace.Reject("send-error",id,requestSequence);
            PrototypeDiagnostics.Error("navigation-send",error);
            return false;
        }
        Trace.Sent(terminal.Item.ID,requestSequence);
        return true;
    }
    private static void Receive(IReadMessage message)
    {
        if (!active || GameMain.Client?.GameStarted != true) return;
        try
        {
            Context();
            var protocol=message.ReadByte();
            if(protocol==PassageReceiptVersion){ReceivePassageReceipt(message);return;}
            if (protocol is not (Version or PassageVersion or DetailedPassageVersion or DepartureVersion)) {Trace.Reject("protocol");return;}
            string stream = message.ReadString(), seed = message.ReadString();
            uint sequence = message.ReadUInt32(); ushort terminal = message.ReadUInt16(), vessel = message.ReadUInt16();
            var command = new Vector2(message.ReadSingle(), message.ReadSingle());
            bool missionMode = message.ReadBoolean();
            void Reject(string reason)=>Trace.Reject(reason,terminal,sequence);
            if(stream.Length!=64 || Retired.Contains(stream)){Reject("retired-or-invalid-stream");return;}
            if(Level.Loaded==null || Level.Loaded.Seed!=seed){Reject("level");return;}
            if(!float.IsFinite(command.X) || !float.IsFinite(command.Y) || Math.Abs(command.X)>100 || Math.Abs(command.Y)>100)
            {Reject("invalid-command");return;}
            var snapshot = ReadSnapshot(message);
            if(protocol is PassageVersion or DetailedPassageVersion or DepartureVersion)
            {
                var plan=ReadPassage(message,protocol!=PassageVersion) with {Source=stream,Frame=sequence};
                snapshot=snapshot with {Passage=protocol==DepartureVersion ? ReadDeparture(message,plan) : plan};
            }
            if (Entity.FindEntityByID(terminal) is not Item item || item.Removed || TacticalBridge.Resolve(item) is not {} helm || !AutopilotScope.Allows(helm))
            {Reject("terminal");return;}
            if (!TryReadHelmState(message,TacticalBridge.IsTactical(helm),out var tactical,out bool standby) ||
                message.BitPosition!=message.LengthBits){Reject("helm-format");return;}
            if (helm.ControlledSub is not {} hull || hull.ID != vessel){Reject("vessel");return;}
            if (serverStream != stream)
            {
                if(!CanSwitchStream(stream,sequence)){Reject("stream-unconfirmed");return;}
                // Only a validated snapshot for a new server round retires the
                // preceding stream. Late packets cannot restore its controls.
                if (serverStream != null)
                {
                    if(Retired.Add(serverStream))RetiredOrder.Enqueue(serverStream);
                    ControlAnalysisNetwork.ServerChanged();
                }
                while (RetiredOrder.Count > 16) Retired.Remove(RetiredOrder.Dequeue());
                serverStream = stream;contextBoundary=null;
                latestFrame=sequence;window=new();lastClick=default;
                Cache.Clear();WaitingSince.Clear();ResumeBindings.Clear();editorTickets.Clear();
            }
            // A second helm can arrive out of order, but never from before
            // this session. Keep the floor independent of the first new frame.
            else if(contextBoundary is {} floor && !Newer(sequence,floor)){Reject("old-frame");return;}
            if (Cache.TryGetValue(terminal, out var old) && !Newer(sequence,old.Sequence)){Reject("old-frame");return;}
            if(Newer(sequence,latestFrame))latestFrame=sequence;
            lastFrame=Timing.TotalTime;candidate=null;WaitingSince.Remove(terminal);
            if(!snapshot.IsEmergencyResume)ResumeBindings.Remove(helm);
            if(old!=null && !old.BoundTo(helm))
            {
                ResumeBindings.Remove(old.Helm);
                editorTickets.Remove(terminal);
                old=null;
            }
            // A detached post has no valid display history or actions. Its
            // recorder belongs to the validated pair above, not to one frame.
            var history=old!=null && double.IsFinite(old.Received) ? old.History : null;
            history??=new();
            history.Observe(Timing.TotalTime,new(snapshot.Mode,snapshot.Motion,SelectedId(snapshot),snapshot.CanContinue,standby));
            Cache[terminal] = new(stream, sequence, vessel, missionMode, command, snapshot, Timing.TotalTime, tactical, standby,helm,hull)
                {History=history,Recorder=old?.Recorder};
            Trace.Received(terminal,sequence);
        }
        catch (Exception error) { Trace.Reject("decode-error");PrototypeDiagnostics.Error("network", error); }
    }
#else
    private static void RevokeResumeOffers(Steering terminal)
    {
        foreach(var offer in ConsoleOffers)
            if(offer.Helm==terminal)offer.ResumeOperators?.Clear();
    }

    private static bool TryOffer(Steering helm,uint sequence,out ConsoleOffer offer,bool sameSelector=false)
    {
        for(int i=ConsoleOffers.Count-1;i>=0;i--)
        {
            offer=ConsoleOffers[i];
            // Direct belongs to a continuous period of manual or automatic control.
            // A rapid round trip can leave both periods inside the freshness window.
            if(sameSelector && ReferenceEquals(offer.Helm,helm) && !offer.Tactical && offer.Manual==helm.AutoPilot)
                return false;
            if(offer.Sequence==sequence)
                return ReferenceEquals(offer.Helm,helm) && ReferenceEquals(offer.Vessel,helm.ControlledSub) &&
                    offer.Tactical==TacticalBridge.IsTactical(helm) && NetworkTiming.Fresh(Timing.TotalTime,offer.Time);
        }
        offer=default;
        return false;
    }

    // Both native endpoints include the frame. Never interpret a missing frame
    // as permission to act on a different console state.
    private static bool TryReadOffer(IReadMessage message,Steering helm,out ConsoleOffer? offer)
    {
        offer=null;
        int remaining=message.LengthBits-message.BitPosition;
        if(!helm.HasPower)return Trace.Reject("unpowered",helm.Item.ID);
        if(remaining!=32)return Trace.Reject("frame-format",helm.Item.ID);
        uint frame=message.ReadUInt32();
        if(!TryOffer(helm,frame,out var current))return Trace.Reject("expired-or-revoked-frame",helm.Item.ID,frame);
        offer=current;
        return true;
    }

    // A return request is atomic. Reusing the vanilla end selector on the
    // client would dispatch a passage to the end of the map on packet loss.
    private static void RequestReturn(IReadMessage message, Client client, Steering helm)
    {
        if (message.LengthBits-message.BitPosition!=48 || !helm.HasPower ||
            !AutopilotScope.Recheck(helm) ||
            AutopilotScope.Carrier(helm) is not {} carrier || message.ReadUInt16()!=carrier.ID) return;
        uint frame=message.ReadUInt32();
        if (!ReturnOffers.Any(o=>o.Sequence==frame && ReferenceEquals(o.Helm,helm) &&
            ReferenceEquals(o.Vessel,helm.ControlledSub) && ReferenceEquals(o.Carrier,carrier) &&
            NetworkTiming.Fresh(Timing.TotalTime,o.Time)) || !PrototypeRuntime.CanRequestNetworkMode(helm,true)) return;
        if (TacticalBridge.IsTactical(helm))
        {
            TacticalBridge.SetMode(helm,3);
            return;
        }
        // The runtime sets the selector and marks it for native replication.
        if (PrototypeRuntime.RequestNavigationMode(helm,3)) helm.user=client.Character;
    }

    // Recovery may have to put the saved selector back before the paired
    // operator request arrives. Keep the actual native event only on fresh
    // offers from this post, and only for one identifiable operator.
    internal static void PairProtectedMode(Steering terminal)
    {
        if(ApplyPendingMode(terminal) || GameMain.Server==null || TacticalBridge.IsTactical(terminal) ||
            terminal.LevelStartSelected==terminal.LevelEndSelected)return;
        RestoredSelector? observed=null;
        foreach(var client in GameMain.Server.ConnectedClients)
        {
            if(client.Character is not {} actor || !OperatorNetwork.IsCurrentOperator(terminal,actor))continue;
            if(observed!=null){observed=null;break;}
            observed=new(client,actor,terminal.LevelStartSelected?2:1);
        }
        for(int i=0;i<ConsoleOffers.Count;i++)
        {
            var offer=ConsoleOffers[i];
            if(offer.Helm==terminal && offer.Vessel==terminal.ControlledSub && !offer.Tactical &&
                NetworkTiming.Fresh(Timing.TotalTime,offer.Time))ConsoleOffers[i]=offer with { Restored=observed };
        }
    }

    // Wait for the real mode, never synthesize a native steering event.
    private static bool ApplyPendingMode(Steering terminal)
    {
        ushort id=terminal.Item.ID;
        if (!PendingModes.TryGetValue(id,out var pending)) return false;
        double age=Timing.TotalTime-pending.Time;
        if (!(age is >= 0 and <= 1.5) || terminal!=pending.Helm || terminal.ControlledSub!=pending.Vessel ||
            terminal.Item.Removed || !terminal.HasPower || TacticalBridge.IsTactical(terminal) ||
            GameMain.Server==null || !GameMain.Server.ConnectedClients.Contains(pending.Client) ||
            !Received.TryGetValue(pending.Client,out var latest) || latest.ModeSequence!=pending.Sequence ||
            pending.Client.Character!=pending.Actor || !OperatorNetwork.IsCurrentOperator(terminal,pending.Actor) ||
            !OperatorNetwork.CanAccess(terminal,pending.Client) ||
            (pending.Frame is {} frame && !TryOffer(terminal,frame,out _)) ||
            !PrototypeRuntime.CanRequestNetworkMode(terminal,pending.Frame.HasValue))
        {
            PendingModes.Remove(id);
            return false;
        }
        bool matches=pending.Mode switch
        {
            0=>terminal.AutoPilot && terminal.MaintainPos,
            1=>PrototypeRuntime.Selected(terminal) && terminal.LevelEndSelected && !terminal.LevelStartSelected,
            2=>PrototypeRuntime.MissionSelected(terminal) && !terminal.LevelEndSelected,
            _=>false
        };
        if (!matches) return false;
        PendingModes.Remove(id);
        return PrototypeRuntime.RequestNavigationMode(terminal,pending.Mode);
    }

    private static void ReceiveRequest(IReadMessage message, Client client)
    {
        if (!active || GameMain.Server == null || Level.Loaded == null || client == null || !GameMain.Server.ConnectedClients.Contains(client)) return;
        Context();
        var previous=Received.GetOrCreateValue(client);
        if(!previous.Take(Timing.TotalTime)){Trace.Reject("rate-limit");return;}
        try
        {
            if (message.ReadByte() != Version) {Trace.Reject("protocol");return;}
            string stream = message.ReadString(), seed = message.ReadString(); uint request = message.ReadUInt32();
            ushort terminalId = message.ReadUInt16(), vessel = message.ReadUInt16();
            byte action = message.ReadByte(); int selected = message.ReadInt32(), target = message.ReadInt32();
            void Reject(string reason)=>Trace.Reject(reason,terminalId,request);
            if(stream!=Stream+round || seed!=Level.Loaded.Seed){Reject("session-or-level");return;}
            if(action is 3 or 5 && message.BitPosition!=message.LengthBits){Reject("request-format");return;}
            if(request<=previous.Sequence){Reject("old-request");return;}
            bool departure=action is (byte)PassageAction.LeaveCrew or (byte)PassageAction.LeaveForExit;
            if(action is <1 or >(byte)PassageAction.LeaveForExit ||
                departure && !OperatorNetwork.SupportsDeparture(client)){Reject("unknown-action");return;}
            previous.Sequence=request;
            bool editor=departure || action is (byte)PassageAction.Visit or (byte)PassageAction.Route or (byte)PassageAction.Direct;
            bool detailed=action>ResumeAfterDescent && OperatorNetwork.SupportsReceipts(client);
            void Reply(bool ok)
            {
                if(editor && detailed)ReplyPassage(client,terminalId,vessel,request,ok);
            }
            if (Entity.FindEntityByID(terminalId) is not Item item || item.Removed || TacticalBridge.Resolve(item) is not { } terminal ||
                !AutopilotScope.Allows(terminal) || terminal.ControlledSub?.ID != vessel){Reject("terminal-or-vessel");Reply(false);return;}
            if(!OperatorNetwork.IsCurrentOperator(terminal,client.Character)){Reject("not-operator");Reply(false);return;}
            if(!OperatorNetwork.CanAccess(terminal,client)){Reject("no-terminal-access");Reply(false);return;}
            Trace.Received(terminalId,request);
            if(action is CouplePort or ReleasePort)
            {
                if(client.Character is not {} operatorActor ||
                    !TryReadOffer(message,terminal,out var offered) || !offered.HasValue ||
                    !PrototypeRuntime.ApplyPortCommand(terminal,target,action==ReleasePort,operatorActor))
                    Reject("port-command-unavailable");
                return;
            }
            if(action>ResumeAfterDescent)
            {
                bool applied=OperatorNetwork.SupportsItinerary(client) &&
                    AutopilotScope.Recheck(terminal) && HandlePassage(message,terminal,(PassageAction)action,target,detailed,client);
                if(!applied)Reject("plan-changed");
                Reply(applied);
                return;
            }
            if(action==ResumeAfterDescent)
            {
                if(!TryReadOffer(message,terminal,out var offered))return;
                if(offered is not {} offer || !offer.View.IsEmergencyResume || client.Character is not {} actor ||
                    offer.ResumeOperators?.Contains((client,actor))!=true || target!=-1 ||
                    !AutopilotScope.Recheck(terminal) || PrototypeRuntime.Standby(terminal)){Reject("resume-unavailable");return;}
                var current=PrototypeRuntime.GetConsole(terminal);
                if(!current.IsEmergencyResume || offer.Revision!=PrototypeRuntime.MissionCatalogueRevision() ||
                    SelectedId(offer.View)!=selected || SelectedId(current)!=selected ||
                    offer.View.Mode!=current.Mode || offer.View.Goal!=current.Goal ||
                    !offer.View.Missions.SequenceEqual(current.Missions)){Reject("resume-offer-changed");return;}
                if(!PrototypeRuntime.ResumeAfterDescent(terminal))Reject("resume-unavailable");
                return;
            }
            if (action == 6)
            {
                if (target is < 0 or > 3 || TacticalBridge.IsTactical(terminal) || client.Character is not {} actor) return;
                if (target==3)
                {
                    RequestReturn(message,client,terminal);
                    return;
                }
                if(!TryReadOffer(message,terminal,out var offered) ||
                    !PrototypeRuntime.CanRequestNetworkMode(terminal,offered.HasValue))return;
                previous.ModeSequence=request;
                if(offered?.Restored is {} restored && restored.Client==client && restored.Actor==actor &&
                    restored.Mode==target && PrototypeRuntime.Selected(terminal) &&
                    PrototypeRuntime.TryContext(terminal.ControlledSub,out var c) && c.Owner==terminal)
                {
                    if(!PrototypeRuntime.RequestNavigationMode(terminal,target))return;
                    if(target==2)terminal.SetDestinationLevelStart();
                    else terminal.SetDestinationLevelEnd();
                    terminal.unsentChanges=true;
                    return;
                }
                PendingModes[terminalId]=new(client,actor,terminal,terminal.ControlledSub,request,target,Timing.TotalTime,offered?.Sequence);
                ApplyPendingMode(terminal);
                return;
            }
            if (action == 5)
            {
                if (TacticalBridge.IsTactical(terminal)) PrototypeRuntime.ApplyTacticalDock(terminal, target);
                return;
            }
            if (action == 4)
            {
                if (!TacticalBridge.IsTactical(terminal) || target is < 0 or > 3 ||
                    message.LengthBits-message.BitPosition<8 || message.ReadByte()!=TacticalBridge.LocalMode(terminal)) return;
                if (target==3) RequestReturn(message,client,terminal);
                else if(TryReadOffer(message,terminal,out var offered) &&
                    PrototypeRuntime.CanRequestNetworkMode(terminal,offered.HasValue))TacticalBridge.SetMode(terminal,target);
                return;
            }
            bool freshOffer=false;
            if(action is 1 or 2)
            {
                if(!TryReadOffer(message,terminal,out var offered))return;
                if(offered is not {} offer || offer.Revision!=PrototypeRuntime.MissionCatalogueRevision() ||
                   SelectedId(offer.View)!=selected ||
                   (action==1 ? !offer.View.CanContinue || offer.View.IsEmergencyResume : !PublishedRows(offer.View).Any(m=>m.Id==target)))
                {Reject("catalogue-changed");return;}
                freshOffer=true;
            }
            var snapshot = PrototypeRuntime.GetConsole(terminal);
            if (SelectedId(snapshot) != selected){Reject("selection-changed");return;}
            if (action == 1 && snapshot.CanContinue && !snapshot.IsEmergencyResume) PrototypeRuntime.Continue(terminal);
            else if (action == 2 && snapshot.Missions.Any(m => m.Id == target)) PrototypeRuntime.SelectMissionRequest(terminal,target,freshOffer);
            else if(action==3 && target>0 && snapshot.IceToken==target && PrototypeRuntime.Selected(terminal))
                PrototypeRuntime.ApproveIceFire(terminal,target);
        }
        catch (Exception error) { Trace.Reject("request-error");PrototypeDiagnostics.Error("network-request", error); }
    }
#endif
}
