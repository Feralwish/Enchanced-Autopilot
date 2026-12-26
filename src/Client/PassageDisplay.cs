using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System.Runtime.CompilerServices;

namespace EnhancedAutopilot.Prototype;

// A transient draft for one open selector. Nothing reaches navigation until the operator commits.
internal sealed class PassageDisplay
{
    internal static string Refusal(PassageView? view,string fallback="MissionSelectionRejected")=>view?.Block switch
    {
        PassageBlock.Stabilizing=>"PassageEmergency",
        PassageBlock.Reconnect=>"PassageReconnect",
        PassageBlock.Trial=>"PassageTrial",
        PassageBlock.Grounded=>"PassageGround",
        PassageBlock.Crew=>view.ExitOnly?"CrewWaitingPlain":"PassageCrew",
        _=>fallback
    };
    internal static readonly (string Key,int Start,int End)[] StartCues =
    [
        ("BootCore",0,6), ("BootVessel",6,12), ("BootEnvironment",12,19),
        ("BootOperations",24,30), ("BootDocking",30,36), ("BootRouting",36,44),
        ("BootManeuver",49,56), ("BootMotion",56,64), ("BootInterface",64,72)
    ];
    private readonly record struct StopKey(string? Stream,uint Instance,uint Catalogue=0,int Id=0);
    private sealed class Station
    {
        internal double Start=double.NaN, Poll=double.NegativeInfinity, Waiting=double.NaN, FirstRequest=double.NaN;
        internal StopKey? Announced;
        internal int Health;
        internal readonly HashSet<StopKey> Seen=new();
    }
    private static readonly ConditionalWeakTable<Item,Station> stations=new();
    private static string T(string k)=>TerminalText.Get(k);
    internal static string Direct=>Level.Loaded is not {} level?"FollowOutpost":level.EndOutpost==null?"DirectExit":"DirectOutpost";
    internal static string Finish=>Level.Loaded is not {} level?"FollowOutpost":level.EndOutpost==null?"FinishExit":"FinishOutpost";
    internal static string EndName
    {
        get
        {
            if(Level.Loaded?.EndOutpost==null)return T("PointExit");
            var name=TerminalText.Upper(GameMain.GameSession?.EndLocation?.DisplayName.Value??"");
            var kind=T("PointOutpost");
            if(name.Length==0)return kind;
            return name.Contains(kind,StringComparison.OrdinalIgnoreCase)?name:kind+" «"+name+"»";
        }
    }
    internal static string Distance(int metres)=>metres<0?"—":metres+" "+T("LegUnit");
    internal static string Arrival(ConsoleSnapshot view)
    {
        if(view.Stale || view.Passage==null)return "—";
        if(view.Mission==RouteStatus.IcePassage)return TerminalText.State(RouteStatus.IcePassage);
        int t=view.Passage.Eta;
        return t<0?"—":t>=3600?$"~{t/3600}:{t/60%60:00}:{t%60:00}":$"~{t/60:00}:{t%60:00}";
    }
    internal static string Motion(PassageView? p)=>p?.Holding==true?T("PositionHold"):p?.Maneuver switch
    {
        1=>T("MovingAhead"),2=>T("MovingSlow"),3=>T("MovingAbove"),4=>T("MovingBelow"),5=>T("MovingBrake"),
        6=>T("PositionHold"),_=>"—"
    };
    internal static string Name(ConsoleSnapshot snapshot,int id)
    {
        if(id==PassageView.End)return EndName;
        if(id==PassageView.Beacon)return T("PointBeacon");
        var view=snapshot.Passage;
        var row=view!=null && id>=0 && id<view.Stops.Length ? view.Stops[id] : default;
        if(PrototypeRuntime.IsAuthority)
            return TerminalText.Upper(GameMain.GameSession?.Missions.ElementAtOrDefault(id)?.Name.Value??
                snapshot.Missions.FirstOrDefault(x=>x.Id==id)?.Name??"—");
        // Server index is not a local index. Use a localized name only when both sides
        // have a single unambiguous instance of the same mission prefab.
        if(row.Prefab is {Length:>0} key && GameMain.GameSession is {} game)
        {
            string? local=null;
            foreach(var mission in game.Missions)
            {
                if(mission.Prefab?.Identifier.Value!=key)continue;
                if(local!=null){local=null;break;}
                local=mission.Name.Value;
            }
            if(local!=null && view!.Stops.Count(s=>s.Prefab==key)==1)return TerminalText.Upper(local);
        }
        return TerminalText.Upper(snapshot.Missions.FirstOrDefault(x=>x.Id==id)?.Name??row.Label??"—");
    }
    private static StopKey Identity(PassageView view,StopInfo row)=>row.Instance!=0?
        new(view.Source,row.Instance):new(view.Source,0,view.Catalogue,row.Id);
    internal static string Hazard(int d)=>d<1?"":T("HazardClass")+" "+(d switch {1=>"I",2=>"II",3=>"III",4=>"IV",5=>"V",_=>d.ToString()});
    internal static Color Risk(int d,Color tint)=>d switch
    {
        <=1=>tint,2=>new(175,229,59),3=>new(255,218,59),4=>new(255,139,45),_=>new(255,64,64)
    };
    internal static string Tip(string key)=>Mod.Settings.InterfaceHints?T(key):"";
    internal static string ActiveMode(ConsoleSnapshot snapshot,string fallback)=>snapshot.ExtensionActive
        ?T(snapshot.Mode==ConsoleSnapshot.ExtensionHold?"PositionHold":"VisitStop"):fallback;
    internal static string Goal(ConsoleSnapshot snapshot,bool direct)
    {
        if(snapshot.ExtensionActive)return snapshot.Goal;
        if(direct && Level.Loaded!=null)return EndName;
        if(snapshot.Passage is {} route)
        {
            foreach(var row in route.Stops)
                if(row.Has(StopState.Current))return Name(snapshot,row.Id);
            if(route.Holding)return "—";
        }
        return TerminalText.State(snapshot.Goal);
    }
    internal static StopInfo? Question(Steering helm,ConsoleSnapshot snapshot)
    {
        if(snapshot.Stale || snapshot.Passage is not {Single:false} plan || !PrototypeRuntime.MissionSelected(helm) ||
            PrototypeRuntime.Standby(helm) || snapshot.IsEmergencyResume)return null;
        foreach(var s in plan.Stops)
        {
            if(!s.Has(StopState.Pending|StopState.Available))continue;
            var station=stations.GetOrCreateValue(helm.Item);
            var token=Identity(plan,s);
            if(station.Announced!=token)
            {
                station.Announced=token;
                OperatorAlertAudio.NotifyDiscovery(helm);
            }
            return s;
        }
        return null;
    }
    // A server stamp is shared by all clients. Interpolate between network updates, never start on an idle HUD.
    internal static (double Start,int Health) Startup(Steering helm,ConsoleSnapshot? snapshot=null)
    {
        var clock=stations.GetOrCreateValue(helm.Item);
        if(!double.IsNaN(clock.Start))return (clock.Start,clock.Health);
        double now=Timing.TotalTime;
        int ms,health;
        if(PrototypeRuntime.IsAuthority)
        {
            if(!TerminalChecks.Begin(helm))return (double.NaN,0);
            (ms,health)=TerminalChecks.State(helm);
        }
        else
        {
            snapshot??=PrototypeRuntime.GetConsole(helm);
            if(double.IsNaN(clock.Waiting) || clock.Waiting>now)clock.Waiting=now;
            if(snapshot.Passage is not {} view || snapshot.Stale)
            {
                // Wait for negotiation, but keep the connection diagnostic accessible if the peer is silent or legacy.
                if(OperatorControl.Read(helm) is {SupportsItinerary:false} || now-clock.Waiting>3)return (double.NaN,0);
                return (now,0);
            }
            if(view.BootMs<0)
            {
                if(helm.DisableControls)return (double.NaN,0);
                // Negotiation can take longer than the entire startup display. Only
                // start the request deadline once the server actually offers a view.
                if(double.IsNaN(clock.FirstRequest) || clock.FirstRequest>now)clock.FirstRequest=now;
                bool timedOut=now-clock.FirstRequest>5;
                if(now-clock.Poll>=(timedOut?5:1) || clock.Poll>now)
                {
                    clock.Poll=now;
                    PrototypeNetwork.SubmitPassage(helm,view,PassageAction.StartDisplay);
                }
                return (timedOut?double.NaN:now,0);
            }
            ms=view.BootMs;health=view.Health;
        }
        OperatorAlertAudio.PrepareSelection(helm);
        clock.Start=now-ms/1000d-(ms==TerminalChecks.LengthMs ? .01 : 0);
        clock.Health=health;
        return (clock.Start,health);
    }

    private readonly HashSet<int> chosen=[],fresh=[];
    private PassageView? basis;
    private PrototypeNetwork.PassageTicket? ticket;
    internal bool Pending=>ticket!=null;
    internal bool OverLegacyLimit=>!PrototypeRuntime.IsAuthority && basis is {Receipts:false} && Multi && Count>32;
    internal string? Notice(PassageView view)=>view.Incomplete?"RouteLimit":OverLegacyLimit?"RouteLegacyLimit":
        !PrototypeRuntime.IsAuthority && !view.Receipts?"RouteLegacy":null;
    internal bool Multi {get;private set;}
    internal bool PickingFirst {get;private set;}
    internal bool Changed {get;private set;}
    internal bool All=>chosen.Count>0 && basis!=null && basis.Stops.All(x=>!Eligible(x)||chosen.Contains(x.Id));
    internal int Count=>chosen.Count;
    internal int Version {get;private set;}
    // The end of the level is a direct destination. It never participates in stop ordering.
    internal int RowCount(PassageView view)=>view.Stops.Length+(Multi?0:1);
    internal StopInfo RowAt(PassageView view,int index,bool direct)=>
        !Multi && index==view.Stops.Length
            ? new StopInfo(PassageView.End,direct?StopState.Current:0,view.EndDistance,0)
            : view.Stops[index];
    internal string Title=>PickingFirst?"NextStop":Multi?"RouteStops":"MissionRegister";
    internal bool CanEdit(PassageView view)
    {
        if(view.Receipts)return !Multi || !view.Incomplete;
        int count=view.Stops.Length;
        if(count>0 && view.Stops[^1].Id==PassageView.Beacon)count--;
        return count==(GameMain.GameSession?.Missions.Count()??0);
    }
    internal static bool Eligible(StopInfo s)=>s.Has(StopState.Available) && !s.Has(StopState.Delivery);
    internal bool Checked(StopInfo row)=>Multi && !PickingFirst?chosen.Contains(row.Id):row.Has(StopState.Current);
    internal bool Enabled(StopInfo row)=>PickingFirst?chosen.Contains(row.Id):Multi?Eligible(row):Eligible(row)||row.Has(StopState.Delivery)||row.Id==PassageView.End;
    internal string Badge(StopInfo row)=>row.Has(StopState.Current)?T("PointCurrent"):fresh.Contains(row.Id)?T("PointNew"):"";
    internal void Open(Steering helm,PassageView? view,bool multi)
    {
        ticket?.Release();
        ticket=null;
        basis=view;Multi=multi;Rebased=false;PickingFirst=Changed=false;Version++;
        chosen.Clear();fresh.Clear();
        if(view==null)return;
        var seen=stations.GetOrCreateValue(helm.Item).Seen;
        foreach(var row in view.Stops)
        {
            if(Eligible(row) && row.Has(StopState.Included))chosen.Add(row.Id);
            if(!row.Has(StopState.New))continue;
            if(seen.Add(Identity(view,row)))fresh.Add(row.Id);
        }
    }
    // Both terminals fall back to the legacy register when the peer stops
    // providing a passage. Keep the draft and give up only the pending receipt.
    internal void WithoutView()
    {
        if(ticket==null)return;
        ticket.Release();
        ticket=null;Rebased=true;Version++;
    }
    // Only the matching receipt closes an online editor. A superseded or timed
    // out request is never retried. The operator can review and resubmit.
    internal bool Refresh(Steering helm,PassageView view)
    {
        bool rejected=false;
        if(ticket!=null)
        {
            bool valid=ticket.Current(helm);
            if(valid && ticket.Reply==null)return false;
            bool accepted=valid && ticket.Reply==true;
            ticket.Release();
            ticket=null;Version++;
            if(accepted)return true;
            rejected=true;
        }
        if(basis==null || basis.Source!=view.Source || basis.Receipts!=view.Receipts)
        {
            bool replaced=basis!=null;
            Open(helm,view,Multi);
            Rebased=replaced || rejected;
            return false;
        }
        if(rejected)Rebased=true;
        if(view.Matches(basis) && view.SameRows(basis))return false;
        bool changed=Changed || PickingFirst || rejected;
        bool conflict=!view.Matches(basis);
        var chosenTokens=new HashSet<StopKey>();
        var newTokens=new HashSet<StopKey>();
        foreach(var old in basis.Stops)
        {
            if(chosen.Contains(old.Id))chosenTokens.Add(Identity(basis,old));
            if(fresh.Contains(old.Id))newTokens.Add(Identity(basis,old));
        }
        bool first=PickingFirst;
        Open(helm,view,Multi);
        if(changed)chosen.Clear();
        foreach(var row in view.Stops)
        {
            var token=Identity(view,row);
            if(changed && Eligible(row) && chosenTokens.Contains(token))chosen.Add(row.Id);
            if(newTokens.Contains(token))fresh.Add(row.Id);
        }
        PickingFirst=first && chosen.Count>1;
        Changed=changed;
        Rebased=rejected || changed && (conflict || chosen.Count!=chosenTokens.Count);
        return false;
    }
    internal bool Rebased {get;set;}
    internal void ToggleAll()
    {
        if(Pending)return;
        bool clear=All;chosen.Clear();
        if(!clear && basis!=null)foreach(var row in basis.Stops)if(Eligible(row))chosen.Add(row.Id);
        Changed=true;Version++;
    }
    internal bool? Choose(Steering helm,PassageView view,StopInfo row,Func<bool> direct)
    {
        if(Pending || !CanEdit(view) || !view.Matches(basis) || !view.SameRows(basis!) || !Enabled(row))return false;
        if(!Multi)
        {
            if(row.Id==PassageView.End || row.Has(StopState.Delivery))
                return !PrototypeRuntime.IsAuthority && !view.Receipts?direct():
                    PrototypeNetwork.SubmitEditor(helm,view,PassageAction.Direct,row.Id,[],out ticket);
            return PrototypeNetwork.SubmitEditor(helm,view,PassageAction.Visit,row.Id,[row.Id],out ticket);
        }
        if(PickingFirst)return Commit(helm,view,false,row.Id);
        if(!chosen.Add(row.Id))chosen.Remove(row.Id);
        Changed=true;Version++;return null;
    }
    internal bool Back()
    {
        if(Pending)return false;
        if(!PickingFirst)return false;
        PickingFirst=false;Version++;return true;
    }
    internal bool? Commit(Steering helm,PassageView view,bool manual,int first=-1)
    {
        if(Pending || OverLegacyLimit || !CanEdit(view) || !view.Matches(basis) || !view.SameRows(basis!) || chosen.Count==0)return false;
        if(manual && chosen.Count>1){PickingFirst=true;Version++;return null;}
        return PrototypeNetwork.SubmitEditor(helm,view,PassageAction.Route,
            chosen.Count==1?chosen.First():first,chosen.Order().ToArray(),out ticket);
    }
}
