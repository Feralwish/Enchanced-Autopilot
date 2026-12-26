using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;
namespace EnhancedAutopilot.Prototype;
internal static partial class TerminalPresentation
{
    private static readonly MissionNavigation ReadOnlyCatalogue=new();
    internal static bool AtAnchor(Submarine? vessel,NVector point)=>vessel!=null &&
        NVector.DistanceSquared(GameVector.Num(ConvertUnits.ToSimUnits(vessel.WorldPosition)),point)<9 &&
        vessel.Velocity.LengthSquared()<.04f;
    private const string DescentWarning="ОПАСНОЕ ПОГРУЖЕНИЕ. СТАБИЛИЗАЦИЯ";
    internal static ConsoleSnapshot GetConsole(Steering terminal)
    {
        if (!AutopilotScope.Allows(terminal)) return new("", "", "", "", "", false, Array.Empty<ConsoleMission>());
        if(!PrototypeRuntime.IsAuthority)return PrototypeNetwork.ReadConsole(terminal);
        PrototypeRuntime.EnsureContext();
        bool mission=PrototypeRuntime.MissionSelected(terminal);
        bool standby=PrototypeRuntime.Standby(terminal);
        var vessel=terminal.ControlledSub;
        Context? c=null;
        if(vessel!=null)c=PrototypeRuntime.ContextFor(vessel);
        if(vessel==null && PrototypeRuntime.Selected(terminal))
        {
            var lost=PrototypeRuntime.ActiveContexts.FirstOrDefault(x=>x.Owner==terminal && x.Return!=null)?.Return;
            if(lost!=null)return new ConsoleSnapshot(CarrierNavigation.ReturnModeText,lost.Carrier.Info.Name,"ПОТЕРЯНА СВЯЗЬ С НОСИТЕЛЕМ",
                "НЕ ЗАДАН","",false,Array.Empty<ConsoleMission>()){Severity=1};
        }
        bool selected=PrototypeRuntime.Selected(terminal) && !standby;
        bool reconnect=c!=null && PrototypeRuntime.CanRearmDescent(c,terminal);
        bool descent=selected && c?.Owner==terminal && (c.Descent.Warning || c.Descent.Confirmed);
        bool paused=descent && c!.Descent.Confirmed;
        // ReadForConsole normally updates the queue. While stabilizing, keep the
        // original destination and browse live rows without selecting a successor.
        var progress = MissionOperations.ReadProgress(terminal, c, mission && !standby && !descent);
        var active = progress.Active;
        var savedMission=descent && mission ? c!.Missions : null;
        var objective = savedMission?.Current ?? progress.Objective;
        bool choosing=(savedMission ?? active)?.WaitingForSelection==true;
        var home=c?.Owner==terminal && PrototypeRuntime.Selected(terminal) && !mission ? c.Return : null;
        string mode=home!=null?CarrierNavigation.ReturnModeText:mission?"СЛЕДОВАНИЕ К РАЙОНУ ВЫПОЛНЕНИЯ ЗАДАНИЯ":
            PrototypeRuntime.Selected(terminal)?"БЕЗОСТАНОВОЧНЫЙ ПЕРЕХОД":
            terminal.AutoPilot && terminal.MaintainPos?"Удержание позиции":"Ручное управление";
        bool disabled = progress.Disabled;
        bool ready = progress.CanContinue;
        bool automatic = progress.Automatic;
        var catalogue=active?.Rows ?? (c?.Missions ?? ReadOnlyCatalogue).BrowseRows(selected && !mission && home==null);
        var rows=catalogue.Select(r=>new ConsoleMission(r.Id,r.Name,r.DisplayState(ready,automatic),r.Selected)).ToArray();
        string controlProblem=selected&&terminal.ControlledSub==null?
            "НЕ ОПРЕДЕЛЕНА УПРАВЛЯЕМАЯ ПОДЛОДКА":c?.ControlProblem ?? "";
        bool trial=HelmControl.RunningControlTrial(terminal);
        bool resume=false;
        // Use the normal control status priority, below a dead/locked helm and
        // actual propulsion faults, above planning, docking and mission messages.
        if(descent && c!=null && (controlProblem.Length==0 ||
            c.UncontrolledDescent && controlProblem==ControlReadiness.InsufficientDepth))
        {
            bool grounded=false;
            resume=paused && !trial && !disabled && terminal.HasPower && !c.EmergencyStopped &&
                EmergencyController.CanResume(terminal,c,out grounded);
            controlProblem=!paused?DescentWarning:resume?ConsoleSnapshot.RecoveredMotion:
                grounded?"ЛОДКА НА ГРУНТЕ":c.UncontrolledDescent?"НЕУПРАВЛЯЕМОЕ ПОГРУЖЕНИЕ":"СТАБИЛИЗАЦИЯ";
        }
        else if(selected && controlProblem.Length==0 && c is {UncontrolledDescent:true} && c.Owner==terminal)
            controlProblem=ControlReadiness.InsufficientDepth;
        if(HelmControl.ControlAnalysisAvailable && c is {Output.Calibration:null} && ControlReadiness.IsUnsupportedScheme(controlProblem))
            controlProblem=ControlReadiness.CalibrationRequired;
        var motion=MotionStatus.Resolve(new(
            Choosing:choosing, Mission:objective!=null && !objective.IsDelivery,
            MissionMotion:c?.MissionMotion ?? "Подготовка маршрута",
            // The outer approach ring is a hand-off to port alignment. It is
            // never a completed return, even on the first frame at the ring.
            Docked:c?.Docking.Alignment?.Attached==true, DockApproach:c?.Docking.Alignment!=null || home!=null && c?.Route.HoldAnchor!=null,
            DockBlocked:c?.Docking.Alignment?.TransitBlocked==true, DockTransit:c?.Docking.Alignment?.Transiting==true,
            DockReady:c?.Docking.DockReady==true, Holding:c?.Route.HoldAnchor is {} stop && AtAnchor(vessel,stop),
            Selected:selected, OwnsNavigation:c?.Owner==terminal,
            Battle:c?.Combat.Diverted==true,
            Bypass:c?.Navigation.Active==true, NativeHold:terminal.AutoPilot && terminal.MaintainPos,
            OperatorWaiting:ready,
            SilentBattle:c?.Profiles.State.SilentBattle==true,
            SilentMotion:c?.Profiles.RouteMotion ?? "", IceMotion:c?.IceMotion ?? "",
            Powered:terminal.HasPower, Emergency:c?.EmergencyStopped==true, Disabled:disabled,
            ControlProblem:controlProblem,
            SonarMotion:c==null?"":SonarNavigationGate.Text(c.SonarProblem),
            PassageStalled:c is {Route.PassageStalled:true,IceFireToken:0,PowerHold:false,CheckingPower:false,
                MissionSettled:false,Missions.CrewBerth:null} && !trial,
            Planning:c?.Route.GeometryJob is {Finished:false} || c?.MotionCheckPending==true,
            Braking:c?.LastPlannerMode is PlannerMode.Brake or PlannerMode.Unavailable));
        var extension=selected && !trial && !disabled && !mission && !descent && c?.Owner==terminal
            ?Api.V1.TaskFor(c):null;
        if(extension is {Behavior:"hold"} && motion.Kind==MotionKind.Route)motion=new(MotionKind.NativeHold);
        string movement=trial?"ПРОВЕРКА ОТКЛИКА":
            motion.Kind==MotionKind.ControlProblem && motion.Detail is
                (ControlReadiness.EnginePower or ControlReadiness.BallastPower or ControlReadiness.EngineAndBallastPower)
                ? $"ТРЕБУЕТСЯ ВВОД ОПЕРАТОРА ({motion.Detail})"
                :motion.ToProtocolText();
        if(motion.Kind==MotionKind.DockReady && c?.Docking.Remaining is >0 and var remaining)
            movement=$"УДЕРЖАНИЕ (СТЫКОВКА ЧЕРЕЗ {remaining} СЕКУНД)";
        bool waiting=home is {Problem.Length:>0} && selected && !descent && terminal.HasPower && !disabled &&
            c is {EmergencyStopped:false,ControlProblem:"",SonarProblem:SonarNavigationProblem.None} && !trial;
        if(home!=null && motion.Kind==MotionKind.DockTransit)movement="ОБХОД КОРПУСА НОСИТЕЛЯ";
        if(waiting && controlProblem.Length==0)movement=home!.Problem;
        bool leaveSite=selected && !descent && c?.Owner==terminal && c?.Docking.MissionAttachment?.Own.Docked==true &&
            terminal.HasPower && !disabled && !ready && !choosing && (!mission || !c.AtSelectedSite);
        if(leaveSite)movement="СНАЧАЛА ОТСТЫКУЙТЕСЬ";
        if(reconnect && terminal.HasPower && !disabled && !trial)
            movement="АВАРИЙНОЕ УДЕРЖАНИЕ. ВЫБЕРИТЕ МАРШРУТ ДЛЯ СТАБИЛИЗАЦИИ";
        if(!progress.ExitOnly && progress.Departure.Count>0 && motion.Kind is MotionKind.OperatorWaiting or MotionKind.Mission or MotionKind.Destination)
            movement=$"ОЖИДАНИЕ ВОЗВРАЩЕНИЯ ЭКИПАЖА ({progress.Departure.Count})";
        string goal=!selected?"—":home!=null?home.Carrier.Info.Name:choosing?"ЗАДАНИЕ НЕ ВЫБРАНО":objective?.Name ?? MissionOperations.EndLocationName;
        string route=paused || reconnect?"ПРИОСТАНОВЛЕН (АВАРИЙНОЕ УДЕРЖАНИЕ)":ReadRouteStatus(terminal,c,objective,selected,choosing);
        if(extension is {} task)
        {
            mode=task.Behavior=="hold"?ConsoleSnapshot.ExtensionHold:ConsoleSnapshot.ExtensionWaypoint;
            goal=task.Plugin+"/"+task.Name;
        }
        bool canContinue=descent ? resume : ready;
        var snapshot=new ConsoleSnapshot(mode,goal,movement,route,"",canContinue,rows,
            selected && !descent && terminal.HasPower && !disabled?c?.IceFireToken ?? 0:0,
            automatic && active?.Departure.Counting==true?Math.Clamp(active.Departure.Remaining,0,99):-1);
        if(selected && terminal.HasPower && !disabled && controlProblem.Length==0 && c is {EmergencyStopped:false,SonarProblem:SonarNavigationProblem.None} && c.Route.GeometryJob is {} calculation)
            snapshot=snapshot with{PlanningProgress=calculation.Finished?-1:calculation.Progress,
                PlanningStage=calculation.Stage,PlanningNotice=calculation.Success || calculation.ClearanceGuide!=null?calculation.Notice:
                    calculation.Finished?"RouteFallback":c.Threats.Any(t=>t.Aggressive && t.Radius>=20)?"RouteLargeContact":calculation.Notice};
        byte severity=motion.Kind switch
        {
            MotionKind.NoPower or MotionKind.Emergency or MotionKind.Disabled or MotionKind.DockBlocked =>2,
            MotionKind.ControlProblem when motion.Detail is DescentWarning or ConsoleSnapshot.RecoveredMotion=>1,
            MotionKind.ControlProblem when motion.Detail is "ТРЕБУЕТСЯ ПОВТОРНЫЙ АНАЛИЗ" or ControlReadiness.CalibrationRequired or
                ControlReadiness.CalibrationRetry or ControlReadiness.CalibrationSettling or
                ControlReadiness.ClearWaterRequired or ControlReadiness.UndockingRequired=>1,
            MotionKind.ControlProblem when motion.Detail is not (ControlReadiness.CheckingPower or ControlReadiness.WaitingForPowerCheck)=>2,
            MotionKind.Sonar when c?.SonarProblem!=SonarNavigationProblem.Passive=>2,
            MotionKind.Sonar or MotionKind.SelectMission or MotionKind.OperatorWaiting or MotionKind.PassageStalled=>1,
            MotionKind.Mission when motion.Detail==NavigationStatus.WreckHold=>1,
            MotionKind.DockReady when DockingController.EffectiveMode(c)==DockingMode.Manual=>1,
            _=>0
        };
        if(waiting || leaveSite || reconnect || !progress.ExitOnly && progress.Departure.Count>0)severity=Math.Max(severity,(byte)1);
        if(snapshot.IceToken>0 || snapshot.CanContinue && snapshot.DepartureSeconds<0)severity=Math.Max(severity,(byte)1);
        if(c?.Owner==null || c.Owner==terminal)VoyageJournal.Observe(terminal,snapshot,motion,c?.Output.Calibration!=null);
        if(c!=null && vessel!=null && Level.Loaded!=null)
        {
            c.Missions.ObserveIdle(vessel);
            var block=trial ? PassageBlock.Trial : reconnect ? PassageBlock.Reconnect :
                c.Descent.Confirmed || c.Descent.Warning ? PassageBlock.Stabilizing :
                c.EmergencyStopped ? PassageBlock.Grounded :
                progress.Departure.Count>0 ? PassageBlock.Crew : PassageBlock.None;
            snapshot=snapshot with {Passage=c.Meter.Read(terminal,vessel,c,mission && selected,selected)
                with {Block=block,Departure=progress.Departure,ExitOnly=progress.ExitOnly,
                    AbsentIds=progress.Departure.Count>0?c.Missions.AbsentIds:[]}};
        }
        return WithOperatorAlert(terminal,c,snapshot with{Severity=severity},allowDockCall:!descent);
    }

    private static string ReadRouteStatus(Steering terminal,Context? c,MissionObjective? objective,bool selected,bool choosing)
    {
        var vessel=terminal.ControlledSub;
        bool docked=(c?.Return?.Carrier ?? Level.Loaded?.EndOutpost) is {} destination && terminal.DockingSources.Any(port=>
            port.Docked && port.Item.Submarine==vessel && port.DockingTarget?.Item.Submarine==destination);
        if(c==null || !selected)return RouteStatus.Resolve(new(Selected:selected,DestinationKnown:!choosing,DockedAtDestination:docked));
        bool ownsNavigation=c.Owner==terminal;
        var extension=ownsNavigation?Api.V1.TaskFor(c):null;
        if(extension is {Behavior:"hold"})return "УДЕРЖАНИЕ ПОЗИЦИИ";
        bool mission=PrototypeRuntime.MissionSelected(terminal)&&objective is {IsDelivery:false};
        bool At(NVector point)=>AtAnchor(vessel,point);
        bool refining=mission && c.Missions.CrewBerth==null && !c.MissionKeepDistance &&
            Mod.Settings.Options.Approach==TargetApproach.Minimum && c.MissionApproachAttempted &&
            objective is {IsCombat:false,Unsupported:false,AwaitingConfirmation:false} &&
            (!c.ApproachSearch.Applied || c.ApproachSearch.NeedsRefinement);
        bool searching=refining && !c.ApproachSearch.Applied && c.ApproachSearch.FoundAt<=0;
        bool missionEnd=mission && !refining && objective is {IsCombat:false} && c.MissionAnchor is {} anchor &&
            (c.Missions.CrewBerth is {} berth ? berth==anchor && At(berth) :
                c.MissionNodes is {Length:>0} nodes && NVector.DistanceSquared(anchor,nodes[^1])<4 && At(nodes[^1]));
        bool directEnd=!mission && c.Return==null && c.Route.HoldAnchor is {} hold && c.Docking.Alignment==null &&
            (c.Docking.AlignmentAttempted || extension is {Behavior:"waypoint"}) && At(hold);
        bool pathKnown=c.Route.TravelNodes!=null || (mission?c.MissionNodes!=null:terminal.SteeringPath!=null);
        bool pathUsable=c.Route.TravelNodes is {Length:>0} || (mission?c.MissionNodes is {Length:>0}:terminal.SteeringPath is {Unreachable:false} path && path.Nodes.Count>0);
        bool pendingRepath=!mission && c.Return?.WaitingAt==null && selected && c.Route.HoldAnchor==null && c.LastUpdate>=0 && c.Route.UntilPath<=0;
        if(mission && !missionEnd && c.MissionKeepDistance && c.MissionNodes is null or {Length:0})pendingRepath=true;
        if(mission && objective is {IsCombat:true,PositionWorld:{} target} && c.MissionPathGoal is {} previous)
            pendingRepath=XVector.DistanceSquared(target,previous)>1000000 && Timing.TotalTime-c.LastMissionPath>=3;
        bool initial=c.Route.GeometryJob is {Finished:false} || searching || selected && terminal.HasPower && Level.Loaded!=null && !pathKnown && c.LastUpdate<0;
        var restriction=ownsNavigation && mission && c.Wreck.Host==null && objective is
            {IsCombat:false,ConditionsMet:false,AwaitingConfirmation:false} && c.ObjectiveId==objective.Id
            ?c.ApproachSearch.IceRestriction:StandbyGeometry.BlockedLeg.None;
        return RouteStatus.Resolve(new(
            ConditionalIce:ownsNavigation && c.Route.ClearanceGuide!=null,
            IceOnApproach:(restriction&StandbyGeometry.BlockedLeg.Hull)!=0,
            IceOnSwim:(restriction&(StandbyGeometry.BlockedLeg.Swim|StandbyGeometry.BlockedLeg.Mouth))!=0,
            Selected:selected,DestinationKnown:!choosing,DockedAtDestination:docked,
            EndpointReached:ownsNavigation && (c.Docking.DockReady||missionEnd||directEnd||mission && c.Docking.MissionSecured && c.AtSelectedSite),
            DockApproach:ownsNavigation && (c.Docking.Alignment!=null || c.Return!=null && c.Route.HoldAnchor!=null),DockTransit:ownsNavigation && c.Docking.Alignment?.Transiting==true,
            DockBlocked:ownsNavigation && c.Docking.Alignment?.TransitBlocked==true,
            InitialCalculation:initial,Recalculation:pendingRepath,
            BypassSearch:searching&&c.ApproachSearch.HadFailure,
            PathKnown:pathKnown,PathUsable:pathUsable,SearchBudgetLimited:c.Route.GeometryBudgetLimited&&!pathUsable));
    }

    internal static XVector? TacticalDestination(Steering helm, out bool atLevelEnd)
    {
        atLevelEnd = false;
        if (!PrototypeRuntime.Selected(helm) || helm.ControlledSub is not {} vessel) return null;
        // GetConsole has already updated the mission catalogue on the server.
        // Never use a local steering waypoint as a substitute for the selected objective.
        PrototypeRuntime.TryContext(vessel, out var context);
        if(context?.Owner==helm && Api.V1.TaskFor(context) is {} task)return task.Destination;
        if (PrototypeRuntime.ReturnSelected(helm))
        {
            // Keep the moving objective paired with its name, even if a link is replaced.
            var carrier=AutopilotScope.Carrier(helm);
            return carrier!=null && ReferenceEquals(carrier,context?.Return?.Carrier) ? carrier.WorldPosition : null;
        }
        if (PrototypeRuntime.MissionSelected(helm))
        {
            if (context == null || context.Missions.WaitingForSelection) return null;
            if (context.Missions.Current is {IsDelivery:false} objective) return objective.PositionWorld;
        }
        atLevelEnd = true;
        return context?.Docking.Alignment is {Target.Item.Removed:false} alignment ? alignment.Target.Item.WorldPosition : null;
    }
}
