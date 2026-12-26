using System.Diagnostics;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeRuntime
{
    private static readonly Dictionary<Submarine, Context> Contexts = new();
    private static object? session, level;
    internal static bool IsCurrentLevel => ReferenceEquals(level,Level.Loaded);
    internal static bool TryContext(Submarine vessel, out Context context) =>
        Contexts.TryGetValue(vessel, out context!);
    internal static Dictionary<Submarine, Context>.ValueCollection ActiveContexts => Contexts.Values;
    internal static IReadOnlyDictionary<Submarine, Context> ActiveVessels => Contexts;
    internal static Context ContextFor(Submarine vessel)
    {
        if (!Contexts.TryGetValue(vessel, out var context)) Contexts[vessel] = context = new();
        return context;
    }

    public static bool Selected(Steering s) => AutopilotScope.Allows(s) && s.AutoPilot && (s.LevelStartSelected || s.LevelEndSelected) && !s.MaintainPos &&
        s.PosToMaintain == null && !s.navigateTactically && s.AIRamTimer <= 0;
    internal static bool MissionSelected(Steering s)=>Selected(s) && s.LevelStartSelected;
    internal static bool BeginDrive(Steering helm)
    {
        if(Selected(helm))return true;
        if(!Authority || helm.PosToMaintain==null || !IsCurrentLevel ||
            !ReferenceEquals(session,GameMain.GameSession) || !AutopilotScope.Allows(helm) ||
            helm.ControlledSub is not {} vessel || !TryContext(vessel,out var c) ||
            !CanDiscardIdleAnchor(c,helm,vessel))return false;
        FlightCapture.Decision(c);
        helm.PosToMaintain=null;
        helm.unsentChanges=true;
        c.UntilPlan=0;
        return true;
    }
    private static bool Authority
    {
        get
        {
#if CLIENT
            return GameMain.Client == null;
#else
            return true;
#endif
        }
    }
    internal static bool IsAuthority=>Authority;
    // Only the owning automatic post may emit propulsion commands. Each
    // console may have a different neutral level, signal inversion or curve.
    internal static bool Standby(Steering terminal)
    {
        if(!Mod.Active || !AutopilotScope.Allows(terminal))return false;
#if CLIENT
        if(!Authority)return PrototypeNetwork.IsStandby(terminal);
#endif
        return terminal.ControlledSub is {} vessel && Contexts.TryGetValue(vessel,out var c) &&
            c.Owner is {Item.Removed:false} owner && owner!=terminal && owner.ControlledSub==vessel &&
            (Selected(terminal) || terminal.AutoPilot && terminal.MaintainPos && c.Posts.WasOwner(terminal));
    }
    internal static bool QuietSignal(Steering terminal)
        =>Mod.Active && AutopilotScope.Allows(terminal) && terminal.AutoPilot && terminal.HasPower && !terminal.Item.Removed &&
          Mod.Settings.Options.Profile==FlightProfile.Silent;

    internal static void EnsureContext()
    {
        CampaignSettings.Refresh();
        if (!ReferenceEquals(session, GameMain.GameSession) || !ReferenceEquals(level, Level.Loaded))
        {
            foreach (var c in Contexts.Values) SuspendControl(c);
            Contexts.Clear();
            PrototypeDiagnostics.ResetSampling();
            HelmControl.ResetControlStudies();
            ControlWiring.Reset();
            NativeTerrainCache.Reset();
            SilentGunnerPatch.Reset();
            MissionApproach.Reset();
            session = GameMain.GameSession;
            level = Level.Loaded;
        }
        foreach (var old in Contexts.Keys.Where(v => !AutopilotScope.Allows(v) || Contexts[v].Owner is {} owner && !AutopilotScope.Allows(owner)).ToArray())
        {
            var c=Contexts[old];
            if(c.Return!=null && c.Owner is {} post)CancelReturn(post,c);
            DetachPost(old,c);
        }
    }
    private static void DetachPost(Submarine vessel,Context c)
    {
        SuspendControl(c);
        if((!c.Descent.Confirmed && !c.EmergencyStopped) || !AutopilotScope.Allows(vessel))
        {
            Contexts.Remove(vessel);
            return;
        }
        // Losing a console does not release the pause on the surviving hull.
        PrototypeNetwork.InvalidateModeRequests(vessel);
        c.Owner=null;
    }
    internal static void PollControl(Steering terminal)
    {
        if (!AutopilotScope.Allows(terminal))
        {
            PrototypeNetwork.DetachPost(terminal);
            foreach (var pair in Contexts.Where(pair => pair.Value.Owner == terminal).ToArray())
            {
                if(pair.Value.Return!=null)CancelReturn(terminal,pair.Value);
                DetachPost(pair.Key,pair.Value);
            }
#if CLIENT
            OperatorAlertAudio.Stop(terminal);
#endif
            return;
        }
#if CLIENT
        ReportObservation.Observe(terminal);
#endif
        if(!Authority)
        {
#if CLIENT
            FlightCapture.Client(terminal);
            OperatorAlertAudio.Update(terminal,PrototypeNetwork.ReadConsole(terminal),PrototypeNetwork.AlertStream);
#endif
            return;
        }
        EnsureContext();
        SuspendUnboundReturn(terminal);
        // A fresh external velocity signal can skip the native autopilot callback.
        // Reconcile an incidental crew anchor before observing a release, without issuing thrust.
        bool selected=terminal.PosToMaintain==null ? Selected(terminal) : BeginDrive(terminal);
        if(terminal.ControlledSub!=null&&!terminal.Item.Removed)ControlWiring.Survey(terminal);
        bool active=selected && terminal.HasPower && !terminal.Item.Removed;
#if CLIENT
        active &= !terminal.DisableControls;
#endif
        if(terminal.ControlledSub is {} controlled && Contexts.TryGetValue(controlled,out var observed))
        {
            if(CanRefreshSelector(observed,terminal))
                observed.Posts.Observe(terminal,selected,selected && terminal.LevelStartSelected);
            if(observed.Owner==terminal)
            {
                ObserveOwnedSelector(observed,terminal,active);
                observed.Missions.ObserveBerth(controlled);
                IceClearanceController.ObserveWorkCrew(observed);
            }
        }
        foreach(var pair in Contexts)
            if(pair.Value.Owner==terminal && (!active || terminal.ControlledSub!=pair.Key))
                PollInactiveOwner(pair.Value,terminal,pair.Key,selected);
        if(terminal.ControlledSub is {} boat && Contexts.TryGetValue(boat,out var currentBoat) && currentBoat.Owner==terminal)
            FlightCapture.Poll(currentBoat,terminal,boat);
#if CLIENT
        // The alert scheduler needs a snapshot at network cadence, not one
        // full mission catalogue per render frame on every local console.
        if(terminal.ControlledSub is {} sub && Contexts.TryGetValue(sub,out var local))
        {
            if(!local.Posts.PollAlerts(terminal,Timing.TotalTime,terminal.HasPower))return;
        }
        OperatorAlertAudio.Update(terminal,GetConsole(terminal));
#else
        PrototypeNetwork.Publish(terminal,PublishedCommand(terminal));
#endif
    }
    // Route ownership changes on an explicit selection, never merely by opening
    // an unattended console. All decisions are made on the authoritative side.
    internal static bool ClaimNavigation(Steering terminal) => TryClaimNavigation(terminal,departing:false);

    private static bool TryClaimNavigation(Steering terminal,bool departing,bool manualStop=false)
    {
        if(!Authority || !AutopilotScope.Allows(terminal) || !terminal.HasPower ||
            terminal.ControlledSub is not {} vessel || Level.Loaded==null)return false;
        EnsureContext();
        var c = ContextFor(vessel);
        return ClaimPost(c,terminal,vessel,departing,manualStop);
    }

    internal static bool RequestNavigationMode(Steering terminal,int mode)
    {
        if(mode is <0 or >3 || !Authority)return false;
        Submarine? carrier=null;
        if(mode==3 && (!AutopilotScope.Recheck(terminal) || (carrier=AutopilotScope.Carrier(terminal))==null ||
            terminal.ControlledSub!.DockedTo.Any()))
            return false;
        if(!TryClaimNavigation(terminal,departing:mode is 1 or 3,manualStop:mode==0))return false;
        var c=Contexts[terminal.ControlledSub!];
        Api.V1.Release(c);
        // An explicit choice also transfers control when the local selector
        // is already at the requested position on a standby console.
        c.Posts.Observe(terminal,mode!=0,mode==2);
        bool changed=mode!=0 && AcceptProtectedOrder(c,mode==2);
        if(mode==0 || c.Return!=null || carrier!=null || changed)
        {
            StopControlTrial(terminal);
            if(mode==0)
            {
                // A manual stop can explicitly re-arm a failed automatic study.
                // No trial runs until the operator chooses a destination again.
                SuspendControl(c);
                c.PowerHold=false;
                c.Descent.Reset();
                c.DescentAnchor=null;
                HelmControl.RearmAutomaticCalibration(terminal);
            }
            ResetNavigation(c);
            c.Output.ClearCommand();
            c.Return=carrier==null?null:new CarrierNavigation.CarrierReturn(carrier);
            terminal.steeringPath=null;
            if(carrier!=null)
            {
                c.MissionMode=false;
                if(!TacticalBridge.IsTactical(terminal))
                {
                    terminal.AutoPilot=true;
                    terminal.SetDestinationLevelEnd();
                    terminal.unsentChanges=true;
                }
            }
        }
        return true;
    }

    private static void TransferNavigation(Context c,Steering terminal,HandoffReason cause=HandoffReason.Selector)
    {
        ushort previousId=c.Owner?.Item.ID??0;
        if(c.Owner is {} previous)
        {
            if(c.Return!=null)CancelReturn(previous,c);
            StopControlTrial(previous);
            SuspendControl(c);
            ResetNavigation(c);
        }
        c.Output.ClearCommand();
        c.Return=null;
        c.MissionMode=MissionSelected(terminal);
        c.ControlProblem="";
        c.Posts.Assigned(terminal);
        c.Owner=terminal;
        c.LastHandoff=c.LastHandoff.Assign(previousId,terminal.Item.ID,cause,Timing.TotalTime);
        c.PowerHold=false;
        c.LastUpdate=-100;
    }

    public static void Update(Steering terminal, float dt)
    {
        if (!AutopilotScope.Allows(terminal)) return;
        EnsureContext();
        terminal.showIceSpireWarning = false;
        if (!Authority) { HelmOutput.ApplyReplicated(terminal); return; }
        var vessel = terminal.ControlledSub;
        if (vessel == null || Level.Loaded == null || !float.IsFinite(dt) || dt <= 0) { NativeHelm.Stop(terminal); return; }
        var context = ContextFor(vessel);
        if(context.Owner is {} prior && (prior.Item.Removed || prior.ControlledSub!=vessel))
        {
            SuspendControl(context);
            ResetNavigation(context);
            context.Owner=null;
        }
        if(!context.Posts.Grant(context.Owner,terminal,false,context.EmergencyStopped,Timing.TotalTime,
            context.Descent.Confirmed,BotAtHelm(terminal)))
        {
            // The output gate below Steering.Update keeps the backup silent.
            NativeHelm.Stop(terminal);
            return;
        }
        if(!TryReadOrder(context,terminal,vessel,out bool missionMode))
        {
            NativeHelm.Stop(terminal);
            return;
        }
        // Brownouts and pauses stop native UpdateAutoPilot calls. Refresh the command
        // afterward, but do not rewind the route or discard a latched holding target.
        if (NavigationDirector.ObservationInterrupted(Timing.TotalTime,context.LastUpdate))
        {
            context.IceTraffic.Execution.Reset();
            EmergencyController.InterruptDescent(context);
            context.UntilPlan=0;
            context.Planner.Reset();
            context.Smoother.Reset();
            context.ObstaclesCaptured=false;
            context.Docking.RevokeClearance();
        }
        context.LastUpdate = Timing.TotalTime;
        context.LastHelmPosition = vessel.WorldPosition;
        if(context.Return!=null && CarrierNavigation.HoldAttachedCraft(terminal,context,vessel))return;
        if(TryMaintainAttachment(terminal,context,vessel,missionMode,dt))return;
        // A cargo attachment can occupy either port between planning ticks.
        // Retire that approach before reusing its command or declaring arrival.
        if(context.Docking.Alignment is {} pair && (pair.Own.Docked || pair.Target.Docked) && !pair.Attached)
        {
            context.Docking.ResetApproach();
            context.UntilPlan=0;
        }
        if(context.Docking.Alignment?.Attached==true && !missionMode)
        {StopAtCurrent(terminal,context,vessel,"Docking completed: native holding",emergency:false);return;}
        var profile=Mod.Settings.Options.Profile;
        // A mission survey may be waiting on a different ice policy. Drop
        // that provisional leg before reusing a cached command, even when
        // the new profile is still waiting for its sonar or power check.
        if(context.MissionIce!=null && !Mod.Settings.Options.ClearMissionIce)
        {
            ApproachController.EndMissionIce(context);
            context.IceRoute=NVector.Zero;
            context.UntilPlan=0;
        }
        if(context.Profiles.State.Profile!=profile)
        {
            context.Profiles.ApplyEquipment(vessel,profile);
            context.UntilPlan=0;
            context.Smoother.Reset();
            context.PowerWindow.Interrupt();
        }
        ManeuverController.RefreshSonarGate(terminal,context);
        context.GeometryMilliseconds += RoutePlanner.AdvanceSearch(context.Route.Passage.Search ?? context.Route.GeometryJob,
            context.UntilPlan, dt, context.SonarProblem == SonarNavigationProblem.None);
        context.UntilPlan -= dt; context.Route.Tick(dt);
        var order=NavigationDirector.Destination(missionMode,context.Return!=null);
        Api.V1.Refresh(context,terminal,vessel,order);
        if (context.UntilPlan > .00001f && !(context.CheckingPower && context.PowerWindow.Due(Timing.TotalTime)) &&
            context.Director.CanReuse(order,context.SonarProblem!=SonarNavigationProblem.None))
        {
            if(context.Director.Drives)MotionController.AdvanceCommand(context,dt);
            Commit(terminal,context);
            return;
        }
        float elapsed = Math.Clamp(NavigationDirector.PlanPeriod - context.UntilPlan, .05f, .5f);
        context.UntilPlan = NavigationDirector.PlanPeriod;
        context.MotionCheckPending=false;
        context.MotionBudgetLimited=false;
        context.LastGeometryMilliseconds=context.GeometryMilliseconds;
        context.GeometryMilliseconds=0;
        context.ObservedPriority=null;
        context.DirectConflict=default;
        context.CrossingCommand=null;
        context.Candidates=context.Rejected=0;
        context.RecordedCost=null;
        var jitStart=System.Runtime.JitInfo.GetCompilationTime(currentThread:true);
        var watch = Stopwatch.StartNew();
        // Publish continuation only after this tick has selected a live travel
        // route. Planning, sonar holds and unavailable control cannot reuse it.
        context.IceRouteNodes=Array.Empty<NVector>();
        var propulsion=VesselSystems.PreparePropulsion(terminal,context,vessel,missionMode,watch,out var snapshot,out var standby);
        EmergencyController.ObserveDescent(terminal,context,vessel,snapshot,propulsion);
        if(propulsion!=PropulsionState.Ready)
        {
            context.Route.Passage.Reset();
            context.Director.Decide(order,context.EmergencyStopped,false,propulsion,false);
            if(context.Director.OwnsOutput)context.Output.Request(standby);
            Commit(terminal,context);
            context.ObserveDecision();
            return;
        }
        double propulsionMs=watch.Elapsed.TotalMilliseconds;
        VesselSystems.UpdateHull(context, vessel);
        context.ObstaclesCaptured=false;
        WorldSurvey.CollectObstacles(context,vessel,snapshot.State,snapshot.Model);
        snapshot = MotionController.ApplyTravelProfile(terminal,context,vessel,snapshot,missionMode,elapsed);
        WorldSurvey.RefreshEnvironment(context,snapshot);
        EnvironmentCapture.ReadCurrents(snapshot,vessel,context.Connected,context.Currents);
        double worldEnd=watch.Elapsed.TotalMilliseconds;
        PlanActiveOrder(terminal,context,vessel,snapshot,elapsed,order);
        if(!context.Director.Drives){context.Route.Passage.Reset();context.ObserveDecision();return;}
        double planEnd=watch.Elapsed.TotalMilliseconds;
        PublishResult(terminal,context,snapshot,elapsed,dt);
        watch.Stop();
        var cost=new SurveyCost(propulsionMs,worldEnd-propulsionMs,planEnd-worldEnd,
            watch.Elapsed.TotalMilliseconds-planEnd,context.LastGeometryMilliseconds);
        context.Costs.Add(cost);
        context.RecordedCost=cost;
        if(PrototypeDiagnostics.Due(terminal))
            RecordSurvey(terminal,context,snapshot,cost,(System.Runtime.JitInfo.GetCompilationTime(currentThread:true)-jitStart).TotalMilliseconds);
        context.ObserveDecision();
    }
    private static void PublishResult(Steering terminal,Context context,PhysicsSnapshot snapshot,float elapsed,float frameSeconds)
    {
        MotionController.ApplyCommand(terminal,context,snapshot,elapsed,frameSeconds);
        if(context.Director.Phase!=NavigationPhase.DescentHold && context.ObstaclesCaptured && context.ObstaclesComplete)
            UpdateAutomaticDocking(terminal,context,snapshot,elapsed);
        if(context.Docking.MissionAttachment!=null || context.Docking.Alignment?.Attached==true)
        {
            context.Director.Decide(context.Director.Order,context.EmergencyStopped,true,PropulsionState.Ready,false);
        }
        if(context.Docking.Alignment!=null || context.Docking.DockingInProgress)context.Route.Passage.Reset();
        else RouteMonitor.ObservePassage(context,snapshot,elapsed);
        Commit(terminal,context);
    }

    private static void RecordSurvey(Steering terminal,Context context,PhysicsSnapshot snapshot,SurveyCost cost,double jit)
    {
        var path=terminal.SteeringPath;
        string timings=FormattableString.Invariant($"; propulsionMs={cost.Propulsion:F2}; worldMs={cost.World:F2}; planMs={cost.Plan:F2}; outputMs={cost.Output:F2}; jitMs={jit:F2}");
        string? dockNote=context.Docking.MissionDock?.Rejection is {} berthReason ? $"; missionDock={berthReason}" : null;
        PrototypeDiagnostics.Sample(terminal, "Autopilot+", context.Edges.Count, cost.Total,
            context.Detail + dockNote + timings + $"; complete={context.ObstaclesComplete}; routeStepMs={context.LastGeometryMilliseconds:0.000}; geometryRoute={context.Route.GeometryPath!=null}; geometryTarget={context.Route.GeometryPath?.ElementAtOrDefault(context.Route.Progress.GeometryIndex)}; pathIndex={(context.Route.GeometryPath!=null?context.Route.Progress.GeometryIndex:path?.CurrentIndex)}; nodes={context.Route.GeometryPath?.Length??path?.Nodes.Count}; target={path?.CurrentNode?.WorldPosition}; water={snapshot.State.WaterVolume}; fixedWater={snapshot.Model.FixedWaterVolume}; volume={snapshot.Model.TotalHullVolume}; ballast={snapshot.Model.BallastVolume}; neutral={snapshot.Model.NeutralBallastLevel}; modelVmax={snapshot.Model.MaximumHorizontalSpeed:0.00}; mass={snapshot.Model.Mass:0}; force={snapshot.Model.HorizontalForce:0}; pump={snapshot.Model.PumpFlowPerSecond:0}; hullRevision={context.HullGeometry.Revision}; hullRebuilds={context.HullGeometry.Rebuilds}; hullUnchangedRebuilds={context.HullGeometry.UnchangedRebuilds}",context.Threats);
    }


    internal static void NativePathRequested(Steering terminal)
    {
        if (!Authority || !AutopilotScope.Allows(terminal)) return;
        EnsureContext();
        if(terminal.ControlledSub is not {} vessel || !Contexts.TryGetValue(vessel,out var context))return;
        if(!CanRefreshSelector(context,terminal))return;
        if(UnsafeNativeDeparture(terminal,vessel,context))return;
        if(!context.Posts.Changed(terminal,MissionSelected(terminal)))return;
        if(context.Owner!=terminal)
        {
            // The server pairs native flags with a current operator request.
            // A late vanilla path refresh must not steal a newer helm selection.
#if CLIENT
            if(HelmControl.CanOperate(terminal,terminal.user))ClaimNavigation(terminal);
#endif
            return;
        }
        context.EmergencyStopped=false;
        ResetNavigationCore(context,context.MissionMode==MissionSelected(terminal));
        // The request invalidates navigation; geometry calculation starts in Update.
    }
    public static void FailSafe(Steering terminal, Exception error)
    {
        // Establish the stop before touching any adapter or restoring equipment.
        // Never repeat a failed survey, even if a previous calibration exists.
        NativeHelm.Stop(terminal);
        HelmControl.AbortFaultedControlTrial(terminal);
        foreach(var pair in Contexts)
        {
            var c=pair.Value;
            if(c.Owner!=terminal)continue;
            c.Output.ClearCommand();
            c.Return=null;c.EmergencyStopped=true;c.PowerHold=false;
            c.Docking.RevokeClearance();
            PrototypeNetwork.InvalidateModeRequests(pair.Key);
            try { SuspendControl(c);ResetNavigation(c); }
            catch(Exception cleanup) { PrototypeDiagnostics.Error("control-cleanup",cleanup); }
        }
        if(Authority && !terminal.Item.Removed)
        {
            terminal.LevelStartSelected=false;terminal.LevelEndSelected=false;
            try { terminal.SetMaintainPosition();terminal.unsentChanges=true; }
            catch(Exception hold) { terminal.AutoPilot=false;PrototypeDiagnostics.Error("control-hold",hold); }
        }
        PrototypeDiagnostics.Error("control",error);
    }
    public static void Reset()
    {
        if (Authority)
            foreach (var c in Contexts.Values)
                if (c.Owner is { Item.Removed: false } terminal && Selected(terminal)) terminal.SetMaintainPosition();
        foreach(var c in Contexts.Values)SuspendControl(c);
        SilentGunnerPatch.Reset();
        MissionApproach.Reset();

        Contexts.Clear(); PrototypeDiagnostics.ResetSampling(); session = null; level = null;
#if CLIENT
        ReportObservation.Reset();
#endif
        HelmControl.ResetControlStudies();
        ControlWiring.Reset();
        NativeTerrainCache.Reset();
    }
}
