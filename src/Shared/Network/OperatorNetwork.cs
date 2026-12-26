using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace EnhancedAutopilot.Prototype;

// A separate settings channel leaves the validated motion/console codec unchanged.
// Replies carry a client context nonce and revision; selections are never applied optimistically.
internal static class OperatorNetwork
{
    private const byte Version = 4;
    // Optional suffix of a read-only v4 query. Older peers ignore the suffix
    // and still return the normal settings view.
    private const byte RefreshTag=0xEA;
    // On a read, v4 has no option to edit. Use that otherwise ignored key
    // byte to request the extension, leaving the optional refresh suffix intact.
    private const byte DescentTag=0xEB;
    private const byte ItineraryTag=0xEC;
    // The expected revision is only meaningful for edits. Reads advertise the
    // snapshot capability in the unused slot without changing the v4 frame size.
    private const uint ReceiptCapability=0x45410901;
    private const uint DepartureCapability=0x45410B01;
    private static readonly SyncTrace Trace=new();
    internal static IEnumerable<string> Rejections(ushort? helm)=>Trace.Refusals("settings",helm);
    private static bool active;
    private static object? session, level;
#if CLIENT
    private static object? connection;
    private static Character? operatorCharacter;
    private sealed record Entry(string Epoch, uint Sequence, ushort Vessel, OperatorView View, double Received, double RoundTrip);
    // Two independently throttled request kinds at 10 Hz, retained for at most 5 s.
    private readonly record struct Ticket(uint Sequence, ushort Helm, ushort Vessel, bool Change, double Sent, bool Metadata);
    private static readonly Ticket[] tickets = new Ticket[128];
    private static readonly Queue<string> retiredEpochs = new();
    private static string? currentEpoch;
    private static uint latestReply;
    private static readonly Dictionary<ushort, Entry> cache = new();
    private static readonly Dictionary<ushort, OperatorPending> changes = new();
    private static string nonce = Guid.NewGuid().ToString("N");
    private static uint sequence;
    private static double lastPoll = double.NegativeInfinity, lastChange = double.NegativeInfinity;
    private static readonly Dictionary<ushort,(Steering Helm,Submarine Vessel,double First,double Last)> polled = new();
    private static (ushort Helm,ushort Vessel,uint Sequence,double Time)? refresh;
    private static (Steering Helm,Submarine Vessel,Character Actor)? queued;
    private static double lastRefresh=double.NegativeInfinity;
    private static string? peerVersion;
    private static (string Tag,uint Frame,double Time)? peerReport;
    private static double lastDiscovery=double.NegativeInfinity;
    private static bool metadataConfirmed,plainReadDue;
    internal static bool HasReply { get { Context(); return cache.Count!=0; } }
    // A remote terminal can switch directly from A to B and back between
    // two polls. Revoke A's in-flight edits as soon as the binding changes.
    private static void CheckBinding(Steering terminal)
    {
        Context();
        ushort id=terminal.Item.ID;
        if(polled.TryGetValue(id,out var poll) && (poll.Helm!=terminal || poll.Vessel!=terminal.ControlledSub ||
           terminal.Item.Removed || !AutopilotScope.Allows(terminal)))
        {
            polled.Remove(id);
            changes.Remove(id);
            cache.Remove(id);
            for(int i=0;i<tickets.Length;i++)if(tickets[i].Helm==id)tickets[i]=default;
            if(refresh?.Helm==id)refresh=null;
            if(queued?.Helm.Item.ID==id)queued=null;
        }
    }

    internal static string MissingSettingsNotice(Steering terminal,ConsoleSnapshot console)
    {
        if(console.SyncNotice is {} notice)return notice;
        if(console.Stale)return "Status.Connection.Unstable";
        CheckBinding(terminal);
        return polled.TryGetValue(terminal.Item.ID,out var poll) && terminal.ControlledSub==poll.Vessel &&
            Timing.TotalTime-poll.Last is >=0 and <=2.5 && Timing.TotalTime-poll.First>=NetworkTiming.DisplaySeconds &&
            (!cache.TryGetValue(terminal.Item.ID,out var view) || view.Vessel!=poll.Vessel.ID ||
             Timing.TotalTime-view.Received>=NetworkTiming.DisplaySeconds)
            ? "Status.Connection.Reselect" : "Unavailable";
    }
#else
    private static string epoch = Guid.NewGuid().ToString("N");
    private sealed record Requests(string Nonce,uint PollId,uint ChangeId,double Poll,double Change,
        Queue<string>? Retired=null,bool DescentSettings=false,bool Itinerary=false,bool Receipts=false,bool Departure=false);
    internal static bool SupportsDeparture(Client client)=>received.TryGetValue(client,out var state) && state.Departure;
    internal static bool SupportsItinerary(Client client)=>received.TryGetValue(client,out var state) && state.Itinerary;
    internal static bool SupportsReceipts(Client client)=>received.TryGetValue(client,out var state) && state.Receipts;
    private static readonly Dictionary<Client,Requests> received = new();
    // Selection may outlive access by a frame. Resolve access to the actual
    // console, including a remote drone post, just as Steering.ServerEventRead does.
    internal static bool CanAccess(Steering terminal,Client client) =>
        !terminal.Item.Removed && Using(terminal,client.Character) && terminal.Item.CanClientAccess(client);
#endif
    private static bool Using(Steering terminal,Character? actor) =>
        terminal.Item.Condition>0 && actor is { Removed:false,IsDead:false,IsIncapacitated:false } &&
        (actor.SelectedItem==terminal.Item || actor.SelectedSecondaryItem==terminal.Item);
    internal static bool IsCurrentOperator(Steering terminal,Character? actor) =>
        Using(terminal,actor) && (terminal.user==actor || !Using(terminal,terminal.user));
    internal static void ResetCaches()
    {
        ReleaseRound();
        session=GameMain.GameSession;level=Level.Loaded;
#if CLIENT
        connection=GameMain.Client;operatorCharacter=Character.Controlled;
#endif
    }

    internal static void ReleaseRound()
    {
        session=level=null;
        Trace.Clear();
#if CLIENT
        connection=null;operatorCharacter=null;
        Array.Clear(tickets); retiredEpochs.Clear(); currentEpoch=null; latestReply=0;
        queued=null;refresh=null;lastRefresh=lastDiscovery=double.NegativeInfinity;peerVersion=null;peerReport=null;metadataConfirmed=plainReadDue=false;
        cache.Clear(); changes.Clear(); polled.Clear(); sequence = 0; nonce = Guid.NewGuid().ToString("N"); lastPoll = lastChange = double.NegativeInfinity;
#else
        received.Clear(); epoch = Guid.NewGuid().ToString("N");
#endif
    }
    private static bool Current => ReferenceEquals(session,GameMain.GameSession) && ReferenceEquals(level,Level.Loaded)
#if CLIENT
            && ReferenceEquals(connection,GameMain.Client) && ReferenceEquals(operatorCharacter,Character.Controlled)
#endif
            ;
    private static void Context()
    {
        if(!Current)ResetCaches();
    }
    internal static void Initialize()
    {
        if (active) return;
        ResetCaches();
#if CLIENT
        NativeTransport.Listen(NativeHeader.OperatorState, Receive);
#else
        NativeTransport.Listen(NativeHeader.OperatorQuery, ReceiveQuery);
#endif
        active = true;
    }
    internal static void Dispose() { active = false; ReleaseRound(); }
    internal static string Describe(Steering? helm)
    {
        if(!Current)return $"settings v{Version} active={active} context=changed";
        string info=$"settings v{Version} active={active} {Trace}";
#if CLIENT
        info+=$" server={peerVersion??"unknown"}";
        if(peerVersion!=null)info+=peerVersion==Mod.Version?" build=match":" build=different";
        if(peerReport is {} meta)
            info+=$" roundTag={meta.Tag} tagSource=settings metadataFrame={meta.Frame} metadataAge={SyncTrace.Age(meta.Time)}";
        if(helm!=null)
        {
            ushort id=helm.Item.ID;
            bool polledHere=polled.TryGetValue(id,out var poll) && poll.Helm==helm && poll.Vessel==helm.ControlledSub;
            info+=" poll="+(polledHere?SyncTrace.Age(poll.Last):"none");
            if(polledHere && cache.TryGetValue(id,out var entry) && entry.Vessel==helm.ControlledSub?.ID)
                info+=$" reply={SyncTrace.Age(entry.Received)} seq={entry.Sequence} rev={entry.View.Revision} profile={entry.View.Options.Profile} rtt={entry.RoundTrip*1000:0}ms selected={(Inspect(helm)==null?"stale":"fresh")}";
            else info+=" reply=none";
            if(refresh is {} pending && pending.Helm==id && pending.Vessel==helm.ControlledSub?.ID)
                info+=$" refresh={(NetworkTiming.Displayable(Timing.TotalTime,pending.Time)?"pending":"timeout")}";
        }
#endif
        return info;
    }
    internal static OperatorView? Inspect(Steering terminal)
    {
#if CLIENT
        if(!Current || terminal.Item.Removed || !polled.TryGetValue(terminal.Item.ID,out var poll) ||
            poll.Helm!=terminal || poll.Vessel!=terminal.ControlledSub || !AutopilotScope.Allows(terminal))return null;
        return Cached(terminal);
#else
        return null;
#endif
    }
    internal static OperatorView? Read(Steering terminal)
    {
#if CLIENT
        CheckBinding(terminal);
        return Cached(terminal);
#else
        return OperatorControl.GetAuthorityView();
#endif
    }
#if CLIENT
    private static OperatorView? Cached(Steering terminal)
    {
        if (cache.TryGetValue(terminal.Item.ID, out var entry) && entry.Vessel == terminal.ControlledSub?.ID && Timing.TotalTime - entry.Received is >=0 and <=2.5)
            return entry.View;
        return null;
    }
#endif
    internal static void Poll(Steering terminal)
    {
#if CLIENT
        if (!active || GameMain.Client == null || Level.Loaded == null) return;
        CheckBinding(terminal);
        if(queued is {} request && request.Helm==terminal)
        {
            if(Timing.TotalTime-lastRefresh is not (>=0 and <=1) || request.Actor!=Character.Controlled ||
                terminal.Item.Removed || terminal.ControlledSub!=request.Vessel || !AutopilotScope.Allows(terminal) ||
                !IsCurrentOperator(terminal,request.Actor))queued=null;
            else
            {
                if(!NetworkTiming.MaySend(Timing.TotalTime,lastPoll))return;
                queued=null;
                Mod.Log("ea_resync "+RequestFreshView(terminal));
                return;
            }
        }
        if(terminal.ControlledSub is not {} sub || !AutopilotScope.Allows(terminal) || terminal.Item.Removed)return;
        if(!(Character.Controlled?.SelectedItem == terminal.Item || Character.Controlled?.SelectedSecondaryItem == terminal.Item))return;
        // Polls and mutations are independently ordered. A delayed or missing
        // acknowledgement must not cause another console to lose its snapshot.
        double now=Timing.TotalTime;
        bool same=polled.TryGetValue(terminal.Item.ID,out var previous) && previous.Vessel==sub &&
            now-previous.Last is >=0 and <=2.5;
        if(same && now-previous.Last<.75)return;
        if(Send(terminal,false,default,0))polled[terminal.Item.ID]=(terminal,sub,same?previous.First:now,now);
#endif
    }
    internal static bool Request(Steering terminal, OptionKey key, int value)
    {
#if CLIENT
        Context();
        var id=terminal.Item.ID;
        if (!AutopilotScope.Allows(terminal))return Trace.Reject("terminal",id);
        if (!IsCurrentOperator(terminal,Character.Controlled))return Trace.Reject("not-operator",id);
        if (!OperatorOptions.IsSupported(key,value))return Trace.Reject("invalid-option",id);
        if (Status(terminal)==OptionRequestStatus.Pending)return Trace.Reject("change-pending",id);
        if (Read(terminal) is not {} view)return Trace.Reject("no-fresh-settings",id);
        if (key==OptionKey.MissionIce && view.Options.Profile==FlightProfile.Silent)return Trace.Reject("silent-profile",id);
        if (key==OptionKey.MissionDocking && !view.SupportsMissionDocking ||
            key==OptionKey.MissionIce && !view.SupportsMissionIce ||
            key is (OptionKey.DescentResponse or OptionKey.LandingPolicy) && !view.SupportsDescentSettings ||
            key is (OptionKey.Discovery or OptionKey.Finish) && !view.SupportsItinerary)
            return Trace.Reject("unsupported-option",id);
        return Send(terminal,true,key,value);
#else
        return false;
#endif
    }
    internal static OptionRequestStatus Status(Steering terminal)
    {
#if CLIENT
        CheckBinding(terminal);
        if (!changes.TryGetValue(terminal.Item.ID, out var pending)) return OptionRequestStatus.None;
        return pending.Status(Timing.TotalTime);
#else
        return OptionRequestStatus.Accepted;
#endif
    }
    internal static void WriteView(IWriteMessage message, OperatorView view)
    {
        message.WriteUInt32(view.Revision);
        message.WriteByte((byte)view.Options.Profile); message.WriteByte((byte)view.Options.Order);
        message.WriteByte((byte)view.Options.Resumption); message.WriteByte((byte)view.Options.Failure);
        message.WriteByte((byte)view.Options.Approach); message.WriteByte((byte)view.Options.DepartureDelay);
        message.WriteByte(view.Options.AudioEnabled ? (byte)1 : (byte)0); message.WriteByte((byte)view.Options.AudioVolume);
        message.WriteByte((byte)view.Options.Docking); message.WriteByte((byte)view.Options.DockingDelay);
        message.WriteByte((byte)view.Options.IceProtocol);
        // All earlier v4 prefixes remain byte-for-byte unchanged.
        if (!view.SupportsMissionDocking) return;
        message.WriteByte((byte)view.Options.MissionDocking);
        if (!view.SupportsMissionIce) return;
        message.WriteByte((byte)view.Options.MissionIce);
        if (!view.SupportsDescentSettings) return;
        message.WriteByte(DescentTag);
        message.WriteByte((byte)view.Options.DescentResponse);
        message.WriteByte((byte)view.Options.LandingPolicy);
        if(!view.SupportsItinerary)return;
        message.WriteByte(ItineraryTag);
        message.WriteByte((byte)view.Options.Discovery);
        message.WriteByte((byte)view.Options.Finish);
    }
    internal static OperatorView ReadView(IReadMessage message)=>ReadSettings(message,out _);
    private static OperatorView ReadSettings(IReadMessage message,out bool refresh)
    {
        uint revision = message.ReadUInt32();
        var profile = (FlightProfile)message.ReadByte();
        var order = (MissionOrder)message.ReadByte();
        var resumption = (RouteResumption)message.ReadByte();
        var failure = (MissionFailure)message.ReadByte();
        var approach = (TargetApproach)message.ReadByte();
        byte departureDelay = message.ReadByte();
        byte audio = message.ReadByte(), volume = message.ReadByte();
        if (audio > 1) throw new System.IO.InvalidDataException("Invalid audio flag");
        var docking = (DockingMode)message.ReadByte();
        byte dockingDelay = message.ReadByte();
        var ice = (IceProtocol)message.ReadByte();
        // Ignore the final partial byte of transport padding. A 2.3.0 server only approaches.
        bool supportsMissionDocking = message.LengthBits - message.BitPosition >= 8;
        var missionDocking = supportsMissionDocking ? (MissionDockingMode)message.ReadByte() : MissionDockingMode.ApproachOnly;
        bool supportsMissionIce = message.LengthBits - message.BitPosition >= 8;
        var missionIce = supportsMissionIce ? (MissionIceMode)message.ReadByte() : MissionIceMode.ClearPath;
        refresh=false;
        bool supportsDescent=false;
        var options = new OperatorOptions(profile, order, resumption, failure, approach, departureDelay,
            audio == 1, volume, docking, dockingDelay, ice) { MissionDocking = missionDocking, MissionIce = missionIce };
        if(message.LengthBits-message.BitPosition>=8)
        {
            // An older server may append navigation metadata right after
            // MissionIce. Never treat its tag or version as operator choices.
            byte tag=message.ReadByte();
            if(tag==RefreshTag)refresh=true;
            else
            {
                if(tag!=DescentTag || message.LengthBits-message.BitPosition<16)
                    throw new System.IO.InvalidDataException("Invalid descent settings extension");
                options=options with {DescentResponse=(DescentResponse)message.ReadByte(), LandingPolicy=(LandingPolicy)message.ReadByte()};
                supportsDescent=true;
            }
        }
        bool routes=false;
        if(supportsDescent && message.LengthBits-message.BitPosition>=8)
        {
            byte tag=message.ReadByte();
            if(tag==RefreshTag)refresh=true;
            else if(tag==ItineraryTag && message.LengthBits-message.BitPosition>=16)
            {
                options=options with{Discovery=(DiscoveryPolicy)message.ReadByte(),Finish=(RouteFinish)message.ReadByte()};
                routes=true;
            }
            else throw new System.IO.InvalidDataException("Invalid route settings extension");
        }
        if (!options.IsValid) throw new System.IO.InvalidDataException("Invalid or unsupported operator state");
        return new(options, revision) { SupportsMissionDocking = supportsMissionDocking, SupportsMissionIce = supportsMissionIce,
            SupportsDescentSettings=supportsDescent,SupportsItinerary=routes };
    }
#if CLIENT
    internal static string Refresh(Steering terminal)
    {
        CheckBinding(terminal);
        if(!active || GameMain.Client?.GameStarted!=true || Level.Loaded==null)return "offline";
        if(terminal.Item.Removed || terminal.ControlledSub==null || !AutopilotScope.Allows(terminal))return "no-vessel";
        if(Character.Controlled is not {} actor || !IsCurrentOperator(terminal,actor))return "not-operator";
        double now=Timing.TotalTime;
        if(now-lastRefresh<2)return "throttled (wait 2s)";
        lastRefresh=now;
        // An ordinary poll in this frame must not make the first F3 command
        // fail, or bypass the server rate limit. Recheck ownership at dispatch.
        if(!NetworkTiming.MaySend(now,lastPoll))
        {
            queued=(terminal,terminal.ControlledSub,actor);
            return "queued";
        }
        queued=null;
        return RequestFreshView(terminal);
    }

    private static string RequestFreshView(Steering terminal)
    {
        double now=Timing.TotalTime;
        if(!Send(terminal,false,default,0,true))return "unavailable";
        polled[terminal.Item.ID]=(terminal,terminal.ControlledSub,now,now);
        return $"requested helm={terminal.Item.ID} seq={sequence}";
    }

    private static bool Send(Steering terminal, bool change, OptionKey key, int value,bool manual=false)
    {
        if (!AutopilotScope.Allows(terminal) || !active || GameMain.Client == null || Level.Loaded == null || terminal.ControlledSub == null)
            return change && Trace.Reject("offline",terminal.Item.ID);
        if (!NetworkTiming.MaySend(Timing.TotalTime,change?lastChange:lastPoll))
            return change && Trace.Reject("rate-limit",terminal.Item.ID);
        cache.TryGetValue(terminal.Item.ID, out var old);
        sequence++;
        ref var ticket=ref tickets[sequence%tickets.Length];
        if(change)lastChange=Timing.TotalTime;else lastPoll=Timing.TotalTime;
        OperatorPending? pending=null;
        try
        {
            var message = new WriteOnlyMessage();
            message.WriteByte(Version); message.WriteString(nonce); message.WriteString(change ? old!.Epoch : "");
            message.WriteString(Level.Loaded.Seed); message.WriteUInt32(sequence);
            message.WriteUInt16(terminal.Item.ID); message.WriteUInt16(terminal.ControlledSub.ID);
            // Keep the first exchange and legacy plain retries byte-for-byte
            // compatible. Only opt in after authenticated server discovery.
            bool departure=System.Version.TryParse(peerVersion,out var version) && version>=new System.Version(2,9,3);
            message.WriteBoolean(change); message.WriteUInt32(change ? old!.View.Revision :
                departure ? DepartureCapability : ReceiptCapability);
            message.WriteByte(change?(byte)key:DescentTag); message.WriteInt32(change?value:ItineraryTag);
            if (change)
            {
                if (!changes.TryGetValue(terminal.Item.ID, out pending)) changes[terminal.Item.ID] = pending = new();
                if(!old!.View.Options.TryChange(key,value,out var desired))return false;
                uint revision=desired==old.View.Options?old.View.Revision:unchecked(old.View.Revision+1);
                if(!pending.Begin(sequence,Timing.TotalTime,old.Epoch,old.View with { Options=desired, Revision=revision }))return false;
            }
            // Piggyback discovery on an ordinary read. A v4 peer without this
            // optional extension still answers and needs no further probes.
            // Leave plain reads between attempts for older servers which drop extended requests.
            bool metadata=!change && (manual || !plainReadDue && !metadataConfirmed &&
                Timing.TotalTime-lastDiscovery is not (>=0 and <5));
            if(metadata)message.WriteByte(RefreshTag);
            ticket=new(sequence,terminal.Item.ID,terminal.ControlledSub.ID,change,Timing.TotalTime,metadata);
            NativeTransport.Send(NativeHeader.OperatorQuery, message);
            if(!change)plainReadDue=metadata;
            if(metadata)lastDiscovery=Timing.TotalTime;
        }
        catch
        {
            ticket=default;
            pending?.Complete(sequence,false,Timing.TotalTime);
            Trace.Reject("send-error",terminal.Item.ID,sequence);
            return false;
        }
        if(manual)refresh=(terminal.Item.ID,terminal.ControlledSub.ID,sequence,Timing.TotalTime);
        Trace.Sent(terminal.Item.ID,sequence);
        return true;
    }
    private static void Receive(IReadMessage message)
    {
        if (!active || GameMain.Client == null) return;
        try
        {
            Context();
            if (message.ReadByte() != Version) {Trace.Reject("protocol");return;}
            string replyNonce = message.ReadString(), serverEpoch = message.ReadString(), seed = message.ReadString();
            uint response = message.ReadUInt32(); ushort id = message.ReadUInt16(), vessel = message.ReadUInt16();
            void Reject(string reason)=>Trace.Reject(reason,id,response);
            if(replyNonce!=nonce || serverEpoch.Length!=32 || Level.Loaded?.Seed!=seed){Reject("session-or-level");return;}
            if(response==0 || response>sequence){Reject("sequence");return;}
            if(Entity.FindEntityByID(id) is not Item item || item.Removed || TacticalBridge.Resolve(item) is not {} terminal || !AutopilotScope.Allows(terminal))
            {Reject("terminal");return;}
            CheckBinding(terminal);
            if(terminal.ControlledSub?.ID!=vessel){Reject("vessel");return;}
            bool change = message.ReadBoolean(), accepted = message.ReadBoolean();
            ref var ticket=ref tickets[response%tickets.Length];
            if(ticket.Sequence!=response || ticket.Helm!=id || ticket.Vessel!=vessel || ticket.Change!=change)
            {Reject("unmatched-reply");return;}
            if(!NetworkTiming.Displayable(Timing.TotalTime,ticket.Sent)){Reject("expired-reply");return;}
            bool restart=currentEpoch!=null && currentEpoch!=serverEpoch;
            if(restart && (response<=latestReply || retiredEpochs.Contains(serverEpoch))){Reject("old-session");return;}
            var view = ReadSettings(message,out bool metadata);
            if(!metadata && message.LengthBits-message.BitPosition>=8)
            {
                if(message.ReadByte()!=RefreshTag){Reject("refresh-format");return;}
                metadata=true;
            }
            if(metadata && (!ticket.Metadata || change || !accepted)){Reject("unexpected-metadata");return;}
            if(!metadata && message.BitPosition!=message.LengthBits){Reject("state-format");return;}
            // A later poll may arrive before this acknowledgement; correlate the request
            // before deciding whether its older state snapshot can replace the cache.
            if (change && changes.TryGetValue(id, out var pending))
            {
                pending.Complete(response,accepted,Timing.TotalTime,serverEpoch,view);
                if(!accepted)Reject("change-rejected");
            }
            bool manual=!change && accepted && refresh is {} sent && sent.Helm==id && sent.Vessel==vessel &&
                sent.Sequence==response && NetworkTiming.Displayable(Timing.TotalTime,sent.Time);
            cache.TryGetValue(id,out var old);
            if(restart || old?.Vessel!=vessel)old=null;
            bool superseded=old!=null && old.Epoch==serverEpoch &&
                (view.Revision<old.View.Revision || view.Revision==old.View.Revision && response<=old.Sequence);
            // A delayed refresh can confirm the read, never roll back a newer poll
            // or renew its timestamp. A retired epoch cannot confirm anything.
            if(superseded && !manual){Reject("old-reply");return;}
            string? confirmedVersion=null;
            (string Tag,uint Frame,double Time)? diagnostic=null;
            if(metadata)
            {
                string version=message.ReadString(),stream=message.ReadString();
                uint frame=message.ReadUInt32();
                if(version.Length>32 || !System.Version.TryParse(version,out _) || stream.Length!=64 ||
                    !stream.All(char.IsAsciiHexDigit) || message.LengthBits!=message.BitPosition)
                {Reject("refresh-format");return;}
                confirmedVersion=version;
                diagnostic=(PrototypeNetwork.ReportTag(stream),frame,Timing.TotalTime);
                if(manual)PrototypeNetwork.ConfirmSource(stream,frame);
            }
            // The server epoch belongs to the whole connection, not a single console.
            if(restart)
            {
                retiredEpochs.Enqueue(currentEpoch!);
                if(retiredEpochs.Count>16)retiredEpochs.Dequeue();
                cache.Clear(); changes.Clear();
            }
            if(restart){peerVersion=null;peerReport=null;metadataConfirmed=plainReadDue=false;lastDiscovery=double.NegativeInfinity;}
            if(ticket.Metadata && accepted){peerVersion=confirmedVersion;peerReport=diagnostic;metadataConfirmed=true;}
            currentEpoch=serverEpoch;
            latestReply=Math.Max(latestReply,response);
            if(!superseded)cache[id] = new(serverEpoch, Math.Max(response,old?.Sequence??0), vessel, view,
                Timing.TotalTime,Timing.TotalTime-ticket.Sent);
            ticket=default;
            Trace.Received(id,response);
            if(manual)
            {
                refresh=null;
                Mod.Log($"ea_resync confirmed settings helm={id} rev={cache[id].View.Revision} server={peerVersion??"unknown"}. Check navigation with ea_sync.");
            }
        }
        catch (Exception error) { Trace.Reject("decode-error");PrototypeDiagnostics.Error("operator-state", error); }
    }
#else
    private static void ReceiveQuery(IReadMessage message, Client client)
    {
        if (!active || GameMain.Server == null || Level.Loaded == null || client == null || !GameMain.Server.ConnectedClients.Contains(client)) return;
        Context();
        if(received.Count>GameMain.Server.ConnectedClients.Count)
            foreach(var departed in received.Keys.Where(c=>!GameMain.Server.ConnectedClients.Contains(c)).ToArray())received.Remove(departed);
        if(!received.TryGetValue(client,out var old))old=new("",0,0,double.NegativeInfinity,double.NegativeInfinity);
        try
        {
            if (message.ReadByte() != Version) {Trace.Reject("protocol");return;}
            string clientNonce = message.ReadString(), expectedEpoch = message.ReadString(), seed = message.ReadString();
            uint request = message.ReadUInt32(); ushort id = message.ReadUInt16(), vessel = message.ReadUInt16();
            bool change = message.ReadBoolean(); uint revision = message.ReadUInt32();
            byte key = message.ReadByte(); int value = message.ReadInt32();
            void Reject(string reason)=>Trace.Reject(reason,id,request);
            if(!NetworkTiming.MaySend(Timing.TotalTime,change?old.Change:old.Poll)){Reject("rate-limit");return;}
            // Rate-limit even invalid payloads after the request kind is known.
            old=received[client]=change?old with{Change=Timing.TotalTime}:old with{Poll=Timing.TotalTime};
            int suffix=message.LengthBits-message.BitPosition;
            bool manual=!change && suffix==8 && message.ReadByte()==RefreshTag;
            if(suffix!=0 && !manual){Reject("query-format");return;}
            if(clientNonce.Length!=32 || expectedEpoch.Length is not (0 or 32) || Level.Loaded.Seed!=seed)
            {Reject("session-or-level");return;}
            if(request==0 || (old.Nonce==clientNonce ? request<=(change?old.ChangeId:old.PollId) :
                change || old.Retired?.Contains(clientNonce)==true))
            {Reject("old-request");return;}
            if(Entity.FindEntityByID(id) is not Item item || item.Removed || TacticalBridge.Resolve(item) is not {} terminal || !AutopilotScope.Allows(terminal))
            {Reject("terminal");return;}
            if(terminal.ControlledSub?.ID!=vessel){Reject("vessel");return;}
            if(change)received[client]=old with{ChangeId=request};
            if(client.Character is not {} actor || !Using(terminal,actor)){Reject("not-selected");return;}
            if(!CanAccess(terminal,client)){Reject("no-terminal-access");return;}
            Trace.Received(id,request);
            bool descent=change?old.DescentSettings:key==DescentTag;
            bool routes=change?old.Itinerary:descent && value==ItineraryTag;
            if(!change)
            {
                var retired=old.Retired;
                if(old.Nonce.Length!=0 && old.Nonce!=clientNonce)
                {
                    retired??=new();
                    retired.Enqueue(old.Nonce);
                    if(retired.Count>16)retired.Dequeue();
                }
                received[client]=old with{Nonce=clientNonce,PollId=request,Retired=retired,DescentSettings=descent,Itinerary=routes,
                    Receipts=routes && revision is ReceiptCapability or DepartureCapability,
                    Departure=routes && revision==DepartureCapability,
                    ChangeId=old.Nonce==clientNonce?old.ChangeId:0};
            }
            string refusal="";
            if(change)
            {
                if(!IsCurrentOperator(terminal,actor))refusal="not-operator";
                else if(expectedEpoch!=epoch)refusal="old-session";
                else if(!Enum.IsDefined(typeof(OptionKey),(int)key) ||
                    !descent && (OptionKey)key is (OptionKey.DescentResponse or OptionKey.LandingPolicy) ||
                    !routes && (OptionKey)key is (OptionKey.Finish or OptionKey.Discovery))refusal="unsupported-option";
                else OperatorControl.ChangeAuthoritative(revision,(OptionKey)key,value,out refusal);
            }
            bool accepted=refusal.Length==0;
            var reply = new WriteOnlyMessage();
            reply.WriteByte(Version); reply.WriteString(clientNonce); reply.WriteString(epoch); reply.WriteString(seed);
            reply.WriteUInt32(request); reply.WriteUInt16(id); reply.WriteUInt16(vessel);
            reply.WriteBoolean(change); reply.WriteBoolean(accepted);
            var view=OperatorControl.GetAuthorityView();
            WriteView(reply,view with {SupportsDescentSettings=descent,SupportsItinerary=routes});
            if(!accepted)Reject(refusal);
            if(manual)
            {
                reply.WriteByte(RefreshTag);
                reply.WriteString(Mod.Version);
                PrototypeNetwork.WriteSource(reply);
            }
            NativeTransport.SendToClient(client, NativeHeader.OperatorState, reply);
            Trace.Sent(id,request);
        }
        catch (Exception error) { Trace.Reject("query-error");PrototypeDiagnostics.Error("operator-query", error); }
    }
#endif
}
