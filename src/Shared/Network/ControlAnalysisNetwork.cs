using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace EnhancedAutopilot.Prototype;

internal static class AnalysisRequest
{
    // Both terminal UIs pass the report used to draw the button. In particular,
    // a stale Cancel can never start a new trial or cancel a replacement trial.
    internal static bool RequestDisplayedAnalysis(Steering helm,ControlAnalysisReport displayed,Character? actor)
    {
        if(displayed.Reason is null or "AnalysisSync" || !OperatorNetwork.IsCurrentOperator(helm,actor))return false;
        var action=displayed.State==ControlAnalysisState.Testing
            ?ControlAnalysisAction.Cancel:ControlAnalysisAction.AnalyzeAndVerify;
        if(!PrototypeRuntime.IsAuthority)return ControlAnalysisNetwork.Send(helm,action,displayed);
        var current=PrototypeRuntime.ReadControlAnalysis(helm);
        return current.StudyId==displayed.StudyId && current.State==displayed.State &&
            PrototypeRuntime.ControlAnalysisRequest(helm,action,actor);
    }
}

internal static class ControlAnalysisNetwork
{
    private const double ViewSeconds=2.5;
    private static object? session,level;
    private static bool active;
#if CLIENT
    private sealed record Entry(uint Sequence,uint ActionSequence,ControlAnalysisReport Report,double RequestedAt);
    // A remote helm can switch vessels and return to the same one before a
    // delayed reply arrives. Give each binding its own reply and action order.
    private sealed class Binding(Submarine vessel)
    {
        internal readonly Submarine Vessel=vessel;
        internal readonly string Nonce=Guid.NewGuid().ToString("N");
        // A poll and an action can overtake each other. Keep both timestamps
        // within the view lifetime, without retaining an unbounded request log.
        internal readonly (uint Sequence,double Time)[] Sent=new (uint,double)[32];
        internal uint Sequence;
        internal double NextPoll,NextAction;
        internal Entry? Latest;
        internal bool Displayed;
    }
    private static readonly Dictionary<Steering,Binding> Bindings=new();
    private static object? connection,operatorCharacter;
    // A confirmed new authority has an independent acknowledgement counter.
    // Forget the previous trial view without resending its start/cancel action.
    internal static void ServerChanged()=>Reset();
#else
    private sealed record Request(string Nonce,Steering Helm,Submarine Vessel,Character Actor,Queue<string>? Retired,
        uint Action=0,uint FirstPoll=0,uint Poll=0,double LastPoll=double.NegativeInfinity,
        double NextAction=0,uint StudyId=0,ControlAnalysisState State=ControlAnalysisState.None);
    private static readonly Dictionary<(Client Client,ushort Item),Request> Requests=new();
#endif

    private static void Context()
    {
        if(!ReferenceEquals(session,GameMain.GameSession) || !ReferenceEquals(level,Level.Loaded)
#if CLIENT
            || !ReferenceEquals(connection,GameMain.Client) || !ReferenceEquals(operatorCharacter,Character.Controlled)
#endif
            )Reset();
    }

    private static void Reset()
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
#if CLIENT
        connection=null;operatorCharacter=null;
        Bindings.Clear();
#else
        Requests.Clear();
#endif
    }

    internal static void Initialize()
    {
        if(active)return;
        Reset();
#if CLIENT
        NativeTransport.Listen(NativeHeader.AnalysisState, Receive);
#else
        NativeTransport.Listen(NativeHeader.AnalysisQuery, Receive);
#endif
        active=true;
    }

    internal static void Dispose(){active=false;ReleaseRound();}

#if CLIENT
    internal static ControlAnalysisReport? Inspect(Steering helm)
    {
        if(!ReferenceEquals(session,GameMain.GameSession) || !ReferenceEquals(level,Level.Loaded) ||
           !ReferenceEquals(connection,GameMain.Client) || !ReferenceEquals(operatorCharacter,Character.Controlled))return null;
        return Bindings.TryGetValue(helm,out var binding) && binding.Vessel==helm.ControlledSub &&
            binding.Latest is {} entry && Timing.TotalTime-entry.RequestedAt is >=0 and <ViewSeconds ? entry.Report : null;
    }
#endif
    internal static ControlAnalysisReport Read(Steering helm)
    {
#if CLIENT
        Send(helm,ControlAnalysisAction.Read);
        if(Bindings.TryGetValue(helm,out var binding) && binding.Latest is {} entry &&
            Timing.TotalTime-entry.RequestedAt is >=0 and <ViewSeconds)
        {
            binding.Displayed=true;
            return entry.Report;
        }
#endif
        return new(ControlAnalysisState.None,0,false,false,"AnalysisSync","");
    }

    internal static bool Send(Steering helm,ControlAnalysisAction action,ControlAnalysisReport? displayed=null)
    {
#if CLIENT
        Context();
        Bindings.TryGetValue(helm,out var binding);
        if(binding!=null && !ReferenceEquals(binding.Vessel,helm.ControlledSub))
        {
            Bindings.Remove(helm);
            binding=null;
        }
        if(!active || GameMain.Client==null || Level.Loaded is not {} current ||
           !AutopilotScope.Allows(helm) || helm.ControlledSub is not {} vessel ||
           Character.Controlled is not {} actor || (actor.SelectedItem!=helm.Item && actor.SelectedSecondaryItem!=helm.Item))return false;
        double now=Timing.TotalTime;
        bool mutation=action is not (ControlAnalysisAction.Read or ControlAnalysisAction.Open);
        if(binding==null)
        {
            if(mutation)return false;
            Bindings[helm]=binding=new(vessel);
        }
        if(action==ControlAnalysisAction.Read && now<binding.NextPoll ||
           action is not (ControlAnalysisAction.Read or ControlAnalysisAction.Cancel) && now<binding.NextAction)return false;
        if(mutation)
        {
            if(!binding.Displayed || binding.Latest is not {} entry || now-entry.RequestedAt is not (>=0 and <ViewSeconds))return false;
            displayed??=entry.Report;
            if(displayed.Value.State!=entry.Report.State || displayed.Value.StudyId!=entry.Report.StudyId)return false;
        }
        if(action==ControlAnalysisAction.Read)binding.NextPoll=now+.35;
        else binding.NextAction=now+.3;
        uint sequence=++binding.Sequence;
        ref var sent=ref binding.Sent[sequence%binding.Sent.Length];
        try
        {
            var message=new WriteOnlyMessage();
            message.WriteString(binding.Nonce);message.WriteString(current.Seed);message.WriteUInt32(sequence);
            message.WriteUInt16(helm.Item.ID);message.WriteUInt16(vessel.ID);message.WriteByte((byte)action);
            if(mutation && displayed is {} shown)
            {
                message.WriteUInt32(shown.StudyId);
                message.WriteByte((byte)shown.State);
            }
            sent=(sequence,now);
            NativeTransport.Send(NativeHeader.AnalysisQuery, message);
        }
        catch(Exception error)
        {
            sent=default;
            PrototypeDiagnostics.Error("analysis-send",error);
            return false;
        }
        return true;
#else
        return false;
#endif
    }

#if CLIENT
    private static void Receive(IReadMessage message)
    {
        if(!active || GameMain.Client==null)return;
        try
        {
            Context();
            string nonce=message.ReadString();
            if(message.ReadString()!=Level.Loaded?.Seed)return;
            uint response=message.ReadUInt32();
            ushort item=message.ReadUInt16(),vessel=message.ReadUInt16();
            if(response==0 || Entity.FindEntityByID(item) is not Item owner ||
               TacticalBridge.Resolve(owner) is not {} helm || !AutopilotScope.Allows(helm) ||
               !Bindings.TryGetValue(helm,out var binding) || binding.Nonce!=nonce || response>binding.Sequence ||
               !ReferenceEquals(binding.Vessel,helm.ControlledSub) || binding.Vessel.ID!=vessel)return;
            ref var sent=ref binding.Sent[response%binding.Sent.Length];
            if(sent.Sequence!=response || Timing.TotalTime-sent.Time is not (>=0 and <ViewSeconds))return;
            var status=(ControlAnalysisState)message.ReadByte();
            byte step=message.ReadByte();
            if(!Enum.IsDefined(status) || step>3)return;
            bool drive=message.ReadBoolean(),ballast=message.ReadBoolean(),diagnostic=message.ReadBoolean();
            string reason=message.ReadString(),detail=message.ReadString();
            if(reason.Length>160 || detail.Length>240)return;
            string wiringIssues=message.ReadString();
            if(wiringIssues.Length>4096 || message.LengthBits-message.BitPosition!=64)return;
            uint studyId=message.ReadUInt32(),ack=message.ReadUInt32();
            // A later poll can reach the server first. Its stale reply cannot
            // supersede a newer action even if the poll has a higher sequence.
            var old=binding.Latest;
            if(ack>binding.Sequence || old!=null &&
                (ack<old.ActionSequence || ack==old.ActionSequence && response<=old.Sequence))return;
            if(old==null || old.Report.StudyId!=studyId || old.Report.State!=status)binding.Displayed=false;
            binding.Latest=new(response,ack,new(status,step,drive,ballast,reason,detail,diagnostic,wiringIssues,studyId),sent.Time);
            sent=default;
        }
        catch(Exception error){PrototypeDiagnostics.Error("control-analysis-state",error);}
    }
#else
    private static void Receive(IReadMessage message,Client client)
    {
        if(!active || GameMain.Server is not {} server || Level.Loaded is not {} current || !server.ConnectedClients.Contains(client))return;
        try
        {
            Context();
            foreach(var oldClient in Requests.Keys.Where(k=>!server.ConnectedClients.Contains(k.Client)).ToArray())Requests.Remove(oldClient);
            string nonce=message.ReadString(),seed=message.ReadString();
            uint sequence=message.ReadUInt32();
            ushort item=message.ReadUInt16(),vessel=message.ReadUInt16();
            var action=(ControlAnalysisAction)message.ReadByte();
            if(nonce.Length!=32 || seed!=current.Seed || sequence==0 || !Enum.IsDefined(action) ||
               Entity.FindEntityByID(item) is not Item owner || TacticalBridge.Resolve(owner) is not {} helm ||
               !AutopilotScope.Allows(helm) || helm.ControlledSub is not {} controlled || controlled.ID!=vessel ||
               client.Character is not {} actor || !OperatorNetwork.CanAccess(helm,client))return;
            var key=(client,item);
            Requests.TryGetValue(key,out var old);
            double now=Timing.TotalTime;
            bool poll=action is ControlAnalysisAction.Read or ControlAnalysisAction.Open;
            // A native mutation always includes the study and displayed state.
            // A truncated request must not target a replacement analysis.
            if(message.LengthBits-message.BitPosition!=(poll?0:40))return;
            // Throttling belongs to the client and terminal, not to an ephemeral
            // nonce. Do not retire a binding on a rejected read.
            if(poll && old!=null && now-old.LastPoll is >=0 and <.2)return;
            if(old==null || old.Nonce!=nonce || !ReferenceEquals(old.Helm,helm) ||
               !ReferenceEquals(old.Vessel,controlled) || !ReferenceEquals(old.Actor,actor))
            {
                // Only a new read may bind this actor to the current vessel.
                // A reordered poll must not revive a retired client or helm.
                if(!poll || old?.Retired?.Contains(nonce)==true)return;
                bool sameNonce=old?.Nonce==nonce;
                if(old!=null && sameNonce && sequence<=Math.Max(old.Poll,old.Action))return;
                var retired=old?.Retired;
                if(old!=null && !sameNonce)
                {
                    retired??=new();
                    retired.Enqueue(old.Nonce);
                    if(retired.Count>16)retired.Dequeue();
                }
                old=new(nonce,helm,controlled,actor,retired,old!=null && sameNonce?old.Action:0,NextAction:old?.NextAction??0);
            }
            // After a long gap, require a read before accepting another action.
            // A poll overtaking a valid in-flight cancel still leaves it valid.
            bool expired=now-old.LastPoll is not (>=0 and <ViewSeconds);
            if(poll ? sequence<=old.Poll :
                expired || sequence<=old.FirstPoll || sequence<=old.Action ||
                action!=ControlAnalysisAction.Cancel && now<old.NextAction)return;
            if(!poll)
            {
                uint expected=message.ReadUInt32();
                var state=(ControlAnalysisState)message.ReadByte();
                if(expected!=old.StudyId || state!=old.State)return;
                var before=PrototypeRuntime.ReadControlAnalysis(helm);
                if(expected==before.StudyId && state==before.State && OperatorNetwork.IsCurrentOperator(helm,actor))
                    PrototypeRuntime.ControlAnalysisRequest(helm,action,actor);
            }
            var report=PrototypeRuntime.ReadControlAnalysis(helm);
            uint acknowledged=poll?old.Action:sequence;
            Requests[key]=old with {FirstPoll=expired?sequence:old.FirstPoll,Poll=poll?sequence:old.Poll,Action=acknowledged,
                LastPoll=poll?now:old.LastPoll,NextAction=poll?old.NextAction:now+.25,
                StudyId=report.StudyId,State=report.State};
            var reply=new WriteOnlyMessage();
            reply.WriteString(nonce);reply.WriteString(seed);reply.WriteUInt32(sequence);
            reply.WriteUInt16(item);reply.WriteUInt16(vessel);
            reply.WriteByte((byte)report.State);reply.WriteByte(report.Step);
            reply.WriteBoolean(report.Drive);reply.WriteBoolean(report.Ballast);reply.WriteBoolean(report.Diagnostic);
            reply.WriteString(report.Reason[..Math.Min(160,report.Reason.Length)]);
            reply.WriteString(report.Detail[..Math.Min(240,report.Detail.Length)]);
            var wiringIssues=report.State==ControlAnalysisState.Calibrated?"":report.WiringIssues;
            reply.WriteString(wiringIssues[..Math.Min(4096,wiringIssues.Length)]);
            reply.WriteUInt32(report.StudyId);
            reply.WriteUInt32(acknowledged);
            NativeTransport.SendToClient(client, NativeHeader.AnalysisState, reply);
        }
        catch(Exception error){PrototypeDiagnostics.Error("control-analysis-query",error);}
    }
#endif
}
