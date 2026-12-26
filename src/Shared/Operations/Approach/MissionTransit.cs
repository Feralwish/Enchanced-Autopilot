using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;
internal static partial class ApproachController
{
    internal static bool Navigate(Steering terminal,Context c,Submarine vessel,PhysicsSnapshot snapshot,
        MissionObjective objective,XVector target,float elapsed)
    {
        var destination=GameVector.Num(ConvertUnits.ToSimUnits(target));
        if(objective.IsCombat)WeaponCapture.Capture(vessel,c.Connected,c.Weapons);
        float radius=objective.IsCombat?MissionApproach.CombatStandOff(c.Weapons,c.Hull):WorkSiteSeparation(c,objective.Unsupported);
        bool hazardous=ApplyWreckStandoff(c,vessel,objective,destination,ref radius);
        if(hazardous)radius=WreckClearance.StopRadius(radius);
        // A route may have been reset while the crew berth was latched. Finish
        // the escape before a fresh global survey can delay the next command.
        if(hazardous && c.Wreck.DriftX.HasValue &&
            TryHoldOffWreck(terminal,c,snapshot,objective,destination,
                WorldSurvey.CollectObstacles(c,vessel,snapshot.State,snapshot.Model)))return true;
        bool minimum=!hazardous && !objective.IsCombat && !objective.Unsupported && !c.MissionKeepDistance &&
            Mod.Settings.Options.Approach==TargetApproach.Minimum;
        if(c.Route.RefreshClearance() || RoutePlanner.TryDetour(c,snapshot,destination))c.MissionNodes=null;
        if(c.MissionNodes is {Length:0} && !c.MissionApproachAttempted && RouteMonitor.RouteRetryDue(c.Route.Progress))
        {
            c.Route.ResetGeometry();c.MissionNodes=null;StationController.SetAnchor(c,null);c.MissionPathGoal=null;
            c.MissionApproachAttempted=c.MissionApproachUnavailable=false;c.ApproachSearch.Reset();
            terminal.steeringPath=null;
        }
        bool changed=c.MissionPathGoal==null || XVector.DistanceSquared(target,c.MissionPathGoal.Value)>1000000;
        if(c.MissionNodes==null || changed && Timing.TotalTime-c.LastMissionPath>=3)
        {
            if(changed && c.MissionNodes!=null)
            {
                EndMissionIce(c);c.ApproachSearch.Reset();c.MissionApproachAttempted=c.MissionApproachUnavailable=false;
                c.Standby.Reset();c.MissionKeepDistance=false;
                c.Route.ResetGeometry();c.MissionNodes=null;StationController.SetAnchor(c,null);
            }
            // The initial route reaches the operating area. Only the local
            // survey below can choose a close stopping point.
            if(c.Route.GeometryPath==null && !objective.IsCombat && NVector.Distance(snapshot.State.Position,destination)<=radius &&
                WorldSurvey.CollectObstacles(c,vessel,snapshot.State,snapshot.Model) &&
                WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,snapshot.State.Position) &&
                WorldSurvey.ClearSweep(c,snapshot.State.Position,snapshot.State.Position))
                c.Route.ReplaceLeg([snapshot.State.Position]);
            // Finish an in-flight survey for a moving signal. Otherwise a
            // target moving 10 m between steps can restart the job forever.
            var surveyGoal=objective.IsCombat ? c.Route.PendingGoal ?? destination : destination;
            if(RoutePlanner.PrepareGeometryRoute(terminal,c,snapshot,surveyGoal,radius,objective))return true;
            c.LastMissionPath=Timing.TotalTime;
            c.MissionPathGoal=objective.IsCombat && c.Route.TravelNodes!=null ? ConvertUnits.ToDisplayUnits(GameVector.Xna(surveyGoal)) : target;
            if(c.Route.TravelNodes is {} leg)c.MissionNodes=leg;
            else
            {
                terminal.pathFinder ??=new PathFinder(WayPoint.WayPointList,isCharacter:false){GetNodePenalty=terminal.GetNodePenalty};
                terminal.steeringPath=terminal.pathFinder.FindPath(ConvertUnits.ToSimUnits(vessel.WorldPosition),ConvertUnits.ToSimUnits(target),null,"Mission signal fallback: "+objective.Name);
                var path=terminal.SteeringPath;
                c.MissionNodes=path is {Unreachable:false} && path.Nodes.Count>0
                    ? ArrivalRoute.StopBefore(path.Nodes.Select(n=>GameVector.Num(ConvertUnits.ToSimUnits(n.WorldPosition))).ToArray(),snapshot.State.Position,destination,radius)
                    : Array.Empty<NVector>();
            }
            if(hazardous && c.MissionNodes.Length>0)
            {
                EnvironmentCapture.ReadCurrents(snapshot,vessel,c.Connected,c.ForecastCurrents,c.MissionNodes[^1]);
                c.MissionNodes=RouteFlow.StandOff(snapshot,c.MissionNodes,destination,radius,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.ForecastCurrents));
            }
        }
        if(!hazardous && DockingController.TryMissionDock(terminal,c,snapshot,objective,destination,radius,elapsed))return true;
        bool complete=WorldSurvey.CollectObstacles(c,vessel,snapshot.State,snapshot.Model);
        if(hazardous && TryHoldOffWreck(terminal,c,snapshot,objective,destination,complete))return true;
        if(c.ApproachSearch.ReviewingShore)
        {
            var shore=c.ApproachSearch;
            if(!c.MissionKeepDistance || Mod.Settings.Options.Approach!=TargetApproach.Minimum ||
                hazardous || c.Missions.CrewOutside(vessel)>0)shore.Reset();
            else if(complete && NVector.DistanceSquared(snapshot.State.Position,shore.Anchor)<1600)
            {
                StationController.ReviewStandby(c,vessel,objective,snapshot);
                if(shore.Applied)
                {
                    c.MissionKeepDistance=false;c.MissionApproachAttempted=true;
                    c.MissionApproachDetail=shore.Detail;minimum=true;
                }
            }
        }
        bool searching=c.ApproachSearch.ReviewingShore;
        bool nativeDeposit=c.Route.GeometryFallback && c.Route.ClearanceGuide==null && c.Missions.SelectedMission is MineralMission;
        if(minimum && (!c.Combat.Diverted || c.MissionNodes.Length==0) && (c.MissionApproachAttempted ||
            ApproachPlacement.BeginLocalSearch(NVector.Distance(snapshot.State.Position,destination),radius,
                nativeDeposit?60:RouteLookahead.SurveyLead(snapshot,destination))))
        {
            c.MissionApproachAttempted=true;
            var search=c.ApproachSearch;
            search.Snapshot=snapshot;
            if(!complete)
            {
                string geometryReason=c.Detail;
                // A missing geometry frame may interrupt a confirmed approach mid-leg.
                // Only arrival or an explicit mission hold may latch the standing position.
                MotionController.KeepPosition(terminal,c,snapshot,c.MissionAnchor ?? snapshot.State.Position);
                c.MissionMotion="УДЕРЖАНИЕ (НЕДОСТАТОЧНО НАВИГАЦИОННЫХ ДАННЫХ)";
                c.MissionApproachDetail=geometryReason;
                c.Detail="Approach paused: "+geometryReason;c.IceRoute=NVector.Zero;
                return true;
            }
            var geometry=WorldSurvey.CaptureIceGeometry(c,snapshot);
            var approachEdges=MissionApproachEdges(c.Edges,geometry);
            if(c.Missions.SelectedMission is MineralMission && !search.Applied && c.MissionIce==null)
                StationController.StageSurvey(terminal,c,snapshot,destination,approachEdges);
            var result=search.Step(terminal,vessel,objective,c.Hull,approachEdges,Timing.TotalTime);
            c.MissionApproachDetail=search.Detail;
            if(result==ApproachSearchResult.Found && !search.Applied)
            {
                EndMissionIce(c);
                search.Applied=true;StationController.InvalidateStand(c);
                search.SurveyStop=null;
                c.MissionNodes=search.Route;terminal.steeringPath=search.NativeRoute;
                c.Route.ReplaceLeg(null);
            }
            c.MissionApproachUnavailable=result==ApproachSearchResult.Unavailable;
            if(search.Applied)search.ObserveIce(c.Hull,snapshot.State.Position,geometry.IceEdges);
            searching=result==ApproachSearchResult.Searching;
            if(c.MissionApproachUnavailable || searching && c.MissionIce!=null)
            {
                c.IceRoute=NVector.Zero;
                // This choice applies only to the local work site. Keep the
                // route protocol and the selected stand-off distance intact.
                bool pending=searching || Mod.Settings.Options.ClearMissionIce &&
                    TryClearMissionApproach(terminal,c,snapshot,objective,geometry,approachEdges);
                NVector? stage=pending && !searching && c.MissionIce is {Blocker:not null} ice && c.Missions.CrewOutside(vessel)==0
                    ? IntermediateStop(c,ice,snapshot,destination,approachEdges) : null;
                // The temporary leg is neither a crew berth nor a hold target to
                // resume after losing the mission signal.
                var surveyPoint=stage ?? SurveyHold(c,snapshot,destination,approachEdges);
                StationController.SetAnchor(c,surveyPoint);
                MotionController.KeepPosition(terminal,c,snapshot,surveyPoint,approachEdges);
                c.MissionMotion=searching?search.Status:"СБЛИЖЕНИЕ С ОБЪЕКТОМ ЗАДАНИЯ";
                c.Detail=stage is {} goal?$"Intermediate mission stop; remaining={NVector.Distance(snapshot.State.Position,goal):F1}":search.Detail;
                if(!pending)
                {
                    StationController.BeginStandby(terminal,c,snapshot,objective,destination,approachEdges);
                }
                return true;
            }
        }
        if(c.MissionNodes.Length==0)
        {
            RouteMonitor.ScheduleRouteRetry(c.Route.Progress);
            MotionController.KeepPosition(terminal,c,snapshot,StationController.HoldAnchor(c,snapshot.State.Position));
            c.MissionMotion=searching?c.ApproachSearch.Status:c.MissionKeepDistance?"РАСЧЁТ МАРШРУТА":"Удержание: нет безопасного маршрута";
            if(objective.Unsupported)c.Missions.AllowOperatorFallback();
            c.Detail=objective.Unsupported?"Mission route unavailable; operator required":"Mission route unavailable; retry scheduled";
            return true;
        }
        c.Route.Progress.Available();
        int index=RouteMonitor.RouteProgressIndex(terminal,c,c.MissionNodes,snapshot.State.Position);
        var last=c.MissionNodes[^1];
        bool precise=minimum && (c.Route.GeometryApproach || c.ApproachSearch.Applied);
        float error=NVector.Distance(snapshot.State.Position,last);
        float stopping=snapshot.Model.StoppingDistanceX(snapshot.State.Velocity.X);
        // Merely entering the objective's radius during a diversion is not
        // arrival. Keep the route live until its selected stand is reachable.
        bool canClose=!objective.IsCombat && (precise || index>=c.MissionNodes.Length-1 ||
            NVector.Distance(snapshot.State.Position,destination)<=radius) &&
            RouteMonitor.CanFinishRoute(c,snapshot.State.Position,last,precise?RoutePreview.Distance(snapshot,c.Hull,Mod.Settings.Options.Profile!=FlightProfile.Silent):Math.Clamp(stopping+12,12,35));
        var stop=RouteProgressCursor.ClassifyStop(canClose,precise,error,
            c.ApproachSearch.Applied && c.ApproachSearch.NeedsRefinement);
        if(stop==MissionStop.SurveyBoundary)
        {
            StationController.SetAnchor(c,last);
            bool settled=ApproachPlacement.RefineAfterArrival(c.ApproachSearch.NeedsRefinement,
                error,snapshot.State.Velocity.LengthSquared());
            if(settled){c.ApproachSearch.RestartLeg();c.MissionApproachUnavailable=false;}
            c.MissionApproachDetail=settled?"Refining approach from the reached local survey boundary":
                "Settling at the intermediate survey boundary";
            MotionController.KeepPosition(terminal,c,snapshot,last);
            c.MissionMotion=settled?c.ApproachSearch.Status:"СБЛИЖЕНИЕ С ОБЪЕКТОМ ЗАДАНИЯ";
            c.Detail=c.MissionApproachDetail;c.IceRoute=NVector.Zero;return true;
        }
        if(searching && stop==MissionStop.Berth)
        {
            var surveyPoint=c.ApproachSearch.ReviewingShore?last:
                SurveyHold(c,snapshot,destination,MissionApproachEdges(c.Edges,WorldSurvey.CaptureIceGeometry(c,snapshot)));
            StationController.SetAnchor(c,surveyPoint);
            MotionController.KeepPosition(terminal,c,snapshot,surveyPoint);
            c.MissionMotion=c.ApproachSearch.Status;c.IceRoute=NVector.Zero;return true;
        }
        // A temporary stop while the signal was missing or an objective was
        // awaiting confirmation must not become the berth after travel resumes.
        // Committed crew berths and ongoing surveys have already returned above.
        if(stop==MissionStop.Berth)
        {
            if(!precise && !hazardous && !objective.Unsupported && !objective.ConditionsMet &&
                !objective.AwaitingConfirmation && objective.RequiresLeavingVessel &&
                (c.MissionKeepDistance || Mod.Settings.Options.Approach==TargetApproach.KeepDistance) &&
                !c.MissionAnchor.HasValue && c.Missions.CrewOutside(vessel)==0 &&
                StationController.TryShelterStop(c,snapshot,destination,last,out var sheltered))
            {
                last=sheltered;
                c.MissionNodes=[last];c.Route.ReplaceLeg(c.MissionNodes);
                c.Navigation.Reset();c.Planner.Reset();terminal.steeringPath=null;
                StationController.Unsettle(c,resetMotion:true);
            }
            StationController.SetAnchor(c,last);
            StationController.HoldAtMission(terminal,c,snapshot,objective,last);
            if(c.MissionSettled && c.Wreck.Host==null && objective.RequiresLeavingVessel && c.Docking.MissionDock?.Checking!=true)
                c.Missions.HoldForCrew(last,c.Standby.Watching || DockingController.WatchingMissionDock(c),access:c.ApproachSearch.CaptureAccess(last));
            return true;
        }
        if(c.MissionAnchor!=null)
        {StationController.InvalidateStand(c);}
        var aim=RouteLookahead.Select(c.MissionNodes,index,snapshot.State.Position,c.Hull,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),RoutePreview.Distance(snapshot,c.Hull,Mod.Settings.Options.Profile!=FlightProfile.Silent),true,
            WorldSurvey.PreferredClearance(c,snapshot),c.EnvironmentPenalty,RouteLookahead.Metric(snapshot.Model));
        var route=aim.Target-snapshot.State.Position;
        // A selected work site replaces GeometryPath with the last approach
        // leg. Retain its speed envelope even on a single-node approach.
        bool approachStand=precise && canClose && !searching && !c.MissionApproachUnavailable && aim.Target==last;
        var corridorVelocity=c.Route.GeometryPath!=null || precise || c.MissionKeepDistance || c.ApproachSearch.SurveyStop.HasValue
            ?RouteLookahead.CorridorVelocity(snapshot,c.MissionNodes,index,aim):null;
        bool trackingInRange=objective.IsCombat && NVector.Distance(snapshot.State.Position,destination)<=radius;
        if(trackingInRange)
        {route=last-snapshot.State.Position;corridorVelocity=null;}
        c.IceRouteNodes=IceRouteContinuation.Capture(c.MissionNodes,index);
        var motion=ManeuverController.PlanRouteMotion(c,vessel,snapshot,route,elapsed,complete,corridorVelocity,trackingInRange,approachStand);
        var intent=motion.Intent;
        var decision=motion.Decision;
        c.Demand.Course(decision.Command,intent.Mode!=EncounterMode.Route,!decision.Safe);
        c.IceRoute=intent.Offset;
        // A small correction while rejoining the route is normal transit.
        c.MissionMotion=searching ? c.ApproachSearch.Status :
            c.Combat.Diverted ? "Боевой манёвр" :
            (minimum && c.ApproachSearch.Applied || c.MissionKeepDistance) && decision.Safe ? "СБЛИЖЕНИЕ С ОБЪЕКТОМ ЗАДАНИЯ" :
            c.Navigation.Active ? "ОБХОД ПРЕПЯТСТВИЯ" :
            decision.Safe ? "Следование к сигналу" : "Торможение перед препятствием";
        c.Detail=$"Mission={objective.Id}; {c.MissionMotion}; {decision.Mode}; safe={decision.Safe}; bounded={decision.BudgetLimited}";
        // Outside the tracking radius, rejoin and blocked-corridor checks
        // apply to a pursuit as well. Holding range is not stalled transit.
        if(!trackingInRange && !searching && RoutePlanner.RouteNeedsRecalculation(c,c.MissionNodes,index,snapshot,elapsed))
        {
            c.Standby.Reset();c.MissionKeepDistance=false;
            c.MissionNodes=null;StationController.SetAnchor(c,null);c.MissionPathGoal=null;
            c.ApproachSearch.Reset();c.MissionApproachAttempted=c.MissionApproachUnavailable=false;
            EndMissionIce(c);
            MotionController.KeepPosition(terminal,c,snapshot,snapshot.State.Position);
            c.MissionMotion="РАСЧЁТ МАРШРУТА";
            c.Detail=c.Route.Progress.Stuck>=RouteProgressWatchdog.Timeout
                ?"Mission route progress timeout; calculating a new reachable approach"
                :"Return corridor blocked; recalculating to the same objective";
        }
        return true;
    }

    internal static float WorkSiteSeparation(Context c,bool unsupported)=>
        Math.Max(unsupported?100:60,c.Hull.Max(p=>p.Length())+15);
}
