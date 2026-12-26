using Barotrauma;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;
using Context=EnhancedAutopilot.Prototype.PrototypeRuntime.Context;

namespace EnhancedAutopilot.Prototype;

internal sealed partial class DiagnosticReadout
{
    private static string XY(XVector v)=>$"({N(v.X)},{N(v.Y)})";
    private static string XY(NVector v)=>$"({N(v.X)},{N(v.Y)})";
    private static NVector Metres(XVector v)=>GameVector.Num(ConvertUnits.ToSimUnits(v));
    private static string Missing(string? value)=>string.IsNullOrWhiteSpace(value)?"none":value;
    private static string Timer(int seconds)=>seconds<0?"inactive":seconds.ToString();
    private static string Stage(Context c)=>c.Suspended?"suspended":c.EmergencyStopped?"emergency":c.Director.Phase.ToString();
    private static string Handoff(HelmHandoff h)=>h.To==0?"handoff=none":
        $"handoff={h.Reason} fromHelm={h.From} toHelm={h.To} handoffAge={Age(h.At)}";
    private string NoPlan()
    {
        if(Vessel==null)return "no-linked-vessel";
        if(!Helm.HasPower)return "helm-unpowered";
        if(!Helm.AutoPilot)return "manual";
        if(Helm.MaintainPos)return "native-hold";
        if(PrototypeRuntime.IsCurrentLevel && PrototypeRuntime.TryContext(Vessel,out var c) && c.Owner is {} owner && owner!=Helm)
            return $"other-helm owner={owner.Item.ID}";
        return "no-active-planner";
    }
    private IEnumerable<string> Why()
    {
        if(Vessel==null){yield return "no-linked-vessel";yield break;}
#if CLIENT
        if(!Authority)
        {
            var frame=PrototypeNetwork.Inspect(Helm);
            yield return $"source=client nav={PrototypeNetwork.State(Helm)} settings={(Options==null?"waiting":"fresh")} helmPower={Helm.HasPower} serverDetails=ea_why {Helm.Item.ID}";
            if(frame.View is {} v)
            {
                yield return $"serverMode={v.Mode} motion={v.Motion} severity={v.Severity} standby={frame.Standby} receivedCommand={XY(frame.Command)}";
                yield return $"clientMotion={TerminalText.State(v.Motion)}";
                if(v.PlanningProgress>=0 || v.PlanningNotice.Length!=0)
                    yield return $"planning={v.PlanningStage} progress={v.PlanningProgress} notice={v.PlanningNotice}";
            }
            else yield return "no-matching-fresh-frame (see ea_sync)";
            yield break;
        }
#endif
        if(PrototypeRuntime.IsCurrentLevel && PrototypeRuntime.TryContext(Vessel,out var vesselContext))
            yield return Handoff(vesselContext.LastHandoff);
        if(Local is not {} c){yield return NoPlan();yield break;}
        yield return $"source=authority order={c.Director.Order} phase={Stage(c)} lastUpdate={Age(c.LastUpdate)} helmPower={Helm.HasPower} emergency={c.EmergencyStopped} powerHold={c.PowerHold} checkingPower={c.CheckingPower} sonar={c.SonarProblem}";
        yield return $"lastReason={c.ObservedReason} directConflict={(!c.Suspended && c.Director.Drives?c.DirectConflict.Reason:ForecastFailure.None)}";
        if(!string.IsNullOrEmpty(c.ControlProblem))yield return "control="+c.ControlProblem;
        if(!c.Suspended && c.Director.Drives)
        {
            yield return $"sourceOfDemand={c.Demand.Source} valid={c.Demand.Available} priority={c.ObservedPriority} lastPlannerMode={c.LastPlannerMode} demand={XY(c.Demand.Value)} sent={XY(c.Output.Sent)}";
            yield return $"waiting={c.IntentionalWait} holdAnchor={c.Route.HoldAnchor.HasValue} descent={c.UncontrolledDescent} localBypass={c.Navigation.Active} geometryComplete={c.ObstaclesCaptured && c.ObstaclesComplete} validationPending={c.MotionCheckPending} carrierLimit={c.Coordination.Limited}";
        }
        else yield return $"nativeHold={Helm.MaintainPos} outputOwned={c.Director.OwnsOutput && !c.Suspended}";
        if(!c.Suspended && c.Detail.Length!=0)yield return "lastDetail="+c.Detail;
    }
    private IEnumerable<string> History()
    {
#if CLIENT
        if(!Authority)
        {
            var trail=PrototypeNetwork.Inspect(Helm).History;
            yield return $"source=received-display nav={PrototypeNetwork.State(Helm)} count={trail?.Count??0} oldest-first";
            if(trail!=null)foreach(var (at,e) in trail.Chronological())
                yield return $"age={Age(at)} mode={e.Mode} motion={e.Motion} objective={e.Objective} continue={e.CanContinue} standby={e.Standby}";
            yield break;
        }
#endif
        if(Vessel==null || !PrototypeRuntime.IsCurrentLevel || !PrototypeRuntime.TryContext(Vessel,out var c))
        {yield return NoPlan();yield break;}
        yield return $"source=authority vessel={Vessel.ID} count={c.History.Count} oldest-first"
            +" "+Handoff(c.LastHandoff)
            ;
        foreach(var (at,e) in c.History.Chronological())
            yield return $"age={Age(at)} helm={e.Helm} order={e.Order} phase={e.Phase} demand={e.Source} priority={e.Priority?.ToString()??"-"} planner={e.Planner?.ToString()??"-"}"
                +$" reason={e.Reason} directConflict={e.DirectConflict}"
                +$" sonar={e.Sonar} powerCheck={e.PowerCheck} powerHold={e.PowerHold} emergency={e.Emergency} waiting={e.Waiting} dockReady={e.DockReady} settled={e.Settled} objective={e.Objective} retries={e.Retry} carrierLimit={e.CarrierLimit} control={Missing(e.Control)}";
    }
    private IEnumerable<string> Route()
    {
#if CLIENT
        if(!Authority)
        {
            if(PrototypeNetwork.Inspect(Helm).View is {} view)
            {
                yield return $"source=display route={view.Mission} motion={view.Motion} stage={view.PlanningStage} progress={view.PlanningProgress} notice={view.PlanningNotice}";
                if(view.Passage is {} leg)
                    yield return $"legMetres={leg.Metres} etaSeconds={leg.Eta} legPercent={leg.Percent} frame={leg.Frame} receipts={leg.Receipts}";
            }
            else yield return "nav="+PrototypeNetwork.State(Helm);
            yield return $"path-on-server=ea_route {Helm.Item.ID}";
            yield break;
        }
#endif
        if(Local is not {} c || Vessel==null){yield return NoPlan();yield break;}
        yield return $"order={c.Director.Order} phase={Stage(c)} fallback={c.Route.GeometryFallback} budgetLimited={c.Route.GeometryBudgetLimited} retries={c.Route.Progress.RouteRetryFailures} recovery={c.Route.Progress.Recovery} stuck={N(c.Route.Progress.Stuck)}";
        var legReading=c.Meter.LastReading;
        yield return $"meterOwner={c.Owner?.Item.ID} legMetres={legReading.Metres} etaSeconds={legReading.Seconds} legPercent={legReading.Percent} motionBudgetLimited={c.MotionBudgetLimited} checkPending={c.MotionCheckPending}";
        if(c.Route.GeometryJob is {} job)yield return $"stage={job.Stage} progress={job.Progress} finished={job.Finished} notice={job.Notice}";
        yield return $"local={c.Navigation.Active} blocked={c.Navigation.Blocked} canAdvance={c.Navigation.CanAdvance} localBudgetLimited={c.Navigation.BudgetLimited} edges={c.Edges.Count} ice={c.Ice.Count} complete={c.ObstaclesCaptured && c.ObstaclesComplete}";
        var native=Helm.SteeringPath;
        var nodes=c.Route.TravelNodes;
        int cursor=nodes!=null?c.Route.Progress.GeometryIndex:native?.CurrentIndex??-1;
        int size=nodes?.Length??native?.Nodes.Count??0;
        yield return $"path={(c.Route.ClearanceGuide!=null?"conditional":nodes!=null?"geometry":native!=null?"native":"none")} nodeIndex={cursor} nodes={size} suspended={c.Suspended}";
        if(cursor<0 || cursor>=size || c.Suspended)yield break;
        var start=Metres(Vessel.WorldPosition);
        var previous=start;
        float length=0;
        for(int i=cursor;i<size;i++)
        {
            var point=nodes!=null?nodes[i]:Metres(native!.Nodes[i].WorldPosition);
            if(i==cursor)yield return "nextDeltaM="+XY(point-start);
            length+=NVector.Distance(previous,point);
            previous=point;
        }
        yield return "remainingOnPathM="+N(length);
    }
    private IEnumerable<string> Mission()
    {
#if CLIENT
        if(!Authority)
        {
            if(PrototypeNetwork.Inspect(Helm).View is not {} v){yield return "nav="+PrototypeNetwork.State(Helm);yield break;}
            yield return $"source=display missions={v.Missions.Length} canContinue={v.CanContinue} departureSec={Timer(v.DepartureSeconds)} motion={v.Motion}";
            foreach(var row in v.Missions)yield return $"id={row.Id} selected={row.Selected} state={row.State}";
            yield break;
        }
#endif
        if(Local is not {} c){yield return NoPlan();yield break;}
        var m=c.Missions;
        yield return $"order={c.Director.Order} phase={Stage(c)} objective={c.ObjectiveId} waitingSelection={m.WaitingForSelection} waitingSignal={m.WaitingForSignal} queued={m.HasQueuedChoice} allConfirmed={m.AllConfirmed}";
        if(m.Current is {} obj)
        {
            yield return $"id={obj.Id} delivery={obj.IsDelivery} unsupported={obj.Unsupported} needsExit={obj.RequiresLeavingVessel} met={obj.ConditionsMet} awaitingConfirmation={obj.AwaitingConfirmation} status={obj.Status}";
#if CLIENT
            if(!string.IsNullOrEmpty(obj.Status))yield return $"localizedStatus={TerminalText.State(obj.Status)}";
#endif
            if(obj.PositionWorld is {} at && Vessel!=null)yield return "originToSignalM="+N(Metres(at-Vessel.WorldPosition).Length());
        }
        yield return $"approachAttempted={c.MissionApproachAttempted} keepDistance={c.MissionKeepDistance} blocked={c.MissionApproachUnavailable} icePending={c.MissionIce!=null} settled={c.MissionSettled} crewBerth={m.CrewBerth.HasValue} docked={c.Docking.MissionSecured} departureSec={Timer(m.Departure.Counting?m.Departure.Remaining:-1)}";
        if(c.MissionApproachDetail.Length!=0)yield return "approach="+c.MissionApproachDetail;
    }
    private IEnumerable<string> Performance()
    {
        if(!Authority){yield return $"planner=server (ea_perf {Helm.Item.ID})";yield break;}
        if(Local is not {} c){yield return NoPlan();yield break;}
        yield return $"completedSurveys={c.Costs.Count} window=100 vessel={Vessel?.ID} unit=ms excludesRepeatedCommands=True";
        if(c.Costs.Count==0)yield break;
        string Read(string stage,Func<SurveyCost,double> select)
        {
            var (last,mean,peak)=c.Costs.Read(select);
            return $"{stage} last={N(last)} mean={N(mean)} peak={N(peak)}";
        }
        yield return Read("total",x=>x.Total);
        yield return Read("propulsion",x=>x.Propulsion);
        yield return Read("worldAndProfile",x=>x.World);
        yield return Read("planning",x=>x.Plan);
        yield return Read("motionAndOutput",x=>x.Output);
        yield return Read("geometryBetweenSurveys",x=>x.Geometry);
    }
}
