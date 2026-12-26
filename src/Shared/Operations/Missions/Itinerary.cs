using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot.Prototype;

// Physical visits must have an identity even when no native Mission was created.
internal readonly record struct MissionStopSource(Mission? Mission,Submarine? Beacon=null)
{
    internal bool Present => Mission!=null || Beacon!=null;
    public static implicit operator MissionStopSource(Mission? mission) => new(mission);
}

// A stop is a native mission instance, never its translated name or its current list index.
// The route survives a change of helm, hold, a direct passage or a visit to a single site.
internal sealed partial class MissionNavigation
{
    internal const int BeaconId = -3;
    private readonly HashSet<Mission> known = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Mission> excluded = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Mission> discovered = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Mission> pending = new(ReferenceEqualityComparer.Instance);
    private bool initialized, visiting, waitingCrew, visitBeacon, beaconIncluded, beaconPending, beaconNew;
    private Mission? visit;
    private MissionStopSource savedStop;
    private Submarine? extraBeacon;
    private uint planRevision;
    internal uint PlanRevision => planRevision;
    internal bool Single => visiting;
    internal bool ExtraBeacon => extraBeacon!=null;
    internal bool BeaconIncluded => beaconIncluded;
    internal bool BeaconNew => beaconNew;
    internal bool BeaconPending => beaconPending;
    internal bool AtBeacon => visitBeacon;
    internal MissionStopSource ActiveStop => visitBeacon ? new(null,extraBeacon) : new(selected);
    internal bool WaitingCrew => waitingCrew;
    internal bool AwaitingDiscovery => !visiting && Current==null && (beaconPending || pending.Count>0);
    internal bool FinishedHold => waitingCrew || AwaitingDiscovery || visiting && (Current==null || Current.ConditionsMet || Current.AwaitingConfirmation)
        || !visiting && AllConfirmed && Mod.Settings.Options.Finish==RouteFinish.Hold;
    internal bool FinalPassageDue => AllConfirmed && !FinishedHold && Current==null;
    private bool Included(Mission m) => !excluded.Contains(m);
    internal bool IsIncluded(int id) => id==BeaconId ? beaconIncluded : ValidStop(id) && Included(missions[id]);
    internal bool IsNew(int id) => id==BeaconId ? beaconNew : ValidStop(id) && discovered.Contains(missions[id]);
    internal bool IsPending(int id) => id==BeaconId ? beaconPending : ValidStop(id) && pending.Contains(missions[id]);
    internal bool IsDelivery(int id) => id>=0 && id<missions.Length && Delivery(missions[id]);
    internal bool ValidStop(int id) => id==BeaconId ? ExtraBeacon : id>=0 && id<missions.Length && !Delivery(missions[id]) &&
        !Resolved(missions[id]) && !Failed(missions[id]);
    internal Vector2? Marker(int id) => id==BeaconId ? extraBeacon?.WorldPosition :
        id>=0 && id<missions.Length ? Position(missions[id],out _) : null;

    private void ClearItinerary()
    {
        CancelDepartureOffer();
        known.Clear();excluded.Clear();discovered.Clear();pending.Clear();
        visiting=initialized=waitingCrew=visitBeacon=beaconIncluded=beaconPending=beaconNew=false;
        visit=null;savedStop=default;extraBeacon=null;planRevision++;
    }

    // A console opened while holding may read markers but must never trigger route selection.
    internal void ObserveIdle(Submarine sub)
    {
        if(!ReferenceEquals(session,GameMain.GameSession) || !ReferenceEquals(level,Level.Loaded))
        {
            if(initialized || GameMain.GameSession==null || Level.Loaded==null)return;
            session=GameMain.GameSession;level=Level.Loaded;
        }
        vessel=sub;
        var fresh=MissionCatalogue.Revision();
        if(initialized && currentRevision==fresh && SameBeacon())return;
        missions=session?.Missions.ToArray() ?? [];
        currentRevision=fresh;
        ObserveStops();
        nextRead=0;
    }
    private Submarine? lastObservedBeacon;
    private bool SameBeacon() => ReferenceEquals(level?.BeaconStation is { Removed:false } station ? station : null,lastObservedBeacon);

    // Replacing a stop, changing a route and failing a mission all use the same
    // crew guard. Its lifetime is independent of the departing mission instance.
    private bool DepartureGuarded=>waitingCrew || ActiveStop.Present || berthMission.Present;
    internal bool CanDepart(Submarine sub) => !DepartureGuarded || CrewOutside(sub)==0;

    private void ProtectDeparture(Submarine sub)
    {
        if(!CanDepart(sub))waitingCrew=true;
    }

    // A warning belongs to one stop and the actual people outside. A second
    // diver replacing the first invalidates it even if the count is unchanged.
    private Character[] absent=[];
    internal ushort[] AbsentIds {get;private set;}=[];
    private MissionStopSource offeredStop;
    private bool offeredWait;
    private uint offeredPlan,departureSerial;
    internal void CancelDepartureOffer() { absent=[];AbsentIds=[];offeredStop=default; }

    internal (uint Token,int Count) OfferDeparture(Submarine sub,bool ready,bool atBeacon,bool direct=false)
    {
        bool eligible=direct ? DepartureGuarded : waitingCrew || ready || CanAutomaticallyConfirm || BeaconReady(sub,atBeacon);
        int count=eligible ? CrewOutside(sub) : 0;
        if(count==0)
        {
            CancelDepartureOffer();
            return default;
        }
        if(absent.Length!=count || offeredStop!=ActiveStop || offeredPlan!=planRevision ||
            offeredWait!=waitingCrew || !absent.All(person=>departureCrew.Contains(person) && Outside(person)))
        {
            absent=departureCrew.Where(Outside).ToArray();
            AbsentIds=absent.Take(5).Select(member=>(ushort)member.ID).ToArray();
            offeredStop=ActiveStop;offeredPlan=planRevision;offeredWait=waitingCrew;
            departureSerial=departureSerial==uint.MaxValue ? 1 : departureSerial+1;
        }
        return (departureSerial,absent.Length);
    }

    internal bool LeaveWithoutCrew(Submarine sub,uint token,bool ready,bool atBeacon,Func<bool> claim)
    {
        if(token==0 || currentRevision!=MissionCatalogue.Revision() ||
            OfferDeparture(sub,ready,atBeacon).Token!=token)return false;
        if(waitingCrew)
        {
            // The previous objective has already been processed. Do not
            // acknowledge the next one or change its crew policy.
            if(!claim())return false;
            waitingCrew=false;
            InvalidatePlan();
            Departure.Reset();
        }
        else if(visitBeacon)
        {
            if(!AcceptBeacon(sub,atBeacon,claim,leaveCrew:true))return false;
        }
        else if(!TryConfirm(!ready,claim,leaveCrew:true))return false;
        CancelDepartureOffer();
        return true;
    }

    private void ObserveStops()
    {
        var policy=Mod.Settings.Options.Discovery;
        if(pending.Count>0)
            pending.RemoveWhere(m=>
            {
                if(missions.Contains(m))return false;
                // A missing question has never been answered. A mod may later
                // restore this very object to the catalogue.
                known.Remove(m);excluded.Remove(m);discovered.Remove(m);planRevision++;
                return true;
            });
        if(vessel!=null && (selected!=null && !missions.Contains(selected) ||
            berthMission.Mission is {} job && (!missions.Contains(job) || Failed(job))))
            ProtectDeparture(vessel);
        foreach(var m in missions)
        {
            if(known.Add(m))
            {
                planRevision++;
                if(initialized && !Delivery(m))
                {
                    discovered.Add(m);
                    if(policy!=DiscoveryPolicy.Add)excluded.Add(m);
                    if(policy==DiscoveryPolicy.Ask)pending.Add(m);
                }
            }
            if(!confirmed.Contains(m) && !skipped.Contains(m) && Failed(m))
            {
                if(ReferenceEquals(m,selected) && vessel!=null)ProtectDeparture(vessel);
                skipped.Add(m);pending.Remove(m);planRevision++;
            }
        }
        // Never create a second stop when the beacon is the target of an existing assignment.
        lastObservedBeacon=level?.BeaconStation is {Removed:false} b ? b : null;
        var beacon=missions.Any(m=>m is BeaconMission) ? null : lastObservedBeacon;
        if(!ReferenceEquals(extraBeacon,beacon))
        {
            if(visitBeacon)
            {
                if(vessel!=null)ProtectDeparture(vessel);
                selectedByOperator=false;
            }
            if(berthMission.Beacon!=null)ReleaseDockedBerth();
            visitBeacon=false;
            extraBeacon=beacon;
            beaconNew=beacon!=null && initialized;
            beaconPending=beaconNew && policy==DiscoveryPolicy.Ask;
            beaconIncluded=beaconNew && policy==DiscoveryPolicy.Add;
            planRevision++;
        }
        initialized=true;
        if(waitingCrew && vessel!=null && CrewOutside(vessel)==0)waitingCrew=false;
    }

    internal bool Respond(int id,bool add)
    {
        if(currentRevision!=MissionCatalogue.Revision() || !SameBeacon() || !ValidStop(id) || !IsPending(id))return false;
        if(id==BeaconId){beaconPending=false;beaconIncluded=add;}
        else
        {
            var m=missions[id];pending.Remove(m);
            if(add)excluded.Remove(m);else excluded.Add(m);
        }
        InvalidatePlan();
        return true;
    }

    private void InvalidatePlan(){planRevision++;nextRead=catalogueUntil=0;}

    // All ids are validated against the catalogue and plan displayed to the operator.
    internal bool SetItinerary(Steering helm,Submarine sub,int[] ids,bool single,int first,Func<bool> claim)
    {
        if(currentRevision!=MissionCatalogue.Revision() || !SameBeacon() || ids.Length==0 || ids.Length>missions.Length+(ExtraBeacon?1:0) ||
            single && ids.Length!=1 || ids.Distinct().Count()!=ids.Length || ids.Any(id=>!ValidStop(id)) ||
            first!=-1 && !ids.Contains(first))return false;
        if(!claim())return false;
        terminal=helm;vessel=sub;
        ProtectDeparture(sub);
        var previous=ActiveStop;
        bool restore=visiting || selectedByOperator || CrewBerth.HasValue;
        if(!visiting)savedStop=previous;
        visiting=single;
        if(!single)
        {
            for(int j=0;j<missions.Length;j++)
            {
                if(!ValidStop(j))continue;
                if(ids.Contains(j))excluded.Remove(missions[j]);else excluded.Add(missions[j]);
                pending.Remove(missions[j]);
            }
            beaconIncluded=ids.Contains(BeaconId);beaconPending=false;
        }
        if(single)first=ids[0];
        visitBeacon=first==BeaconId;
        visit=single && first>=0?missions[first]:null;
        selected=first>=0?missions[first]:null;
        if(first==-1 && restore)
        {
            if(savedStop.Mission is {} job && missions.Contains(job) && Included(job) && !Resolved(job))selected=job;
            if(beaconIncluded && savedStop.Beacon!=null && ReferenceEquals(savedStop.Beacon,extraBeacon))visitBeacon=true;
        }
        selectedByOperator=selected!=null || visitBeacon;
        if(first!=-1 || ids.Length==1 || previous!=ActiveStop)
        {
            ReleaseDockedBerth();operatorFallback=null;Departure.Reset();
        }
        interrupted=queued=queuedAfter=notification=selectedDelivery=null;
        deliveryRequested=false;
        InvalidatePlan();
        Update(helm,sub);
        if(releasedDock==ActiveStop && (first!=-1 || ids.Length==1))releasedDock=default;
        return true;
    }

    private bool BeaconReady(Submarine sub,bool stopped)
        => visitBeacon && !visiting && !waitingCrew && stopped && CrewBerth is {} berth &&
           Vector2.DistanceSquared(ConvertUnits.ToSimUnits(sub.WorldPosition),new(berth.X,berth.Y))<4 &&
           extraBeacon is {Removed:false} && ReferenceEquals(extraBeacon,Level.Loaded?.BeaconStation) &&
           currentRevision==MissionCatalogue.Revision();

    internal bool CanLeaveBeacon(Submarine sub,bool stopped)=>BeaconReady(sub,stopped) && CrewOutside(sub)==0;

    internal bool AcceptBeacon(Submarine sub,bool stopped,Func<bool> claim,bool leaveCrew=false)
    {
        if(!BeaconReady(sub,stopped) || !leaveCrew && CrewOutside(sub)!=0 || !claim())return false;
        visitBeacon=beaconIncluded=selectedByOperator=false;
        ReleaseDockedBerth();
        InvalidatePlan();
        return true;
    }

    private MissionObjective? BeaconObjective()
    {
        if(extraBeacon==null || extraBeacon.Removed || !Finite(extraBeacon.WorldPosition))return null;
        return new(BeaconId,"МАЯК",extraBeacon.WorldPosition,false,false,false,false,false,"",true)
            {Site=extraBeacon,Catalogue=currentRevision};
    }

    // Only the station that generated this stop may authorize an approach.
    internal static Submarine? BeaconHost(MissionObjective objective,Submarine vessel) =>
        objective.Id==BeaconId && objective.Catalogue==MissionCatalogue.Revision() &&
        Level.Loaded?.BeaconStation is { Removed:false } station && ReferenceEquals(station,objective.Site) &&
        !ReferenceEquals(station,vessel) && !AutopilotScope.Allows(station) ? station : null;
}
