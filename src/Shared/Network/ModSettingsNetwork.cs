using Barotrauma;
using Barotrauma.Networking;

namespace EnhancedAutopilot.Prototype;

internal enum ModMaintenanceAction : byte { DeleteJournals=3, RestoreDefaults, DeleteCalibrations }
internal enum ModMaintenanceStatus { Idle, Pending, Succeeded, Failed }

// Global settings have a separate channel: they do not require operating a helm.
internal static class ModSettingsNetwork
{
    private const byte PollSettings=0, RequireSonar=1, ImmersiveCalibration=2, CheckReceipt=6;
    private const double MaintenanceTimeout=12;
    private static bool active;
    private static object? session,level;
    private static ModMaintenanceStatus maintenance;
#if CLIENT
    private static object? client;
    private static string nonce=Guid.NewGuid().ToString("N"), epoch="";
    private static uint sequence, received, revision, pendingSequence;
    private static bool? required, immersive;
    private sealed record MaintenanceRequest(ModMaintenanceAction Action,string Nonce,uint Sequence,string Epoch,uint Revision,double Deadline);
    private static MaintenanceRequest? pendingMaintenance;
    private static ModMaintenanceAction? undisplayed;
    private const double ReceiptPollSeconds=3;
    private static byte pendingSetting;
    private static bool pendingValue;
    internal static bool ChangePending=>pendingSetting!=0;
    internal static bool ChangeFailed {get;private set;}
    internal static ModMaintenanceAction? MaintenanceForDisplay {get{Context();return undisplayed;}}
    internal static void MarkMaintenanceDisplayed()
    {
        if(maintenance is ModMaintenanceStatus.Succeeded or ModMaintenanceStatus.Failed)undisplayed=null;
    }
    private static double nextPoll, pendingUntil, nextChange;
    private static double? firstUnansweredPoll,lastReply;
    internal static bool ReadTimedOut
    {
        get { Context();return firstUnansweredPoll is {} since && Timing.TotalTime-since>=NetworkTiming.DisplaySeconds; }
    }
    // Exporting diagnostics must not advance a pending settings request or reset a session.
    internal static bool? InspectImmersiveCalibration() => GameMain.Client==null ? Mod.Settings.ImmersiveCalibration :
        ReferenceEquals(client,GameMain.Client) && ReferenceEquals(session,GameMain.GameSession) &&
        ReferenceEquals(level,Level.Loaded) && lastReply is {} receivedAt &&
        NetworkTiming.Displayable(Timing.TotalTime,receivedAt) ? immersive : null;

    // Closing a panel must not cancel an in-flight reset. Never request a
    // new operation here, or resume routine polling with the menu closed.
    internal static void MaintainReceipt()
    {
        if(!active || pendingMaintenance==null)return;
        Context();
        if(pendingMaintenance!=null && Timing.TotalTime>=pendingUntil)Poll();
    }

    private static void Context()
    {
        bool newConnection=!ReferenceEquals(client,GameMain.Client);
        if(newConnection || !ReferenceEquals(session,GameMain.GameSession) || !ReferenceEquals(level,Level.Loaded))
        {
            // A new round needs a fresh settings snapshot. Only the receipt of
            // a confirmed maintenance request belongs to the whole connection.
            ReleaseRound();
            client=GameMain.Client;session=GameMain.GameSession;level=Level.Loaded;
            if(newConnection && pendingMaintenance==null)
            {
                undisplayed=null;maintenance=ModMaintenanceStatus.Idle;
            }
        }
        double now=Timing.TotalTime;
        if(lastReply is {} receivedAt && !NetworkTiming.Displayable(now,receivedAt))
        {
            required=immersive=null;lastReply=null;
        }
        if(pendingMaintenance is {} work && (newConnection || now>=work.Deadline))
        {
            pendingMaintenance=null;maintenance=ModMaintenanceStatus.Failed;
            pendingSequence=0;pendingUntil=nextPoll=0;
        }
        if(pendingSetting!=0 && now>=pendingUntil)
        {
            ChangeFailed=true;pendingSequence=pendingSetting=0;pendingUntil=nextPoll=0;
        }
    }
#else
    private static string epoch=Guid.NewGuid().ToString("N");
    private static uint revision;
    private readonly record struct RequestState(uint Sequence,double Time,double ChangeTime,string Nonce,Queue<string>? Retired);
    private static readonly Dictionary<Client,RequestState> requests=new();
    private readonly record struct Snapshot(string Epoch,uint Revision,bool Required,bool Immersive);
    private static Snapshot Current=>new(epoch,revision,Mod.Settings.RequireSonar,Mod.Settings.ImmersiveCalibration);
    private readonly record struct MaintenanceReceipt(string Nonce,uint Sequence,byte Action,uint ExpectedRevision,bool Done,Snapshot State,double Deadline,double LastProbe);
    private static readonly Dictionary<Client,MaintenanceReceipt> maintenanceReceipts=new(ReferenceEqualityComparer.Instance);
    private static object? server;
#endif
    internal static bool CanChange
    {
        get
        {
#if CLIENT
            Context();
            return GameMain.Client==null || GameMain.Client.HasPermission(ClientPermissions.ManageSettings)&&pendingMaintenance==null&&Timing.TotalTime>=pendingUntil&&Timing.TotalTime>=nextChange;
#else
            return true;
#endif
        }
    }
    internal static bool? ReadRequiredSonar()
    {
#if CLIENT
        Context();
        if(GameMain.Client!=null)return required;
#endif
        return Mod.Settings.RequireSonar;
    }
    internal static bool? ReadImmersiveCalibration()
    {
#if CLIENT
        Context();
        if(GameMain.Client!=null)return immersive;
#endif
        return Mod.Settings.ImmersiveCalibration;
    }
    internal static void Poll()
    {
#if CLIENT
        Context();
        if(!active||GameMain.Client==null||Timing.TotalTime<nextPoll||Timing.TotalTime<pendingUntil)return;
        if(pendingMaintenance is {} pending)
        {
            // Only a new confirmation may send another destructive command.
            // A legacy server ignores this read-only operation.
            pendingUntil=Timing.TotalTime+ReceiptPollSeconds;
            Send(CheckReceipt,false,pending.Sequence,pending.Epoch,pending.Revision,pending.Nonce);
            return;
        }
        firstUnansweredPoll??=Timing.TotalTime;
        Send(PollSettings,false);nextPoll=Timing.TotalTime+.75;
#endif
    }
    internal static bool RequestRequiredSonar(bool value)
        =>RequestChange(RequireSonar,value);
    internal static bool RequestImmersiveCalibration(bool value)
        =>RequestChange(ImmersiveCalibration,value);
    internal static ModMaintenanceStatus ReadMaintenance()
    {
#if CLIENT
        Context();
#endif
        return maintenance;
    }

    internal static bool RequestMaintenance(ModMaintenanceAction action)
    {
        if(!Enum.IsDefined(action))return false;
#if CLIENT
        Context();
        if(GameMain.Client!=null)
        {
            if(!active || !CanChange || required==null)return false;
            var pending=new MaintenanceRequest(action,nonce,++sequence,epoch,revision,Timing.TotalTime+MaintenanceTimeout);
            pendingMaintenance=pending;undisplayed=action;maintenance=ModMaintenanceStatus.Pending;ChangeFailed=false;
            pendingSequence=pending.Sequence;pendingUntil=Timing.TotalTime+ReceiptPollSeconds;nextChange=Timing.TotalTime+.2;
            Send((byte)action,false,pending.Sequence,pending.Epoch,pending.Revision);
            return true;
        }
#endif
        bool done=PerformMaintenance(action);
        maintenance=done?ModMaintenanceStatus.Succeeded:ModMaintenanceStatus.Failed;
        return done;
    }

    private static bool PerformMaintenance(ModMaintenanceAction action)=>action switch
    {
        ModMaintenanceAction.DeleteJournals=>VoyageJournal.DeleteAll(),
        ModMaintenanceAction.RestoreDefaults=>Mod.RestoreDefaults(),
        ModMaintenanceAction.DeleteCalibrations=>PrototypeRuntime.DeleteCalibrations(),
        _=>false
    };

    private static bool RequestChange(byte setting,bool value)
    {
#if CLIENT
        Context();
        if(GameMain.Client!=null)
        {
            if(!active||!CanChange||required==null)return false;
            ChangeFailed=false;pendingSetting=setting;pendingValue=value;
            pendingSequence=++sequence;pendingUntil=Timing.TotalTime+2;nextChange=Timing.TotalTime+.2;
            if(Send(setting,value,pendingSequence,epoch,revision))return true;
            ChangeFailed=true;pendingSequence=pendingSetting=0;pendingUntil=0;
            return false;
        }
#endif
        return setting==RequireSonar?Mod.SetRequireSonar(value):Mod.SetImmersiveCalibration(value);
    }
    internal static void Initialize()
    {
        if(active)return;
        maintenance=ModMaintenanceStatus.Idle;
#if CLIENT
        NativeTransport.Listen(NativeHeader.SettingsState, Receive);
#else
        NativeTransport.Listen(NativeHeader.SettingsQuery, Receive);
#endif
        active=true;
    }
    // Maintenance receipts belong to the connection, not the current level.
    internal static void ReleaseRound()
    {
        session=level=null;
#if CLIENT
        nonce=Guid.NewGuid().ToString("N");
        firstUnansweredPoll=lastReply=null;
        epoch="";sequence=received=revision=pendingSequence=0;required=immersive=null;nextPoll=nextChange=0;
        pendingSetting=0;ChangeFailed=false;
        if(pendingMaintenance==null)pendingUntil=0;
#else
        epoch=Guid.NewGuid().ToString("N");
        requests.Clear();
#endif
    }

    internal static void Dispose()
    {
        active=false;
        ReleaseRound();
#if CLIENT
        client=null;pendingUntil=0;
        pendingMaintenance=null;undisplayed=null;
#else
        server=null;revision=0;
        maintenanceReceipts.Clear();
#endif
    }
#if CLIENT
    private static void Send(byte setting,bool value)
        =>Send(setting,value,++sequence,epoch,revision);
    private static bool Send(byte setting,bool value,uint requestSequence,string expectedEpoch,uint expectedRevision,string? requestNonce=null)
    {
        try
        {
            var message=new WriteOnlyMessage();
            message.WriteByte(2);message.WriteString(requestNonce??nonce);message.WriteUInt32(requestSequence);
            message.WriteByte(setting);message.WriteBoolean(value);message.WriteString(expectedEpoch);message.WriteUInt32(expectedRevision);
            NativeTransport.Send(NativeHeader.SettingsQuery, message);
            return true;
        }
        catch(Exception error)
        {
            // A maintenance request might already have reached the server. Keep
            // its receipt probe alive, but never repeat the operation.
            PrototypeDiagnostics.Error("mod-settings-send",error);
            return false;
        }
    }
    private static void Receive(IReadMessage message)
    {
        if(!active||GameMain.Client==null)return;
        try
        {
            Context();
            if(message.ReadByte()!=2)return;
            string responseNonce=message.ReadString();
            bool current=responseNonce==nonce;
            if(!current && responseNonce!=pendingMaintenance?.Nonce)return;
            uint response=message.ReadUInt32();string serverEpoch=message.ReadString();uint serverRevision=message.ReadUInt32();
            bool value=message.ReadBoolean(), immersiveValue=message.ReadBoolean();
            if(serverEpoch.Length!=32 || current && (response<=received||response>sequence||epoch==serverEpoch&&serverRevision<revision))return;
            if(pendingMaintenance is {} pending && responseNonce==pending.Nonce && response==pending.Sequence)
            {
                if(message.LengthBits-message.BitPosition!=1 || !current && serverEpoch!=pending.Epoch)return;
                bool done=message.ReadBoolean();
                // A probe answered before the server switched rounds can also
                // report revisions committed since this operation.
                if(!current && done && serverRevision<=pending.Revision)return;
                bool success=done && serverEpoch==pending.Epoch && serverRevision!=pending.Revision;
                pendingMaintenance=null;pendingUntil=0;pendingSequence=0;
                if(success && pending.Action==ModMaintenanceAction.RestoreDefaults)success=Mod.RestoreLocalPresentation();
                maintenance=success?ModMaintenanceStatus.Succeeded:ModMaintenanceStatus.Failed;
                // Never import a previous round's snapshot into this round.
                if(!current)return;
            }
            else if(!current || message.LengthBits-message.BitPosition!=(pendingSetting!=0 && response==pendingSequence ? 8 : 0))return;
            if(pendingSetting!=0 && response==pendingSequence)
            {
                bool applied=serverEpoch==epoch && serverRevision==unchecked(revision+1) &&
                    (pendingSetting==RequireSonar?value:immersiveValue)==pendingValue;
                ChangeFailed=message.ReadByte()!=1 || !applied;
                pendingSetting=0;
            }
            received=response;epoch=serverEpoch;revision=serverRevision;required=value;immersive=immersiveValue;
            firstUnansweredPoll=null;lastReply=Timing.TotalTime;
            if(response>=pendingSequence){pendingUntil=0;pendingSequence=0;}
        }
        catch(Exception error){PrototypeDiagnostics.Error("mod-settings-state",error);}
    }
#else
    private static void Receive(IReadMessage message,Client client)
    {
        if(!active||GameMain.Server==null||client==null||!GameMain.Server.ConnectedClients.Contains(client))return;
        if(!ReferenceEquals(server,GameMain.Server)||!ReferenceEquals(session,GameMain.GameSession)||!ReferenceEquals(level,Level.Loaded))
        {
            if(!ReferenceEquals(server,GameMain.Server))maintenanceReceipts.Clear();
            ReleaseRound();
            server=GameMain.Server;session=GameMain.GameSession;level=Level.Loaded;
        }
        foreach(var old in requests.Keys.Where(c=>!GameMain.Server.ConnectedClients.Contains(c)).ToArray())
            requests.Remove(old);
        foreach(var old in maintenanceReceipts.Keys.Where(c=>!GameMain.Server.ConnectedClients.Contains(c)).ToArray())
            maintenanceReceipts.Remove(old);
        requests.TryGetValue(client,out var previous);
        // A settings change must not be dropped merely because a read poll just arrived.
        // Read and mutation rates are independent; revisions still serialize all changes.
        try
        {
            if(message.ReadByte()!=2)return;
            string nonce=message.ReadString();uint sequence=message.ReadUInt32();
            byte setting=message.ReadByte();
            bool isMaintenance=Enum.IsDefined((ModMaintenanceAction)setting);
            if(setting>ImmersiveCalibration && !isMaintenance && setting!=CheckReceipt)return;
            bool change=setting!=PollSettings,value=message.ReadBoolean();
            string expectedEpoch=message.ReadString();uint expectedRevision=message.ReadUInt32();
            if(message.BitPosition!=message.LengthBits||nonce.Length!=32||expectedEpoch.Length is not (0 or 32)||sequence==0)return;
            double now=Timing.TotalTime;
            if(previous.Nonce!=null&&now-(change?previous.ChangeTime:previous.Time)<.1)return;
            if(setting==CheckReceipt)
            {
                bool matches=maintenanceReceipts.TryGetValue(client,out var result) &&
                    result.Nonce==nonce && result.Sequence==sequence && result.State.Epoch==expectedEpoch &&
                    result.ExpectedRevision==expectedRevision;
                if(expectedEpoch!=epoch)
                {
                    // This is a read of an already committed result. It cannot
                    // establish a new session or reserve a current sequence.
                    if(!matches || now>=result.Deadline || now-result.LastProbe<.1)return;
                    maintenanceReceipts[client]=result with { LastProbe=now };
                    Reply(client,nonce,sequence,result.Done,state:result.State);
                    return;
                }
                if(previous.Nonce!=nonce)return;
                // If the original was lost, close its sequence before replying.
                // A reordered original must not execute after a negative receipt.
                requests[client]=previous with { Sequence=Math.Max(sequence,previous.Sequence), ChangeTime=now };
                Reply(client,nonce,sequence,matches && result.Done);
                return;
            }
            if(isMaintenance && previous.Nonce==nonce && maintenanceReceipts.TryGetValue(client,out var receipt) &&
                receipt.Nonce==nonce && receipt.Sequence==sequence && receipt.Action==setting &&
                receipt.State.Epoch==epoch && expectedEpoch==epoch && receipt.ExpectedRevision==expectedRevision)
            {
                requests[client]=previous with { ChangeTime=now };
                Reply(client,nonce,sequence,receipt.Done);
                return;
            }
            if(change && previous.Nonce!=nonce || nonce==previous.Nonce&&sequence<=previous.Sequence)return;
            // Do not let a delayed read from a retired session reopen a
            // sequence that has already received a negative receipt.
            var retired=previous.Retired;
            if(previous.Nonce!=null && previous.Nonce!=nonce)
            {
                if(retired?.Contains(nonce)==true)return;
                retired??=new();
                retired.Enqueue(previous.Nonce);
                if(retired.Count>16)retired.Dequeue();
                maintenanceReceipts.Remove(client);
            }
            requests[client]=new(sequence,change?previous.Time:now,change?now:previous.ChangeTime,nonce,retired);
            bool done=false;
            if(change && now>=previous.Time && now-previous.Time<MaintenanceTimeout &&
               client.HasPermission(ClientPermissions.ManageSettings)&&expectedEpoch==epoch&&expectedRevision==revision)
            {
                done=setting switch
                {
                    RequireSonar=>Mod.Settings.RequireSonar!=value && Mod.SetRequireSonar(value),
                    ImmersiveCalibration=>Mod.Settings.ImmersiveCalibration!=value && Mod.SetImmersiveCalibration(value),
                    _=>PerformMaintenance((ModMaintenanceAction)setting)
                };
                if(done)revision=unchecked(revision+1);
            }
            if(isMaintenance && expectedEpoch==epoch)
                maintenanceReceipts[client]=new(nonce,sequence,setting,expectedRevision,done,Current,now+MaintenanceTimeout,double.NegativeInfinity);
            Reply(client,nonce,sequence,isMaintenance?done:null,change && !isMaintenance?done:null);
        }
        catch(Exception error){PrototypeDiagnostics.Error("mod-settings-query",error);}
    }
    private static void Reply(Client client,string nonce,uint sequence,bool? maintenanceDone,bool? settingDone=null,Snapshot? state=null)
    {
        var snapshot=state??Current;
        var reply=new WriteOnlyMessage();
        reply.WriteByte(2);reply.WriteString(nonce);reply.WriteUInt32(sequence);reply.WriteString(snapshot.Epoch);
        reply.WriteUInt32(snapshot.Revision);reply.WriteBoolean(snapshot.Required);reply.WriteBoolean(snapshot.Immersive);
        if(maintenanceDone is {} done)reply.WriteBoolean(done);
        if(settingDone is {} changed)reply.WriteByte(changed?(byte)1:(byte)0);
        NativeTransport.SendToClient(client, NativeHeader.SettingsState, reply);
    }
#endif
}
