using System.Globalization;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace EnhancedAutopilot.Prototype;

internal sealed record JournalView(VoyageHeader[] Headers,VoyageEntry[] Events,bool Pending,bool StoragePending=false)
{
    internal string Signature
    {
        get
        {
            var hash=new HashCode();
            hash.Add(Pending);
            hash.Add(StoragePending);
            foreach(var header in Headers)hash.Add(header);
            foreach(var entry in Events)hash.Add(entry);
            return hash.ToHashCode().ToString();
        }
    }
}

internal static class VoyageJournalNetwork
{
    private static readonly JournalView Waiting=new(Array.Empty<VoyageHeader>(),Array.Empty<VoyageEntry>(),true);
    private static bool active;
#if CLIENT
    private static GameSession? session;
    private static Level? level;
    private static object? connection;
    private static Character? reader;
    private static string selection="",selectionToken="";
    private static uint requested,assembling,completedThrough;
    private static Steering? owner;
    private static Submarine? vessel;
    private static double next;
    private const double ResponseIdleTimeout=12;
    private static int expectedParts;
    private static JournalView view=Waiting;
    private static readonly Dictionary<int,JournalView> Parts=new();
#else
    private static readonly Dictionary<Client,double> Next=new();
#endif

    internal static void Initialize()
    {
        if(active)return;
#if CLIENT
        NativeTransport.Listen(NativeHeader.JournalState, Receive);
#else
        NativeTransport.Listen(NativeHeader.JournalQuery, Receive);
#endif
        active=true;
    }
    internal static void Dispose()
    {
        active=false;
        ReleaseRound();
    }

    internal static void ReleaseRound()
    {
#if CLIENT
        selection=selectionToken="";
        requested=assembling=completedThrough=0;
        expectedParts=0;next=0;
        Parts.Clear();owner=null;vessel=null;view=Waiting;session=null;level=null;connection=null;reader=null;
#else
        Next.Clear();
#endif
    }

    internal static JournalView Read(Steering helm,string id)
    {
        if(PrototypeRuntime.IsAuthority)
            return VoyageJournal.Read(helm,id);
#if CLIENT
        if(owner!=helm || vessel!=helm.ControlledSub || session!=GameMain.GameSession || level!=Level.Loaded || selection!=id ||
           !ReferenceEquals(connection,GameMain.Client) || reader!=Character.Controlled)
        {
            connection=GameMain.Client;reader=Character.Controlled;
            owner=helm;vessel=helm.ControlledSub;session=GameMain.GameSession;level=Level.Loaded;selection=id;
            selectionToken=Guid.NewGuid().ToString("N")[..24];
            requested=assembling=completedThrough=0;
            view=Waiting;Parts.Clear();expectedParts=0;next=0;
        }
        if(active && level!=null && Timing.TotalTime>=next && Character.Controlled is {} actor &&
            (actor.SelectedItem==helm.Item || actor.SelectedSecondaryItem==helm.Item))
        {
            string token=selectionToken+(++requested).ToString("x8",CultureInfo.InvariantCulture);
            try
            {
                var message=new WriteOnlyMessage();
                message.WriteString(token);message.WriteString(level.Seed);
                message.WriteUInt16(helm.Item.ID);message.WriteString(id);
                NativeTransport.Send(NativeHeader.JournalQuery, message);
                next=Timing.TotalTime+ResponseIdleTimeout;
            }
            catch(Exception error)
            {
                next=Timing.TotalTime+.75;
                PrototypeDiagnostics.Error("journal-send",error);
            }
        }
        return view;
#else
        return Waiting;
#endif
    }

#if CLIENT
    private static void Receive(IReadMessage message)
    {
        if(!active || GameMain.Client==null || !ReferenceEquals(connection,GameMain.Client) || reader!=Character.Controlled ||
           owner==null || vessel!=owner.ControlledSub || session!=GameMain.GameSession || level!=Level.Loaded)return;
        try
        {
            string token=message.ReadString();
            if(token.Length!=32 || !token.StartsWith(selectionToken,StringComparison.Ordinal) ||
                !uint.TryParse(token.AsSpan(24),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint response) ||
                response<=completedThrough || response<assembling || response>requested)return;
            int index=message.ReadInt32(),count=message.ReadInt32();
            string payload=message.ReadString();
            if(message.BitPosition!=message.LengthBits)return;
            if(count==0 && index==-1 && payload.Length==0)
            {
                if(response==requested)next=Timing.TotalTime+1;
                return;
            }
            if(count is <1 or >10000 || index<0 || index>=count || payload.Length>32000 ||
                response==assembling && (expectedParts!=count || Parts.ContainsKey(index)))return;
            if(JsonSerializer.Deserialize(payload,NativeStorageJson.Default.JournalView) is not {Headers:not null,Events:not null} part)return;
            // A retry only supersedes the older transfer once its own data actually arrives.
            if(response!=assembling)
            {
                Parts.Clear();
                assembling=response;
                expectedParts=count;
            }
            Parts.Add(index,part);
            next=Timing.TotalTime+ResponseIdleTimeout;
            if(Parts.Count!=count)return;
            var ordered=Parts.OrderBy(pair=>pair.Key).Select(pair=>pair.Value).ToArray();
            view=new(ordered.SelectMany(p=>p.Headers).ToArray(),ordered.SelectMany(p=>p.Events).ToArray(),false,
                ordered.Any(p=>p.StoragePending));
            Parts.Clear();
            completedThrough=requested;
            bool completed=selection.Length>0 && view.Headers.Any(h=>h.State=="JournalCompleted");
            next=Timing.TotalTime+(completed && !view.StoragePending?60:2);
        }
        catch(Exception error){PrototypeDiagnostics.Error("journal-reply",error);}
    }
#else
    private static void Receive(IReadMessage message,Client client)
    {
        if(!active || Level.Loaded is not {} level || GameMain.Server is not {} server ||
            !server.ConnectedClients.Contains(client))return;
        try
        {
            string token=message.ReadString(),seed=message.ReadString();
            ushort item=message.ReadUInt16();string id=message.ReadString();
            if(message.BitPosition!=message.LengthBits || token.Length!=32 || seed!=level.Seed || id.Length!=0 && !Guid.TryParseExact(id,"N",out _) ||
                Entity.FindEntityByID(item) is not Item device || TacticalBridge.Resolve(device) is not {} helm ||
                !AutopilotScope.Allows(helm) || !OperatorNetwork.CanAccess(helm,client))return;
            double now=Timing.TotalTime;
            if(Next.TryGetValue(client,out double when)&&now<when)
            {
                var busy=new WriteOnlyMessage();
                busy.WriteString(token);busy.WriteInt32(-1);busy.WriteInt32(0);busy.WriteString("");
                NativeTransport.SendToClient(client, NativeHeader.JournalState, busy);
                return;
            }
            foreach(var old in Next.Keys.Where(c=>!server.ConnectedClients.Contains(c)).ToArray())Next.Remove(old);
            Next[client]=now+1;
            var data=Read(helm,id);
            IEnumerable<JournalView> chunks=id.Length==0
                ?data.Headers.Chunk(12).Select(entries=>new JournalView(entries,Array.Empty<VoyageEntry>(),false))
                :data.Events.Chunk(24).Select(entries=>new JournalView(data.Headers.Where(h=>h.Id==id).ToArray(),entries,false));
            var parts=chunks.DefaultIfEmpty(new JournalView(data.Headers.Where(h=>h.Id==id).ToArray(),
                Array.Empty<VoyageEntry>(),false)).ToArray();
            for(int i=0;i<parts.Length;i++)
            {
                var reply=new WriteOnlyMessage();
                reply.WriteString(token);reply.WriteInt32(i);reply.WriteInt32(parts.Length);
                var part=id.Length>0&&i>0?parts[i] with{Headers=Array.Empty<VoyageHeader>()}:parts[i];
                reply.WriteString(JsonSerializer.Serialize(part with{StoragePending=data.StoragePending},NativeStorageJson.Default.JournalView));
                NativeTransport.SendToClient(client, NativeHeader.JournalState, reply);
            }
        }
        catch(Exception error){PrototypeDiagnostics.Error("journal-query",error);}
    }
#endif
}
