using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal sealed record MissionObjective(int Id, string Name, Vector2? PositionWorld, bool IsCombat,
    bool IsDelivery, bool AwaitingConfirmation, bool Unsupported, bool ConditionsMet, string Status,
    bool RequiresLeavingVessel)
{
    // Recorded alongside the position for replay. A moving group can travel
    // between two mission reads, so matching a stale point is ambiguous.
    internal int? SignalSourceId { get; init; }
    // The local approach and the route survey use the same completed read.
    // A modded mission can publish a different/invalid lazy iterator on the next access.
    internal ReadOnlyMemory<Vector2> VisibleMarkers { get; init; }
    internal uint Catalogue { get; init; }
    // Snapshot for route identity only. Docking must still verify the live target.
    internal Submarine? Site { get; init; }
}
internal sealed record MissionRow(int Id, string Name, string State, bool Selected)
{
    // A completed background task, an automatic departure and a standby post
    // must not advertise a confirmation which this console cannot perform.
    internal string DisplayState(bool canContinue, bool automatic) =>
        State != "Ожидание подтверждения" || Selected && canContinue ? State :
        Selected && automatic ? "Выполняется" : "Ожидание команды";
}

// The protocol identifies missions by position. Bind a position to the same
// set of native objects for the lifetime of an offer, without retaining past rounds.
internal sealed class MissionCatalogue
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Level,MissionCatalogue> rounds = new();
    private static uint generation;
    private GameSession? session;
    private Mission[] entries = [];
    private uint revision;
    internal static uint Revision()
    {
        if (Level.Loaded is not {} level || GameMain.GameSession is not {} game) return 0;
        var index = rounds.GetValue(level, static _ => new());
        if (!ReferenceEquals(index.session,game) || !index.entries.SequenceEqual(game.Missions,System.Collections.Generic.ReferenceEqualityComparer.Instance))
        {
            index.session = game;
            index.entries = game.Missions.ToArray();
            index.revision = ++generation;
        }
        return index.revision;
    }
}

/// <summary>Read-only native mission adapter. No mission state, vessel controls or round transitions are changed.</summary>
internal sealed partial class MissionNavigation
{
    private readonly HashSet<Mission> confirmed = new();
    private readonly HashSet<Mission> skipped = new();
    private readonly HashSet<int> targetIds = new();
    private readonly HashSet<Character> departureCrew = new();
    private readonly HashSet<Submarine> departureVessels = new();
    internal CrewDeparture Departure { get; } = new();
    internal bool CanAutomaticallyConfirm => !visiting && !waitingCrew && Mod.Settings.Options.Resumption==RouteResumption.Automatic &&
        selected is {} mission &&
        !RequiresOperator(mission) && Ready(mission) == true;

    internal bool CanContinue(bool stopped, bool still) => !visiting && !waitingCrew &&
        Current is { AwaitingConfirmation: true } objective && (objective.ConditionsMet
            ? objective.RequiresLeavingVessel || Mod.Settings.Options.Resumption != RouteResumption.Automatic
            : stopped && (!objective.Unsupported || still));

    internal int CrewOutside(Submarine main)
    {
        // CrewManager is the native roster, including bots. Union with living team bodies
        // keeps divers and disconnected player bodies represented independently of UI lists.
        // GetCharacters exists only in the client partial class. GetCharacterInfos is
        // shared with DedicatedServer; reserve-bench entries intentionally have no body.
        var nativeRoster=GameMain.GameSession?.CrewManager?.GetCharacterInfos()
            .Select(info=>info.Character).OfType<Character>() ?? Enumerable.Empty<Character>();
        // Retain disconnected living bodies while they exist in the world, but never
        // wait for a removed body or for a character that has joined another team.
        // A remote terminal on a carrier commands the child, not everyone in
        // its fleet. Keep the people observed aboard that child through a dive.
        var carrier=terminal==null?null:AutopilotScope.Carrier(terminal);
        bool Assigned(Character member)=>!member.Removed && member.TeamID==main.TeamID &&
            (carrier==null || member.CurrentHull?.Submarine==main);
        departureCrew.RemoveWhere(member => member.Removed || member.TeamID != main.TeamID ||
            carrier!=null && member.CurrentHull?.Submarine==carrier);
        foreach (var member in nativeRoster)
            if (Assigned(member)) departureCrew.Add(member);
        foreach (var member in Character.CharacterList)
            if (member.Info != null && Assigned(member)) departureCrew.Add(member);
        if(departureCrew.Count==0)return 0;
        // Only owned craft physically docked to this vessel count as aboard. Merely
        // docking to an outpost or an unrelated ship must not permit departure.
        departureVessels.Clear();
        departureVessels.Add(main);
        foreach(var sub in main.GetConnectedSubs())
            if(AutopilotScope.SameFleet(main,sub))departureVessels.Add(sub);
        return KnownCrewOutside();
    }

    // Work requests are issued after a full roster check. Re-read the same
    // crew's live hulls between planning ticks without scanning the whole level.
    private bool Outside(Character member)
    {
        if(member.Removed)return false;
        var hull=member.CurrentHull;
        return CrewDeparture.MustWait(member.IsDead,hull!=null,
            hull?.Submarine is {} sub && departureVessels.Contains(sub));
    }

    internal int KnownCrewOutside()
    {
        int outside=0;
        foreach(var member in departureCrew)
            if(Outside(member))outside++;
        return outside;
    }
    private GameSession? session;
    private Level? level;
    private Mission[] missions = Array.Empty<Mission>();
    private Mission? selected;
    internal Mission? SelectedMission=>selected;
    private MissionStopSource releasedDock;
    internal bool DockReleased=>releasedDock.Present && releasedDock==ActiveStop;
    internal void RememberUndock(MissionStopSource source)
    {
        releasedDock=source;
        if(vessel!=null && source==ActiveStop)ProtectDeparture(vessel);
    }
    private Mission? selectedDelivery;
    private bool deliveryRequested;
    private Mission? queued;
    private Mission? queuedAfter;
    internal bool HasQueuedChoice => queued != null;
    private MissionStopSource berthMission;
    // The verified swim belongs to one occupied berth. It describes the
    // path from the hatch only, never a route that steering may follow.
    internal sealed record CrewAccess(NVector Hatch,NVector Entrance,NVector Inward,ReadOnlyMemory<NVector> Path);
    private CrewAccess? berthAccess;
    private float pendingAccessRadius;
    internal float PendingAccessRadius=>CrewBerth.HasValue && waitingForAccess && berthAccess==null?
        pendingAccessRadius:0;
    private float accessRadius;
    internal CrewAccess? HeldAccess=>CrewBerth.HasValue?berthAccess:null;
    internal float HeldAccessRadius=>HeldAccess==null?0:accessRadius;
    internal readonly record struct WreckSite(Submarine Host,System.Numerics.Vector2 Signal);
    private WreckSite? wreckSite;
    internal WreckSite? HeldWreck => CrewBerth.HasValue ? wreckSite : null;
    private System.Numerics.Vector2 crewBerth;
    private bool waitingForAccess;
    private double nextBerthCheck;
    // The working position belongs to the mission, not to an item marker or its
    // index in a refreshed mission catalogue. Only an explicit choice releases it.
    internal System.Numerics.Vector2? CrewBerth => berthMission.Present && ActiveStop==berthMission ? crewBerth : null;
    internal void ReleaseDockedBerth()
    {
        berthMission=default;waitingForAccess=false;
        berthAccess=null;wreckSite=null;pendingAccessRadius=0;
    }
    internal void ReleaseUnsafeBerth()
    {
        if(!CrewBerth.HasValue)return;
        ReleaseDockedBerth();
    }
    internal void HoldForCrew(System.Numerics.Vector2 anchor,bool temporary=false,WreckSite? wreck=null,CrewAccess? access=null)
    {
        if (!ActiveStop.Present || (!visitBeacon && !wreck.HasValue && !RequiresLeavingVessel(selected!)) || CrewBerth.HasValue) return;
        berthMission = ActiveStop;
        crewBerth = anchor;
        wreckSite=wreck;
        waitingForAccess=temporary && !wreck.HasValue;
        pendingAccessRadius=0;
        nextBerthCheck=0;
        StoreAccess(anchor,wreck.HasValue?null:access);
    }

    // Keep only the request across navigation resets. Partial path searches
    // belong to the transient scene and must start over after an outage.
    internal void RequestAccessReview(NVector berth,float radius)
    {
        if(CrewBerth==berth && waitingForAccess && berthAccess==null && float.IsFinite(radius) && radius>0)
            pendingAccessRadius=radius;
    }

    internal void FinishAccessReview(NVector berth,CrewAccess? access)
    {
        if(CrewBerth!=berth || PendingAccessRadius<=0)return;
        pendingAccessRadius=0;
        StoreAccess(berth,access);
    }

    private void StoreAccess(NVector anchor,CrewAccess? access)
    {
        berthAccess=access is {Path.Length:>=2}?access:null;
        accessRadius=0;
        if(berthAccess!=null)
        {
            foreach(var point in berthAccess.Path.Span)
            {
                float distance=NVector.Distance(anchor,point);
                if(!float.IsFinite(distance)){berthAccess=null;break;}
                accessRadius=Math.Max(accessRadius,distance);
            }
            // Retain the verified corridor after a reset of the route survey.
            accessRadius=Math.Min(220,accessRadius+6);
        }
    }
    // The observation belongs to the latched mission, even while a background
    // completion has temporarily taken over the console.
    internal bool OwnsAccessWatch(MissionStopSource source) =>
        waitingForAccess && source.Present && source==berthMission;

    // Completing a survey at the current berth never releases or moves it.
    internal void ConfirmBerthAccess()
    {
        if(HeldAccess!=null)waitingForAccess=false;
    }

    // Polling continues during a brownout, when steering updates can stop.
    internal void ObserveBerth(Submarine main)
    {
        if(!waitingForAccess || !berthMission.Present)return;
        if(Timing.TotalTime<nextBerthCheck)
        {
            // Even a brief exit commits a temporary berth. Keep the more
            // expensive roster and connection refresh on its own cadence.
            if(KnownCrewOutside()>0)waitingForAccess=false;
            return;
        }
        nextBerthCheck=Timing.TotalTime+.2;
        if(CrewOutside(main)>0)waitingForAccess=false;
    }
    // A temporary stop belongs to the mission just like a verified berth.
    // Seeing a diver outside permanently commits it, even after they return.
    internal bool TryResumeAccess(bool crewOutside,bool opening)
    {
        if(berthMission.Present && berthMission!=ActiveStop)return false;
        if(crewOutside)waitingForAccess=false;
        if(!opening || crewOutside || CrewBerth.HasValue && !waitingForAccess)return false;
        ReleaseDockedBerth();
        return true;
    }
    private Mission? interrupted;
    private Mission? notification;
    private Mission? operatorFallback;
    private Steering? terminal;
    private Submarine? vessel;
    private double nextRead;
    private MissionOrder order = MissionOrder.Nearest;
    
    private bool selectedByOperator;
    private bool interruptedByOperator;
    public MissionObjective? Current { get; private set; }
    public MissionRow[] Rows { get; private set; } = Array.Empty<MissionRow>();
    public IReadOnlyCollection<int> CurrentTargetIds => targetIds;
    public bool IsCurrentTarget(Character creature) => targetIds.Contains(creature.ID);
    public bool AllConfirmed { get; private set; }
    public bool WaitingForSelection => !visiting && !waitingCrew && !AwaitingDiscovery && Current == null && !AllConfirmed && order == MissionOrder.Manual;
    internal bool WaitingForSignal => CrewBerth == null &&
        Current is { IsDelivery:false, AwaitingConfirmation:false, PositionWorld:null };
    internal const string AwaitingSignal = "Ожидание навигационных данных";
    // Console reads can run while motion is suspended. Compare against what
    // steering last used, not the most recent (possibly identical) UI read.
    private (MissionStopSource Source, bool Combat, bool Waiting, Submarine? Site) route;
    internal bool UpdateRouteIdentity()
    {
        // The last unscanned room can identify a new structure without moving
        // the signal. Once the crew is committed, their berth takes precedence.
        var site = CrewBerth.HasValue && !waitingForAccess ? route.Site : Current?.Site;
        var current = (ActiveStop, Current?.IsCombat == true, WaitingForSignal, site);
        if (route == current) return false;
        route = current;
        return true;
    }
    private object? catalogueSession,catalogueLevel,catalogueSelection;
    private double catalogueUntil;
    private uint catalogueRevision, currentRevision;
    private int catalogueResolved=-1;
    private MissionRow[] catalogue=Array.Empty<MissionRow>();

    // Browsing never selects an objective or asks PathFinder to calculate a route.
    // Read the live session so start-of-round side objectives and newly added missions are visible in manual/direct mode too.
    internal MissionRow[] BrowseRows(bool direct)
    {
        int resolved=confirmed.Count+skipped.Count;
        var displaySelection=direct?selectedDelivery:selected;
        uint revision=MissionCatalogue.Revision();
        if(catalogueRevision==revision && ReferenceEquals(catalogueSession,GameMain.GameSession) && ReferenceEquals(catalogueLevel,Level.Loaded) &&
            ReferenceEquals(catalogueSelection,displaySelection) && catalogueResolved==resolved && Timing.TotalTime<catalogueUntil)return catalogue;
        catalogueRevision=revision;
        catalogueSession=GameMain.GameSession;catalogueLevel=Level.Loaded;catalogueSelection=displaySelection;
        catalogueResolved=resolved;catalogueUntil=Timing.TotalTime+.5;
        bool sameRound=ReferenceEquals(session,GameMain.GameSession) && ReferenceEquals(level,Level.Loaded);
        return catalogue=BuildRows(GameMain.GameSession?.Missions ?? Enumerable.Empty<Mission>(),displaySelection,sameRound,direct);
    }

    private MissionRow[] BuildRows(IEnumerable<Mission> source, Mission? displaySelection, bool sameRound=true, bool direct=false) =>
        source.Select((m,i)=>new MissionRow(i,m.Name.Value,
            sameRound && confirmed.Contains(m)?"Подтверждено":sameRound && skipped.Contains(m)?"Проваленное задание пропущено":
            Failed(m)?"Задание провалено":ReadyEnRoute(m)?"Ожидание подтверждения":
            sameRound && !direct && ReferenceEquals(m,selected) && WaitingForSignal ? AwaitingSignal :
            sameRound && ReferenceEquals(m,queued)?"Следующая цель":Delivery(m)?"Доставка до пункта назначения":Supported(m)?"Выполняется":"Требуется оператор",
            sameRound && ReferenceEquals(m,displaySelection) && (!direct || !Resolved(m) && !m.Completed && !Failed(m)))).ToArray();

    internal MissionObjective? ReadForConsole(Steering helm, Submarine sub) => Update(helm, sub);

    public MissionObjective? Update(Steering helm, Submarine sub)
    {
        terminal = helm; vessel = sub;
        if (!ReferenceEquals(session, GameMain.GameSession) || !ReferenceEquals(level, Level.Loaded))
        {
            ClearItinerary();
            session = GameMain.GameSession; level = Level.Loaded; confirmed.Clear(); skipped.Clear(); departureCrew.Clear(); departureVessels.Clear(); Departure.Reset(); selected = null; selectedDelivery = null; queued = null; interrupted = null; operatorFallback = null; selectedByOperator = false; nextRead = 0;
            ReleaseDockedBerth();queuedAfter = null; deliveryRequested = false; route = default;
            releasedDock=default;notification=null;
        }
        var options = Mod.Settings.Options;
        if (order != options.Order)
        {
            // Switching to manual ordering must not silently keep an automatically chosen route.
            if (options.Order == MissionOrder.Manual && !selectedByOperator)
            {
                if(ActiveStop.Present)ProtectDeparture(sub);
                selected = null; interrupted = null; visitBeacon=false;
            }
            order = options.Order; nextRead = 0;
        }
        // Both the console and steering may be first to observe a slot change.
        // Never use a previous mission's signal or docking host for its successor.
        var revision = MissionCatalogue.Revision();
        if (Timing.TotalTime < nextRead && currentRevision == revision && SameBeacon()) return Current;
        nextRead = Timing.TotalTime + .5;
        currentRevision = revision;
        catalogueUntil = 0;
        var previousSelection = selected;
        missions = session?.Missions.ToArray() ?? Array.Empty<Mission>();
        if(AutopilotScope.Carrier(helm)!=null)CrewOutside(sub);
        ObserveStops();
        if(visiting)
            selected=visit!=null && missions.Contains(visit) && !Resolved(visit)?visit:null;
        else if(!visitBeacon)UpdateSelection();
        if (!ReferenceEquals(previousSelection, selected))
        {
            operatorFallback = null;
            Departure.Reset();
        }
        targetIds.Clear();
        Current = visitBeacon ? BeaconObjective() : selected == null ? null : Read(selected);
        if (selected is MonsterMission hunt && Current is { IsCombat: true, ConditionsMet: false })
            foreach (var target in hunt.allMonsters)
                if (IsActiveHuntTarget(target)) targetIds.Add(target.ID);
        // Arrival completes deliveries through the native round transition.
        // A failed escort still follows the selected failure policy.
        AllConfirmed = !visiting && !beaconIncluded && !beaconPending && pending.Count==0 &&
            missions.All(m => !Included(m) || Resolved(m) || Delivery(m));
        Rows = BuildRows(missions,selected);
        return Current;
    }

    private void ResumeInterrupted()
    {
        selected = interrupted;
        selectedByOperator = selected != null && interruptedByOperator;
        interrupted = notification = null;
    }

    private void UpdateSelection()
    {
        if(selected!=null && !Included(selected))selected=null;
        if (berthMission.Mission is {} job && (!missions.Contains(job) || Resolved(job))) ReleaseDockedBerth();
        if (queued != null && (!missions.Contains(queued) || Resolved(queued) || LatchedCompletion(queued))) queued = queuedAfter = null;
        if (queuedAfter != null && (!missions.Contains(queuedAfter) || Resolved(queuedAfter))) queuedAfter = null;
        if (selected != null && (!missions.Contains(selected) || Resolved(selected)))
        { selected = null; selectedByOperator = false; deliveryRequested = false; }
        var newlyReady = missions.FirstOrDefault(m => Included(m) && !Resolved(m) && ReadyEnRoute(m));
        // A notification about another site is not a new navigation order.
        // If it expires before acknowledgement, restore the interrupted stop,
        // including a reservation made while the notification was visible.
        if (interrupted != null && (!missions.Contains(interrupted) || Resolved(interrupted))) interrupted = null;
        if (notification != null && !ReferenceEquals(notification,selected)) notification = null;
        if (notification != null)
        {
            if (queuedAfter != null && queuedAfter != interrupted && !ReadyEnRoute(queuedAfter) && !Failed(queuedAfter))
                queuedAfter = interrupted;
            if (newlyReady == null || ReferenceEquals(newlyReady,interrupted))
                ResumeInterrupted();
        }
        if (newlyReady != null && !ReferenceEquals(newlyReady, selected))
        {
            // Power at a beacon can disappear while an earlier objective is
            // awaiting confirmation. Retain the attended berth in either state.
            if (selected != null && interrupted == null &&
                (ReferenceEquals(selected,berthMission.Mission) || !ReadyEnRoute(selected) && !Failed(selected)))
            { interrupted = selected; interruptedByOperator = selectedByOperator; }
            selected = notification = newlyReady;
        }
        // Confirming a background task can release its queuedAfter marker.
        // It cannot release the occupied berth to start a reserved leg.
        if (selected == null && interrupted != null && ReferenceEquals(interrupted,berthMission.Mission))
            ResumeInterrupted();
        if (selected == null && queuedAfter != null) selected = queuedAfter;
        if (selected == null && queued != null)
        {
            selected = queued;
            selectedByOperator = true;
            ReleaseDockedBerth();
            deliveryRequested = Delivery(selected);
            if (deliveryRequested) selectedDelivery = selected;
            queued = interrupted = null;
        }
        // A provisional automatic choice made before any signals existed must
        // not block a mission that has since published a usable destination.
        if (selected != null && newlyReady == null && !selectedByOperator && order == MissionOrder.Nearest &&
            queuedAfter == null && interrupted == null && WaitingForSignal)
            selected = Nearest();
        if (selected == null && !visitBeacon)
        {
            if (interrupted != null) ResumeInterrupted();
            if (selected == null && order == MissionOrder.Nearest) selected = Nearest();
        }
    }

    // Consume a queued delivery once. The direct-mode highlight remains visible,
    // but returning to mission mode must not reissue the operator's old choice.
    internal bool ConsumeDelivery()
    {
        if (!deliveryRequested || selected == null || !ReferenceEquals(selected,selectedDelivery) ||
            Current is not {IsDelivery:true, AwaitingConfirmation:false}) return false;
        deliveryRequested = false;
        selected = null; selectedByOperator = false;
        Current = null; nextRead = 0;
        return true;
    }

    private static bool ReadyEnRoute(Mission mission) => !Delivery(mission) && Ready(mission) == true;
    private bool HasPendingDecision => Current?.AwaitingConfirmation == true ||
        missions.Any(m => Included(m) && !Resolved(m) && ReadyEnRoute(m));

    public bool Select(int id) => id >= 0 && id < missions.Length && !Delivery(missions[id]) && TrySelect(id,null,out _);
    internal bool SelectDelivery(int id) => id >= 0 && id < missions.Length && Delivery(missions[id]) && TrySelect(id,null,out _);

    internal static bool CanReleaseEmergency(bool freshAfterStop, Submarine sub, Func<Submarine,bool> supported) =>
        freshAfterStop && !supported(sub) && !sub.GetConnectedSubs().Any(s=>s!=sub && !s.Info.IsOutpost && supported(s));

    // Validate the request before changing posts. A conflicting request which
    // loses ownership on this tick must not overwrite the accepted mission.
    internal bool TrySelect(int id,Func<bool>? claim,out bool delivery)
    {
        delivery = false;
        if (id < 0 || id >= missions.Length || currentRevision != MissionCatalogue.Revision()) return false;
        var choice = missions[id];
        if (Resolved(choice) || LatchedCompletion(choice) || Failed(choice) || ReadyEnRoute(choice)) return false;
        bool reserve = HasPendingDecision;
        if (reserve && ReferenceEquals(choice,selected)) return false;
        if (!reserve && Delivery(choice) && vessel!=null && !CanDepart(vessel))return false;
        if (claim?.Invoke() == false) return false;
        // A legacy reservation can replace a standalone beacon immediately
        // when a native objective has just become ready in the background.
        if((!reserve || visitBeacon) && vessel!=null)ProtectDeparture(vessel);
        visiting=visitBeacon=false;visit=null;excluded.Remove(choice);pending.Remove(choice);InvalidatePlan();
        if (ReferenceEquals(releasedDock.Mission,choice)) releasedDock=default;
        delivery = Delivery(choice);
        catalogueUntil = 0;
        if (reserve)
        {
            queued = choice;
            if (Current?.AwaitingConfirmation == true) queuedAfter ??= selected;
            // A mission may have finished between the last half-second read
            // and this click. Publish the choice and its decision together.
            nextRead = 0;
            if (terminal != null && vessel != null) Update(terminal,vessel);
            if (queued != null && Current?.AwaitingConfirmation == true) queuedAfter ??= selected;
            return true;
        }
        queued = queuedAfter = interrupted = notification = null;
        ReleaseDockedBerth(); deliveryRequested = false;
        if (delivery) selectedDelivery = choice;
        else
        {
            selected = choice; selectedByOperator = true; operatorFallback = null; nextRead = 0;
            if (terminal != null && vessel != null) Update(terminal, vessel);
        }
        return true;
    }

    public bool Confirm(bool automatic = false) => TryConfirm(automatic,null);
    internal bool TryConfirm(bool automatic, Func<bool>? claim, bool leaveCrew=false)
    {
        // Re-evaluate revocable conditions (notably beacon power and item delivery) at click time.
        if (selected == null || currentRevision != MissionCatalogue.Revision()) return false;
        var fresh = Read(selected);
        if (!fresh.AwaitingConfirmation || automatic && (!fresh.ConditionsMet || fresh.RequiresLeavingVessel ||
            Mod.Settings.Options.Resumption!=RouteResumption.Automatic))
        {
            Current = fresh;
            Rows = BuildRows(missions,selected);
            catalogueUntil = nextRead = 0;
            Departure.Reset();
            if (!fresh.AwaitingConfirmation && notification != null && terminal != null && vessel != null)
                Update(terminal,vessel);
            return false;
        }
        if (claim?.Invoke() == false) return false;
        // A background acknowledgement is not an operator route change.
        if(!leaveCrew && (notification==null || interrupted==null) && vessel!=null)ProtectDeparture(vessel);
        if (automatic && order == MissionOrder.Manual && !interruptedByOperator &&
            !ReferenceEquals(interrupted,berthMission.Mission)) interrupted = null;
        Departure.Reset();
        confirmed.Add(selected); InvalidatePlan(); selected = null; selectedByOperator = false; operatorFallback = null; nextRead = 0;
        if (terminal != null && vessel != null) Update(terminal, vessel);
        return true;
    }

    // Called by the controller only after latching a safe stop. A large hull or an unreachable
    // waypoint can require stopping farther away than the nominal one-hundred-metre approach.
    public void AllowOperatorFallback()
    {
        if (selected == null || Supported(selected)) return;
        operatorFallback = selected;
        Current = Read(selected);
    }

    private MissionObjective Read(Mission mission)
    {
        bool ready = ReadyEnRoute(mission);
        bool failed = Failed(mission), delivery = Delivery(mission), unsupported = !Supported(mission);
        // Only a crew berth is latched. A vanished marker is not a destination.
        Span<Vector2> markers=stackalloc Vector2[8];
        var position = Position(mission,out var sourceId,markers,out int count);
        bool near = !position.HasValue || vessel != null && Vector2.Distance(vessel.WorldPosition, position.Value) <= 12500;
        bool awaitConfirmation = ready || failed || unsupported && (near || ReferenceEquals(operatorFallback, mission));
        bool combat = mission is MonsterMission hunt && hunt.allMonsters.Any(IsActiveHuntTarget);
        string status = failed ? "Задание провалено. Ожидание решения оператора." : ready ?
            "Условия задания выполнены. Верните экипаж и подтвердите продолжение." : delivery ?
            "Следование в пункт доставки. Завершение подтверждается игрой при переходе." : unsupported ?
            "Автоматический подход к цели недоступен. Ожидание команд оператора." : !position.HasValue ?
            "Сигнал цели недоступен. Удержание позиции до уточнения задания." : combat ?
            "Сопровождение сигнала боевой цели." : "Подход к месту выполнения задания. Требуется работа экипажа.";
        return new(Array.IndexOf(missions, mission), mission.Name.Value, position, combat, delivery,
            awaitConfirmation, unsupported, ready, status, RequiresOperator(mission))
        {
            SignalSourceId=sourceId,
            Catalogue=currentRevision,
            VisibleMarkers=markers[..count].ToArray(),
            Site=position is {} point && vessel!=null && !awaitConfirmation && !combat && !delivery && !unsupported
                ? ResolveSite(mission,point,vessel) : null
        };
    }

    private Mission? Nearest()
    {
        if (vessel == null || terminal == null) return null;
        Mission? best = null, waiting = null; float bestCost = float.PositiveInfinity;
        float TravelCost(Vector2 point)
        {
            // Compare every available stop over the same waypoint network.
            var finder=terminal.pathFinder ??=new PathFinder(WayPoint.WayPointList,isCharacter:false){GetNodePenalty=terminal.GetNodePenalty};
            var path=finder.FindPath(ConvertUnits.ToSimUnits(vessel.WorldPosition),ConvertUnits.ToSimUnits(point),null,"Mission route ordering");
            if(path.Unreachable || path.Nodes.Count==0)return float.PositiveInfinity;
            Vector2 previous=vessel.WorldPosition;
            float cost=0;
            foreach(var node in path.Nodes) { cost+=Vector2.Distance(previous,node.WorldPosition);previous=node.WorldPosition; }
            return cost+Vector2.Distance(previous,point);
        }
        foreach (var mission in missions.Where(m => Included(m) && !Resolved(m) && !Delivery(m)))
        {
            var p = Position(mission,out _);
            if (!p.HasValue) { waiting ??= mission; continue; }
            float cost = TravelCost(p.Value);
            // Even an unreachable mission remains selectable and gets an explicit operator fallback.
            if (best == null || cost < bestCost) { best = mission; bestCost = cost; }
        }
        if(beaconIncluded && extraBeacon is {Removed:false} beacon && Finite(beacon.WorldPosition) &&
            (best==null || TravelCost(beacon.WorldPosition)<bestCost))
        {
            visitBeacon=true;
            return null;
        }
        return best ?? waiting;
    }

    private static bool Delivery(Mission m) => m is CargoMission or EscortMission or GoToMission;
    private bool RequiresOperator(Mission m) => RequiresLeavingVessel(m) ||
        ReferenceEquals(m,berthMission.Mission) && wreckSite.HasValue;
    private static bool RequiresLeavingVessel(Mission m) => m is
        BeaconMission or MineralMission or NestMission or SalvageMission or ScanMission or
        EliminateTargetsMission or AbandonedOutpostMission;
    private bool Resolved(Mission mission) => confirmed.Contains(mission) || skipped.Contains(mission);
    private static bool Supported(Mission m) => m is MonsterMission or MineralMission or NestMission or SalvageMission or
        BeaconMission or ScanMission or EliminateTargetsMission or SubmarineEncounterMission or AbandonedOutpostMission || Delivery(m);
    // DisplayAsFailed is client-only. These shared native states are the predicates behind that UI.
    private static bool Failed(Mission m) => m.Failed || m is AbandonedOutpostMission { State: 5 } || m is EscortMission { State: 1 };
    // A powered beacon can go dark again before departure. Use its live
    // predicate consistently for selection, queue retention and confirmation.
    private static bool LatchedCompletion(Mission m) => m.Completed && m is not BeaconMission;
    private static bool? Ready(Mission m)
    {
        if (Failed(m)) return false;
        if (LatchedCompletion(m)) return true;
        try { return NativeReadiness(m); }
        catch (Exception error)
        {
            PrototypeDiagnostics.Error("mission-readiness",error);
            return null;
        }
    }

    private static bool? NativeReadiness(Mission m)
    {
        bool? ready = m switch
        {
            MineralMission mineral => mineral.EnoughHaveBeenCollected(),
            NestMission nest => nest.AllItemsDestroyedOrRetrieved(),
            SalvageMission salvage => salvage.DetermineCompleted(CampaignMode.TransitionType.None),
            CargoMission cargo => cargo.DetermineCompleted(CampaignMode.TransitionType.None),
            EscortMission escort => escort.DetermineCompleted(CampaignMode.TransitionType.None),
            BeaconMission => Level.Loaded is {BeaconStation.Removed:false} level && level.CheckBeaconActive(),
            ScanMission scan => scan.AllTargetsScanned(),
            MonsterMission monster => monster.State > 0,
            EliminateTargetsMission eliminate => eliminate.State > 0,
            SubmarineEncounterMission encounter => encounter.State > 1,
            AbandonedOutpostMission abandoned => abandoned.State > 0 && abandoned.State != 5,
            _ => Level.Loaded != null && GameMain.GameSession?.IsRunning == true
                ? m.DetermineCompleted(CampaignMode.TransitionType.None) : null
        };
        return ready==true && m.completeCheckDataAction is {} extra?extra.GetSuccess():ready;
    }

    private Vector2? Position(Mission mission,out int? sourceId) =>
        Position(mission,out sourceId,Span<Vector2>.Empty,out _);

    private Vector2? Position(Mission mission,out int? sourceId,Span<Vector2> markers,out int count)
    {
        sourceId=null;
        count=0;
        if (vessel == null) return null;
        if (Delivery(mission)) return Level.Loaded?.EndExitPosition is {} exit && Finite(exit) ? exit : null;
        // The native beacon iterator dereferences Mission.level even before
        // testing for a station. A newly registered mission may not be started.
        if (mission is BeaconMission)
            return Level.Loaded?.BeaconStation is { Removed:false } beacon && Finite(beacon.WorldPosition)
                ? beacon.WorldPosition : null;
        if (mission is MonsterMission hunt)
        {
            var living = hunt.allMonsters.Where(IsActiveHuntTarget)
                .OrderBy(c => Vector2.DistanceSquared(vessel.WorldPosition, c.WorldPosition)).FirstOrDefault();
            if (living != null)
            {
                sourceId=living.ID;
                return living.WorldPosition;
            }
        }
        if (mission is SubmarineEncounterMission encounter)
        {
            if (encounter.MissionSub is not { Removed:false } target) return null;
            if (!encounter.subCurrentlyHidden) return Finite(target.WorldPosition) ? target.WorldPosition : null;
        }
        Vector2? closest = null;
        try
        {
            // SonarLabels is lazy. Discard a partial snapshot if an external
            // provider loses its target during enumeration and retry next read.
            foreach (var marker in Markers(mission,vessel))
            {
                if(!Finite(marker))continue;
                if(mission is not SalvageMission && count<markers.Length)markers[count++]=marker;
                if (closest == null ||
                    Vector2.DistanceSquared(vessel.WorldPosition, marker) < Vector2.DistanceSquared(vessel.WorldPosition, closest.Value))
                    closest = marker;
            }
        }
        catch (Exception error)
        {
            PrototypeDiagnostics.Error("mission-position",error);
            count=0;
            return null;
        }
        if (closest is not {} point) return null;
        // Submarine navigation ends at the cave entrance; divers handle the interior.
        if (mission is MineralMission or NestMission && Level.Loaded != null)
            foreach (var cave in Level.Loaded.Caves)
                if (cave.MissionsToDisplayOnSonar.Contains(mission) && cave.Area.Contains(point))
                    return new Vector2(cave.StartPos.X, cave.StartPos.Y);
        return point;
    }

    private static bool IsActiveHuntTarget(Character character) =>
        character is { Removed:false, DisabledByEvent:false } && !MonsterMission.IsEliminated(character) &&
        character.Submarine == null && Finite(character.WorldPosition);

    // A site is the single native owner of the remaining objectives. No
    // coordinate match with a passing hull can make it a docking candidate.
    internal static Submarine? ResolveSite(Mission? mission,Vector2 signal,Submarine vessel)
    {
        Submarine? host=null;
        bool Include(Submarine? next)
        {
            if(next is not {Removed:false} || next==vessel || AutopilotScope.Allows(next))return false;
            host??=next;
            return ReferenceEquals(host,next);
        }
        switch(mission)
        {
            case BeaconMission:
                return Include(Level.Loaded?.BeaconStation)?host:null;
            case EliminateTargetsMission eliminate:
                return Include(eliminate.TargetSub)?host:null;
            case SubmarineEncounterMission {subCurrentlyHidden:false} encounter:
                return Include(encounter.MissionSub)?host:null;
            case AbandonedOutpostMission abandoned:
                foreach(var target in abandoned.Targets)
                    if(target is {Removed:false} && !Include(target.Submarine))return null;
                return host?.Info.IsOutpost==true?host:null;
            case ScanMission scan:
                foreach(var target in scan.scanTargets)
                    if(!target.Value && !Include(target.Key.Submarine))return null;
                return host;
            case SalvageMission salvage:
                foreach(var marker in SalvageMarkers(salvage,vessel))
                    if(marker.Position==signal && !Include(marker.Host))return null;
                return host;
            default:
                return null;
        }
    }

    // Resolve ownership from the very same visible marker list used for
    // navigation, even when a mission has more than one host structure.
    internal static IEnumerable<(Vector2 Position,Submarine? Host,Item Item)> SalvageMarkers(SalvageMission salvage,Submarine vessel)
    {
        // Native SonarLabels uses Character.Controlled for PointToSub, absent on a dedicated server.
        foreach (var target in salvage.targets)
        {
            bool notFound=target.State==SalvageMission.Target.RetrievalState.None;
            if (target.Retrieved && target.HideLabelAfterRetrieved || notFound && target.HideLabelWhenNotFound || !notFound && target.HideLabelWhenFound) continue;
            if (target.Item is {Removed:false} item)
            {
                if (target.PointToSub && item.Submarine is {} host && notFound)
                {
                    if (host!=vessel && !host.Removed) yield return (host.WorldPosition,host,item);
                }
                else if (item.ParentInventory?.Owner is not Item container || !salvage.targets.Any(t=>t.Item==container && !t.SonarLabel.IsNullOrEmpty()))
                {
                    var owner=item.GetRootInventoryOwner();
                    if (owner is not Character && owner?.Removed!=true)
                        yield return (owner?.WorldPosition ?? item.WorldPosition,item.Submarine,item);
                }
            }
            if (!target.AllowContinueBeforeRetrieved && !target.Retrieved) yield break;
        }
    }

    private static IEnumerable<Vector2> Markers(Mission mission,Submarine vessel)
    {
        if (mission is SalvageMission salvage)
        {
            foreach(var marker in SalvageMarkers(salvage,vessel))yield return marker.Position;
            yield break;
        }
        if (mission.SonarLabels is {} labels)
            foreach (var label in labels) yield return label.Position;
    }
    private static bool Finite(Vector2 p) => float.IsFinite(p.X) && float.IsFinite(p.Y);
}
