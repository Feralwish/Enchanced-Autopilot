using Barotrauma;
using Barotrauma.Items.Components;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal sealed partial class DiagnosticReadout
{
    private IEnumerable<string> SonarState()
    {
        if(Helm.Item.GetComponent<Sonar>() is not {} sonar){yield return "missing";yield break;}
        string gate=Authority?(Mod.Settings.RequireSonar && Options?.Profile!=FlightProfile.Silent).ToString():"server";
        yield return $"tactical={TacticalBridge.IsTactical(Helm)} powered={sonar.HasPower} nativeMode={sonar.CurrentMode} active={sonar.IsActive} transducers={sonar.UseTransducers} required={gate} observed={SonarNavigationCapture.Problem(Helm)} lastGate={Local?.SonarProblem.ToString()??"unknown"}";
        if(!sonar.UseTransducers)yield break;
        int count=0;
        foreach(var entry in sonar.connectedTransducers)
        {
            if(entry?.Transducer is not {} unit || unit.Item.Removed)continue;
            count++;
            yield return $"receiver={unit.Item.ID} ownVessel={unit.Item.Submarine==Vessel} powered={unit.HasPower} active={unit.IsActive} condition={N(unit.Item.Condition)} live={entry.DisconnectTimer>0}";
        }
        yield return $"receivers={count}";
    }

    private static string Supply(Powered p)=>$"id={p.Item.ID} condition={N(p.Item.Condition)} voltage={N(p.Voltage)} min={N(p.MinVoltage)} draw={N(p.CurrPowerConsumption)} rated={N(p.PowerConsumption)}";
    private IEnumerable<string> Power()
    {
        if(selected!=null)
        {
            Powered supply=Helm is TacticalHelm && Helm.sonar is {} sonar?sonar:Helm;
            yield return $"helm {Supply(supply)} powered={Helm.HasPower} source={(Authority?"authority":"client-observation")}";
        }
        if(selected!=null && Local is {} c)
        {
            yield return $"checking={c.CheckingPower} powerHold={c.PowerHold} restored={c.PowerReadings.Restored} control={Missing(c.ControlProblem)}";
            if(c.LastPhysics is {} snap)yield return $"modelAvailable={snap.Model.CanPredict} hullVolume={N(snap.Model.TotalHullVolume)} water={N(snap.State.WaterVolume)} fixedWater={N(snap.Model.FixedWaterVolume)} ballastVolume={N(snap.Model.BallastVolume)} neutral={N(snap.Model.NeutralBallastLevel)}";
        }
        if(Vessel==null){yield return "no-linked-vessel";yield break;}
        var connected=new HashSet<Item>();
        if(selected!=null && Authority && PrototypeRuntime.IsCurrentLevel)
            foreach(string output in new[]{"velocity_x_out","velocity_y_out"})
                if(ControlWiring.Inspect(Helm,output) is {} route)
                    foreach(var pin in route.Candidates)
                        if(!pin.Item.Removed && AutopilotScope.SameFleet(Vessel,pin.Item.Submarine))connected.Add(pin.Item);
        int count=0;
        // An idle engine on demand-fed power can legitimately read zero voltage.
        // List readings, not an inferred outage. Inventory alone proves no wiring.
        foreach(var item in Item.ItemList.Where(i=>!i.Removed && (i.Submarine==Vessel || connected.Contains(i)) &&
            (i.GetComponent<Engine>()!=null || i.GetComponent<Pump>()!=null))
            .OrderByDescending(i=>connected.Contains(i)).ThenByDescending(i=>i.GetComponent<Engine>()!=null))
        {
            string link=connected.Contains(item)?"candidate":"inventory";
            if(item.GetComponent<Engine>() is {} engine)
            {
                count++;
                string mount="";
                if(engine.turret!=null)
                {
                    var direction=DriveDirection.World(engine);
                    mount=$" steerable=1 dirXY={N(direction.X)},{N(direction.Y)}";
                }
                string target=engine.lastReceivedTargetForce is float value?N(value):"missing";
                yield return $"engine {Supply(engine)} link={link} force={N(engine.Force)}{mount} target={target} max={N(engine.MaxForce)} reverse={engine.AllowBackwardsThrust} active={engine.IsActive}";
            }
            if(item.GetComponent<Pump>() is {} pump)
            {
                count++;
                yield return $"pump {Supply(pump)} link={link} on={pump.IsOn} disabled={pump.Disabled} flow={N(pump.CurrFlow)} target={(pump.TargetLevel is {} level?N(level):"none")} setting={N(pump.FlowPercentage)} max={N(pump.MaxFlow)} water={N(item.CurrentHull?.WaterVolume??float.NaN)} volume={N(item.CurrentHull?.Volume??float.NaN)}";
            }
        }
        yield return $"devices={count} inventory=unverified-wiring";
    }

    private IEnumerable<string> Control()
    {
        ControlAnalysisReport? analysis=Authority?HelmControl.InspectStudy(Helm):null;
#if CLIENT
        if(!Authority)analysis=ControlAnalysisNetwork.Inspect(Helm);
#endif
        // Put the verdict before the potentially long inventory of pins.
        if(analysis is {} a)
        {
            yield return $"study={a.State} step={a.Step} drive={a.Drive} ballast={a.Ballast} reason={Missing(a.Reason)} detail={Missing(a.Detail)} id={a.StudyId} diagnostic={a.Diagnostic}";
            if(Authority)
                foreach(string evidence in HelmControl.InspectEvidence(Helm))yield return evidence;
            if(!string.IsNullOrEmpty(a.WiringIssues))yield return "issues="+a.WiringIssues;
        }
        else yield return "study=not-cached";
        if(Authority)
        {
            if(Local is {} c)
                yield return $"lastUpdate={Age(c.LastUpdate)} calibrationLoaded={c.Output.Calibration!=null} paused={c.Output.CalibrationPaused} diagnostic={Missing(c.ControlProblem)}";
            if(PrototypeRuntime.IsCurrentLevel)
            {
                foreach(string output in new[]{"velocity_x_out","velocity_y_out"})
                {
                    if(ControlWiring.Inspect(Helm,output) is not {} route)
                    {yield return $"{output} no-cached-survey";continue;}
                    yield return $"{output} age={Age(route.At)} candidates={route.Candidates.Length} live={route.Live.Length} blocked={route.Blocked.Length} status={Missing(route.Status)}";
                    foreach(var pin in route.Candidates.Concat(route.Blocked).Distinct())
                        if(!pin.Item.Removed && AutopilotScope.SameFleet(Vessel,pin.Item.Submarine))
                            yield return $"{output} device={pin.Item.ID} pin={pin.Name} live={route.Live.Contains(pin)} blocked={route.Blocked.Contains(pin)}";
                }
            }
        }
#if CLIENT
        else
        {
            yield return $"wiring-on-server=ea_control {Helm.Item.ID}";
        }
#endif
    }

    private IEnumerable<string> Dock()
    {
        var c=Local;
        var pair=c?.Docking.MissionAttachment??c?.Docking.MissionDock?.Pair??c?.Docking.Alignment??c?.Return?.Pair;
        var sources=DockingAccess.InspectSources(Helm);
        bool missionBlocks=GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)==true;
        yield return $"source={(Authority?"authority":"client-observation")} cachedSources={sources?.Count.ToString()??"unknown"} missionBlock={missionBlocks} mode={Options?.Docking.ToString()??"unknown"}";
        if(c!=null)
        {
            yield return $"attempted={c.Docking.AlignmentAttempted} ready={c.Docking.DockReady} remainingSec={Timer(c.Docking.Remaining)} missionRejection={Missing(c.Docking.MissionDock?.Rejection)}";
            if(pair!=null && !pair.Own.Item.Removed && !pair.Target.Item.Removed)
            {
                yield return $"alignment={pair.Own.Item.ID}/{pair.Target.Item.ID} transit={pair.Transiting} blocked={pair.TransitBlocked} waitingClearance={pair.HoldForClearance} closing={pair.Closing} committed={pair.Committed}";
                yield return Pair(pair.Own,pair.Target);
            }
            else yield return "alignment=none";
        }
        else if(!Authority)yield return $"alignment-on-server=ea_dock {Helm.Item.ID}";
        if(Vessel==null)yield break;
        int count=0;
        foreach(var port in DockingPort.List)
        {
            if(port.Item.Removed || port.Item.Submarine!=Vessel)continue;
            count++;
            yield return $"port={port.Item.ID} cachedSource={sources?.Contains(port).ToString()??"unknown"} horizontal={port.IsHorizontal} free={DockingAccess.Free(port)} docked={port.Docked} locked={port.IsLocked} cooldownSec={N(Math.Max(0,port.dockingCooldown))} connectedTo={port.DockingTarget?.Item.ID.ToString()??"none"}";
            if(DockingAccess.Free(port) && port.FindAdjacentPort() is {} target && !target.Item.Removed &&
                (pair?.Own!=port || pair.Target!=target))yield return Pair(port,target);
        }
        yield return $"ports={count}";
    }
    private static string Pair(DockingPort own,DockingPort target)
    {
        var diff=Metres(target.Item.WorldPosition-own.Item.WorldPosition);
        var tolerance=Metres(XVector.Min(own.DistanceTolerance,target.DistanceTolerance));
        return $"ports={own.Item.ID}/{target.Item.ID} deltaM={XY(diff)} toleranceM={XY(tolerance)} withinX={Math.Abs(diff.X)<=tolerance.X} withinY={Math.Abs(diff.Y)<=tolerance.Y} adjacent={own.FindAdjacentPort()==target} compatible={DockingAccess.Compatible(own,target)} cooldownClear={DockingAccess.AcceptsCommand(own)}";
    }

    private IEnumerable<string> Drone()
    {
        if(Vessel==null){yield return "no-linked-vessel";yield break;}
        var carrier=AutopilotScope.Carrier(Helm);
        yield return $"controlled={Vessel.ID} remote={Vessel!=Helm.Item.Submarine} carrier={carrier?.ID.ToString()??"none"}";
        if(carrier!=null)
            yield return $"attached={Vessel.DockedTo.Contains(carrier)} separationM={N(Metres(carrier.WorldPosition-Vessel.WorldPosition).Length())} relativeVelocityMps={XY(Vessel.Velocity-carrier.Velocity)}";
        if(!Authority){yield return $"coordination-on-server=ea_drone {Helm.Item.ID}";yield break;}
        if(Local is not {} c){yield return NoPlan();yield break;}
        if(c.Return is {} home)
            yield return $"returnTo={home.Carrier.ID} port={home.Pair?.Target.Item.ID.ToString()??"none"} near={home.Near} requestFresh={home.Request.Fresh(Timing.TotalTime)} waiting={home.WaitingAt.HasValue} problem={Missing(home.Problem)}";
        else yield return "returnOrder=none";
        int waiting=PrototypeRuntime.ActiveContexts.Count(other=>other.Return is {} r && r.Carrier==Vessel && r.Request.Fresh(Timing.TotalTime));
        yield return $"inboundRequests={waiting} activeCraft={c.Coordination.ActiveId} speedLimited={c.Coordination.Limited} targetMps={N(c.Coordination.TargetSpeed)}";
    }
}
