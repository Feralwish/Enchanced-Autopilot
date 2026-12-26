using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeNetwork
{
    // Negotiated by an ordinary settings query. Old peers keep receiving the exact v7 frame.
    private const byte PassageVersion=8;
    private const byte DetailedPassageVersion=9, PassageReceiptVersion=10;
    private const byte DepartureVersion=11;

    internal static void WriteDeparture(IWriteMessage msg,PassageView view)
    {
        msg.WriteByte((byte)view.Block);
        msg.WriteBoolean(view.Departure.Token!=0);
        if(view.Departure.Token==0)return;
        msg.WriteBoolean(view.ExitOnly);
        msg.WriteUInt32(view.Departure.Token);
        msg.WriteInt32(view.Departure.Count);
        foreach(ushort id in view.AbsentIds)msg.WriteUInt16(id);
    }

    internal static PassageView ReadDeparture(IReadMessage msg,PassageView view)
    {
        var block=(PassageBlock)msg.ReadByte();
        if(block>PassageBlock.Crew)throw new InvalidDataException("Invalid route restriction");
        if(!msg.ReadBoolean())return view with {Block=block};
        bool exitOnly=msg.ReadBoolean();
        uint token=msg.ReadUInt32();
        int count=msg.ReadInt32();
        if(token==0 || count is <=0 or >ushort.MaxValue)throw new InvalidDataException("Invalid crew departure");
        var ids=new ushort[Math.Min(count,5)];
        for(int i=0;i<ids.Length;i++)ids[i]=msg.ReadUInt16();
        return view with {Block=block,Departure=(token,count),AbsentIds=ids,ExitOnly=exitOnly};
    }
    // Keep the entire optional extension below 31 KiB even for a full catalogue
    // in a multibyte language. Never truncate a key into another valid prefab.
    private static string WireKey(string? key)=>key is {Length:<=48} &&
        System.Text.Encoding.UTF8.GetByteCount(key)<=48?key:"";
    private static string WireLabel(string? label)
    {
        if(string.IsNullOrEmpty(label))return "";
        int bytes=0,chars=0;
        foreach(var rune in label.EnumerateRunes())
        {
            bytes+=rune.Utf8SequenceLength;
            if(bytes>64)break;
            chars+=rune.Utf16SequenceLength;
        }
        return label[..chars];
    }
    internal static void WritePassage(IWriteMessage msg,PassageView v,bool detailed=false)
    {
        msg.WriteUInt32(v.Catalogue);msg.WriteUInt32(v.Revision);
        msg.WriteBoolean(v.Single);msg.WriteBoolean(v.Holding);
        msg.WriteInt32(v.Metres);msg.WriteInt32(v.Eta);msg.WriteByte((byte)(v.Percent+1));msg.WriteByte(v.Maneuver);
        msg.WriteInt32(v.EndDistance);msg.WriteInt32(v.BootMs);msg.WriteInt32(v.Health);
        bool beacon=v.Stops.Length>0 && v.Stops[^1].Id==PassageView.Beacon;
        int missions=v.Stops.Length-(beacon?1:0);
        int count=Math.Min(missions,detailed?PassageView.MaxMissions:32);
        if(detailed)msg.WriteBoolean(missions!=count);
        msg.WriteByte((byte)(count+(beacon?1:0)));
        for(int i=0;i<count+(beacon?1:0);i++)
        {
            var row=i==count?v.Stops[^1]:v.Stops[i];
            msg.WriteInt32(row.Id);msg.WriteByte((byte)row.State);msg.WriteInt32(row.Metres);msg.WriteByte((byte)row.Difficulty);
            if(!detailed)continue;
            msg.WriteUInt32(row.Instance);
            // Only a complete prefab identifier may be used for a localized label.
            msg.WriteString(WireKey(row.Prefab));
            // v7 published at most 32 names, replacing #32 if a later row was selected.
            if(row.Id>=31)msg.WriteString(WireLabel(row.Label));
        }
    }

    internal static PassageView ReadPassage(IReadMessage msg,bool detailed=false)
    {
        uint catalogue=msg.ReadUInt32(),revision=msg.ReadUInt32();
        bool single=msg.ReadBoolean(),holding=msg.ReadBoolean();
        int metres=msg.ReadInt32(),eta=msg.ReadInt32(),percent=msg.ReadByte()-1;
        byte maneuver=msg.ReadByte();
        int end=msg.ReadInt32(),boot=msg.ReadInt32(),health=msg.ReadInt32();
        bool incomplete=detailed && msg.ReadBoolean();
        int count=msg.ReadByte(),limit=detailed?PassageView.MaxMissions:32;
        if(count>limit+1 || metres is <-1 or >10000000 || end is <-1 or >10000000 || eta is <-1 or >86400 ||
           percent>100 || maneuver>7 || boot is <-1 or >PassageView.BootLengthMs || health is <0 or >0x3ffff ||
           msg.LengthBits-msg.BitPosition<count*(detailed?120:80))throw new InvalidDataException("Invalid route");
        var stops=new StopInfo[count];
        HashSet<uint>? instances=detailed?new():null;
        for(int i=0;i<count;i++)
        {
            int id=msg.ReadInt32();byte flags=msg.ReadByte();int distance=msg.ReadInt32();int hazard=msg.ReadByte();
            if(flags>63 || distance is <-1 or >10000000 || !(id==i && i<limit || id==PassageView.Beacon && i==count-1))
                throw new InvalidDataException("Invalid stop");
            stops[i]=new(id,(StopState)flags,distance,hazard);
            if(!detailed)continue;
            uint instance=msg.ReadUInt32();
            string key=msg.ReadString();
            string? label=id>=31?msg.ReadString():null;
            if(instance==0 || !instances!.Add(instance) || key.Length>64 || label?.Length>64)
                throw new InvalidDataException("Invalid stop identity");
            stops[i]=stops[i] with {Instance=instance,Prefab=key,Label=label};
        }
        return new(catalogue,revision,single,holding,metres,eta,percent,maneuver,stops,end,boot,health)
            { Receipts=detailed, Incomplete=incomplete };
    }
#if CLIENT
    internal sealed class PassageTicket(Steering helm,Submarine vessel,Character actor,string source,uint request)
    {
        internal readonly uint Request=request;
        private readonly double sent=Timing.TotalTime;
        internal bool? Reply {get;private set;}
        internal Action? OnDepartureRefused;
        internal bool Current(Steering post)=>ReferenceEquals(post,helm) && ReferenceEquals(post.ControlledSub,vessel) &&
            ReferenceEquals(actor,Character.Controlled) && OperatorNetwork.IsCurrentOperator(post,actor) &&
            ReferenceEquals(connection,GameMain.Client) && ReferenceEquals(level,Level.Loaded) &&
            ReferenceEquals(session,GameMain.GameSession) && source==serverStream && post.HasPower &&
            NetworkTiming.Displayable(Timing.TotalTime,sent) &&
            editorTickets.TryGetValue(post.Item.ID,out var latest) && ReferenceEquals(this,latest);
        internal bool Set(string stream,ushort sub,uint id,bool success)
        {
            if(!Current(helm) || stream!=source || sub!=vessel.ID || id!=Request || Reply!=null)return false;
            Reply=success;
            if(OnDepartureRefused is {} refused)
            {
                Release();
                if(!success)refused();
            }
            return true;
        }
        internal void Release()
        {
            if(editorTickets.TryGetValue(helm.Item.ID,out var pending) && ReferenceEquals(pending,this))
                editorTickets.Remove(helm.Item.ID);
        }
    }
    private static readonly Dictionary<ushort,PassageTicket> editorTickets=new();

    internal static bool? SubmitEditor(Steering helm,PassageView view,PassageAction action,int first,int[] ids,
        out PassageTicket? ticket)
    {
        ticket=null;
        if(helm.DisableControls || !helm.HasPower || !AutopilotScope.Allows(helm) ||
            view.Incomplete && action==PassageAction.Route ||
            helm.ControlledSub is not {} sub)return false;
        if(PrototypeRuntime.IsAuthority)return ApplyPassage(helm,view,action,first,ids);
        if(!view.Receipts)return Request(helm,(byte)action,first,plan:view,stops:ids);
        Context();
        if(Character.Controlled is not {} actor || view.Source==null || view.Source!=serverStream)return false;
        var pending=new PassageTicket(helm,sub,actor,view.Source,unchecked(requestSequence+1));
        if(!Request(helm,(byte)action,first,plan:view,stops:ids,ticket:pending))return false;
        ticket=pending;
        return null;
    }
    private static void ReceivePassageReceipt(IReadMessage msg)
    {
        string stream=msg.ReadString();
        uint id=msg.ReadUInt32();
        ushort post=msg.ReadUInt16(),vessel=msg.ReadUInt16();
        bool success=msg.ReadBoolean();
        if(msg.LengthBits!=msg.BitPosition || !editorTickets.TryGetValue(post,out var pending) ||
            !pending.Set(stream,vessel,id,success))Trace.Reject("stale-receipt",post,id);
        else if(!success)Trace.Reject("plan-rejected",post,id);
    }
#else
    private static void ReplyPassage(Client client,ushort post,ushort vessel,uint request,bool accepted)
    {
        var msg=new WriteOnlyMessage();
        msg.WriteByte(PassageReceiptVersion);msg.WriteString(Stream+round);
        msg.WriteUInt32(request);msg.WriteUInt16(post);msg.WriteUInt16(vessel);
        msg.WriteBoolean(accepted);
        NativeTransport.SendToClient(client, NativeHeader.NavigationState, msg);
    }
    // A Direct sent before a manual takeover is not a request to give the
    // helm back. The sequence and its original selector are server-owned.
    private static bool TryPassageOffer(Steering helm,uint sequence,PassageAction action,out ConsoleOffer offer) =>
        TryOffer(helm,sequence,out offer,sameSelector:action is PassageAction.Direct or PassageAction.LeaveForExit);

    private static bool HandlePassage(IReadMessage msg,Steering helm,PassageAction action,int first,bool detailed,Client client)
    {
        if(msg.LengthBits-msg.BitPosition<40 || !TryPassageOffer(helm,msg.ReadUInt32(),action,out var offer) ||
            offer.View.Passage is not {} shown)return false;
        if(shown.Block==PassageBlock.Reconnect && !TryOffer(helm,offer.Sequence,out _,sameSelector:true))return false;
        if(action is PassageAction.LeaveCrew or PassageAction.LeaveForExit &&
            (!detailed || shown.Departure.Token==0 || first!=PassageView.End || offer.View.Stale ||
             client.Character is not {} actor || offer.ResumeOperators?.Contains((client,actor))!=true ||
             action==PassageAction.LeaveCrew && (shown.ExitOnly || !PrototypeRuntime.MissionSelected(helm)) ||
             PrototypeRuntime.Standby(helm)))return false;
        int count=msg.ReadByte();
        if(!detailed && (count>32 || action==PassageAction.Direct) ||
            msg.LengthBits-msg.BitPosition!=count*32)return false;
        // A route replaces every stop. Never replace the unseen tail of a large
        // catalogue, but keep visits to visible points and the level exit usable.
        int limit=detailed?PassageView.MaxMissions:32;
        if(first>=limit || action==PassageAction.Route && shown.Stops.Count(s=>s.Id>=0)>limit)return false;
        var ids=new int[count];
        for(int i=0;i<count;i++)
        {
            ids[i]=msg.ReadInt32();
            if(ids[i]>=limit)return false;
        }
        if(ids.Distinct().Count()!=ids.Length)return false;
        return ApplyPassage(helm,shown,action,first,ids);
    }
#endif
}
