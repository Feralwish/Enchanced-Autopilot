using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using static EnhancedAutopilot.Prototype.IceClearanceController;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class IceController
{
    // CorridorBodies can include both spires and drifting chunks. Only the
    // current blocker's identity matters. A drifting chunk can be at rest.
    private static bool MovingBlocker(int id,MovingIceBody[] drifting)
    {
        if(id==0)return false;
        foreach(var body in drifting)if(body.Id==id)return true;
        return false;
    }

    private static string BypassMotion(int id,MovingIceBody[] drifting) =>
        id==0 ? "" : MovingBlocker(id,drifting)
            ? "МАНЁВР (ОБХОД ПОДВИЖНОГО ЛЬДА)"
            : "МАНЁВР (ОБХОД ПРЕПЯТСТВИЯ)";

    private static void ResetIceTraffic(Context c)=>ResetIceTrafficCore(c,false);

    internal static void ResetIceTrafficCore(Context c,bool preserveClearance,bool preserveCorridor=false)
    {
        c.IceTraffic.Policy.Reset();c.IceTraffic.Wall=c.IceTraffic.Approved=null;
        if(!preserveCorridor)ResetIceCorridor(c);
        c.IceTraffic.Token=0;c.IceTraffic.BlockedAge=0;c.IceMotion="";c.IceFireToken=0;
        c.IceTraffic.WasBlocking=false;c.IceTraffic.FireAllowed=false;
        c.IceTraffic.Blockage.Reset();c.IceTraffic.DefenceClearing=false;
        c.IceTraffic.ApprovedWalls.Clear();
        c.IceTraffic.RequestedWalls.Clear();
        c.IceTraffic.LocalWallsPresent=false;
        c.IceTraffic.Geometry=null;
        c.IceTraffic.SearchAge=0;c.IceTraffic.LastRoute=NVector.Zero;
        if(!preserveClearance)
        {
            c.IceTraffic.Requests.Clear();
            c.IceTraffic.Execution.Reset();
        }
        else c.IceTraffic.Requests.Cancel(~IceClaim.Route);
        c.Ice.Clear();c.IceAims.Clear();
    }

    private static void ResetIceCorridor(Context c)
    {c.IceTraffic.Corridor.Reset();c.IceTraffic.CorridorDecision=default;c.IceTraffic.PassableWalls.Clear();}

    internal static void UpdateIceTraffic(Steering terminal,Context c,PhysicsSnapshot snapshot,float elapsed,bool landingVerified=false,
        NVector? primaryDemand=null)
    {
        var recovery=c.BerthRecovery;
        c.BerthRecovery=null;
        if(!PrototypeRuntime.IsAuthority||!AutopilotScope.Allows(terminal)||terminal.ControlledSub is not {} vessel||Level.Loaded==null)
        {ResetIceTraffic(c);return;}
        var traffic=c.IceTraffic;
        if(traffic.CorridorProfile!=Mod.Settings.Options.Profile)
        {ResetIceCorridor(c);traffic.CorridorProfile=Mod.Settings.Options.Profile;}
        bool silent=Mod.Settings.Options.Profile==FlightProfile.Silent;
        var protocol=Mod.Settings.Options.IceProtocol;
        traffic.Requests.Cancel(~IceClaim.Route);
        if(c.MissionSettled || c.Missions.CrewBerth.HasValue || c.Route.HoldAnchor.HasValue)
            traffic.Requests.Cancel(IceClaim.Route);
        if(silent || traffic.Protocol!=protocol)
        {traffic.Requests.Clear();traffic.SearchAge=0;}
        traffic.Protocol=protocol;
        if(traffic.Silent!=silent)
        {traffic.Silent=silent;traffic.Approved=null;traffic.ApprovedWalls.Clear();traffic.Token=silent&&traffic.Wall!=null?NewIceToken():0;c.IceFireToken=0;c.IceAims.Clear();}
        var geometry=WorldSurvey.CaptureIceGeometry(c,snapshot);var walls=geometry.Walls;var bodies=geometry.Bodies;
        traffic.LocalWallsPresent=walls.Length>0;
        if(walls.Length==0){ResetIceTrafficCore(c,preserveClearance:true);PublishClearance(c,snapshot);return;}
        if(geometry.Overflow)
        {
            traffic.Policy.ForgetCrossing();
            ResetIceCorridor(c);
            MotionController.AcceptSweep(c,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
            c.IceMotion="УДЕРЖАНИЕ (ЛЕДОВАЯ ОБСТАНОВКА ТРЕБУЕТ УПРАВЛЕНИЯ ОПЕРАТОРА)";
            c.IceFireToken=0;traffic.Approved=null;traffic.ApprovedWalls.Clear();traffic.FireAllowed=false;traffic.BlockedAge=0;traffic.Blockage.Reset();traffic.DefenceClearing=false;c.IceAims.Clear();PublishClearance(c,snapshot);return;
        }
        bool defending=c.Threats.Any(t=>t.Aggressive&&c.Profiles.State.CanEngage(t.Id)) &&
            (c.Combat.Mode!=EncounterMode.Route || c.Profiles.State.SilentBattle);
        var departureIntent=c.Navigation.Active?c.Navigation.Goal-snapshot.State.Position:c.IceRoute;
        var missionBlocker=!defending && c.SonarProblem==SonarNavigationProblem.None
            ?StationController.CollectWorkSiteIce(c,geometry):null;
        bool planning=c.Route.GeometryJob is {Finished:false};
        if(planning&&departureIntent.LengthSquared()<1)departureIntent=traffic.LastRoute;
        bool travelling=c.SonarProblem==SonarNavigationProblem.None&&c.Route.HoldAnchor==null&&c.MissionAnchor==null&&c.Docking.Alignment==null&&
            !planning && departureIntent.LengthSquared()>1;
        if(travelling)traffic.LastRoute=departureIntent;
        bool corridorTravel=travelling&&!silent&&!defending;
        bool corridorUncertain=false;
        ReadOnlySpan<ObstacleEdge> terrain=default;
        bool terrainReady=false;
        Func<NVector,NVector>? currentAt=c.Currents.Count==0?null:
            point=>RouteFlow.Sample(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Currents),point);
        traffic.PassableWalls.Clear();
        if(corridorTravel&&c.ObstaclesComplete)
        {
            var corridorTerrain=traffic.Policy.Terrain(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),geometry.IceEdges);
            // DynamicEdges is a subset of IceEdges. Only stationary ice
            // requires a different view for the final movement sweep.
            if(geometry.DynamicEdges.Count==geometry.IceEdges.Count)
            {
                terrain=corridorTerrain;
                terrainReady=true; // Filtering out all floating edges can legitimately leave an empty view.
            }
            float speed=Math.Max(snapshot.State.Velocity.Length(),snapshot.Model.MaximumHorizontalSpeed);
            float acceleration=snapshot.Model.HorizontalForce/snapshot.Model.Mass;
            float tail=speed*speed/Math.Max(.2f,2*acceleration)+c.Hull.Max(p=>p.Length())*2+10;
            var continuation=IceRouteContinuation.Preview(snapshot.State.Position,departureIntent,c.IceRouteNodes,
                IceCorridorNavigator.RequiredDistance(snapshot,c.Hull,departureIntent),tail);
            var previewRoute=continuation.Length>0?continuation[^1]-snapshot.State.Position:departureIntent;
            var local=c.Navigation.RemainingPath.Take(12).ToList();
            if(local.Count>0&&previewRoute.LengthSquared()>1)
            {
                var forward=NVector.Normalize(previewRoute);
                foreach(var point in continuation)
                    if(local.Count<24&&NVector.Dot(point-local[^1],forward)>1)local.Add(point);
            }
            var previous=traffic.CorridorDecision;
            var turn=c.Navigation.Active && c.Demand.Source==DemandSource.Travel && !c.UncontrolledDescent &&
                !c.IntentionalWait && !landingVerified && c.Route.Progress.Recovery==0
                ? new IceTurn(c.IceRoute,GameVector.Num(c.Output.Requested),c.Smoother.Value,previous) : default;
            var preview=traffic.Corridor.Update(snapshot,c.Hull,corridorTerrain,geometry.CorridorBodies,
                previewRoute,elapsed,2,continuation,local.Count>0?local.ToArray():null,currentAt,turn);
            traffic.CorridorDecision=preview;
            if(preview.HasPassage)traffic.PassableWalls.UnionWith(preview.PassableWalls);
            // Passing the ice on the way to a berth says nothing about the
            // final docking sweep or the path out of the airlock.
            if(missionBlocker!=null)traffic.PassableWalls.Remove(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(missionBlocker));
            // Keep the terrain command when no ice crosses the course. The
            // immediate moving-body check below still evaluates that command.
            bool repeated=previous.GuidesCourse && previous.BlockerId==preview.BlockerId &&
                previous.Command.X*preview.Command.X>0;
            // The route controller may already be braking before the ice
            // policy sees a blockage. A single optional lane cannot cancel it.
            if(preview.GuidesCourse &&
                c.Smoother.ConfirmAcceleration(snapshot.State.Velocity.X,preview.Command.X,repeated,
                    traffic.Policy.EscapingFrom(preview.BlockerId)))
            {
                CancelPassableIce(c);
                traffic.Policy.ForgetCrossing();
                c.IntentionalWait=false;
                MotionController.AcceptSweep(c,preview.Command);
                traffic.Approved=null;traffic.ApprovedWalls.Clear();traffic.RequestedWalls.Clear();
                traffic.FireAllowed=false;c.Ice.Clear();c.IceFireToken=0;
                traffic.Blockage.Reset();traffic.BlockedAge=traffic.SearchAge=0;traffic.WasBlocking=false;
                traffic.DefenceClearing=false;
                PublishClearance(c,snapshot);
                c.IceMotion=BypassMotion(preview.BlockerId,bodies);
                c.Detail+=$"; iceCorridor=confirmed; passableIce={traffic.PassableWalls.Count}; previewBounded={preview.BudgetLimited}";
                return;
            }
            corridorUncertain=preview.BudgetLimited||!preview.ComparisonComplete;
        }
        else
        {
            ResetIceCorridor(c);
            corridorUncertain=corridorTravel;
        }
        IceTrafficDecision decision;
        DestructibleLevelWall? fixedBlocker=null;
        int predicted=-1;
        if(bodies.Length==0)
        {
            traffic.Policy.ForgetCrossing();
            predicted=PredictedBlockerIndex(c,geometry,corridorTravel);
            fixedBlocker=FixedBlocker(c,geometry,snapshot.State.Position,predicted);
            var obstructing=fixedBlocker??(predicted>=0?walls[predicted]:null);
            if(obstructing==null && missionBlocker!=null)
            {
                ApplyMissionIceClearance(c,snapshot,geometry,missionBlocker,GameVector.Num(c.Output.Requested),elapsed);
                return;
            }
            if(obstructing==null && travelling && !silent && protocol==IceProtocol.ProactiveClearance)
            {
                // Neither a fixed nor a predicted blocker was found. Keep the
                // completed corridor and any still-live requests from the route.
                ResetIceTrafficCore(c,preserveClearance:true,preserveCorridor:true);traffic.LocalWallsPresent=true;
                PublishClearance(c,snapshot);return;
            }
            if(obstructing==null){ResetIceTrafficCore(c,preserveClearance:true,preserveCorridor:true);PublishClearance(c,snapshot);return;}
            bool routeStopped=c.Navigation.Blocked&&!c.Navigation.BudgetLimited && c.Demand.Source==DemandSource.Travel;
            // A failed through-route is not a stop line. Keep the terrain
            // planner's short step only if a full stop before the intact
            // obstruction is possible. Never replace a higher priority order.
            var requested=GameVector.Num(c.Output.Requested);
            if(routeStopped && fixedBlocker!=null && corridorTravel && !c.UncontrolledDescent &&
                c.Demand.Source==DemandSource.Travel && c.LastPlannerMode is PlannerMode.Cruise or PlannerMode.Slow &&
                c.Threats.Count==0 && !c.MotionCheckPending && !c.MotionBudgetLimited &&
                CommandSmoother.Safe(snapshot,c.Hull,c.Edges,c.Threats,requested,requested,
                    currents:System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Currents)))
                routeStopped=false;
            decision=new(routeStopped?IceTrafficMode.Yield:IceTrafficMode.Caution,
                routeStopped?PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State,currentAt?.Invoke(snapshot.State.Position)??default):requested,
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obstructing),true,routeStopped,BlockerVerified:true);
        }
        else
        {
            // Compare ice passages relative to the route's actual destination,
            // rather than to a transient first leg of a local terrain detour.
            // The immediate combat command is still validated, but its changing gun
            // presentation vector must not restart the comparison of escape corridors.
            Func<NVector,NVector,ObstacleEdge,float,float,bool>? dockingClearance=null;
            var stagingAlternative=c.Docking.Alignment?.StagingAlternative;
            if(c.Docking.Alignment is {Transiting:false} alignment && (alignment.Closing||stagingAlternative!=null))
            {
                NVector[][]? ownParts=null;
                dockingClearance=(from,to,edge,start,duration)=>
                    DockingController.DockMotionSafe(c,alignment,ref ownParts,from,to,edge,start,duration,alignment.Closing);
            }
            bool recovering=!defending && recovery is { Approved:true } && recovery.Snapshot==snapshot &&
                recovery.Command==GameVector.Num(c.Output.Requested) && c.MissionAnchor==recovery.Anchor && c.Missions.CrewBerth==recovery.Anchor;
            bool approach=!silent && !defending && recovery==null && !c.Docking.DockingInProgress && c.Return==null &&
                !c.UncontrolledDescent && c.Wreck.Host==null && c.SonarProblem==SonarNavigationProblem.None &&
                !c.MissionSettled && !c.Missions.CrewBerth.HasValue && c.Route.HoldAnchor==null && c.IceRoute==NVector.Zero;
            if(!terrainReady)
                terrain=traffic.Policy.Terrain(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),geometry.DynamicEdges);
            // A previous local leg can remain cached while the crew works.
            // Its direction cannot represent departure from a latched berth.
            var crewBerth=c.Director.Phase==NavigationPhase.Mission && c.Docking.Alignment==null &&
                !defending && !landingVerified && !c.UncontrolledDescent &&
                c.Demand.Source is DemandSource.Station or DemandSource.BerthCorrection &&
                c.MissionAnchor==c.Missions.CrewBerth ? c.MissionAnchor : null;
            decision=traffic.Policy.Update(snapshot,c.Hull,terrain,bodies,crewBerth.HasValue?NVector.Zero:departureIntent,
                primaryDemand??GameVector.Num(c.Output.Requested),elapsed,budgetMilliseconds:3,
                defending:defending,preferProgress:travelling&&!silent&&!defending,dockingClearance:dockingClearance,
                stagingAlternative:stagingAlternative,
                berthClearance:recovering?recovery!.Safe:null,landingVerified:landingVerified,
                currentAt:recovering?recovery!.Flow:currentAt,
                approachAnchor:approach?c.MissionAnchor:null,
                detourCandidate:primaryDemand.HasValue?GameVector.Num(c.Output.Requested):null,
                followingLocalLeg:c.Demand.Source==DemandSource.Travel && (c.LastPlannerMode==PlannerMode.Cruise ||
                    c.Navigation.Active && c.LastPlannerMode is PlannerMode.Slow or PlannerMode.DetourAbove or PlannerMode.DetourBelow),
                crewBerth:crewBerth,localLeg:c.Navigation.Active?c.IceRoute:default,
                scope:((int)c.Director.Order,c.ObjectiveId));
            if(!silent && crewBerth.HasValue && decision.HoldBlockerId!=0 &&
                Mod.Settings.Options.ClearMissionIce && c.SonarProblem==SonarNavigationProblem.None &&
                c.Missions.CrewOutside(vessel)==0)
                foreach(var wall in walls)
                    if(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wall)==decision.HoldBlockerId)
                        traffic.Requests.Request(wall,IceClaim.Berth);
            // Clear can mean that the original command passed but an optional
            // alternative did not. Publish the exact command that was proven.
            if(decision.Mode==IceTrafficMode.Clear)
            {
                MotionController.AcceptSweep(c,decision.Command);
                predicted=PredictedBlockerIndex(c,geometry,corridorTravel);
            }
            // A live moving obstruction already owns the decision. Static
            // evidence is then relevant only to silent work-site arbitration.
            if((decision.WallId==0 && predicted<0) || (silent && missionBlocker!=null))
                fixedBlocker=FixedBlocker(c,geometry,snapshot.State.Position,-1);
        }
        if(decision.Mode!=IceTrafficMode.Clear)
            c.IntentionalWait=decision.Mode==IceTrafficMode.Yield;
        if(silent && fixedBlocker==null && missionBlocker!=null && !decision.UnsafeHold && !decision.Immediate && !decision.BudgetLimited &&
            decision.Mode is (IceTrafficMode.Clear or IceTrafficMode.Caution or IceTrafficMode.Yield) &&
            (!decision.PassageBlocked || decision.WallId==System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(missionBlocker)))
        {
            ApplyMissionIceClearance(c,snapshot,geometry,missionBlocker,decision.Command,elapsed);
            return;
        }
        // A distant obstruction can be known before the short command-and-stop
        // forecast reaches it. Start clearance search time while still advancing.
        if(decision.Mode==IceTrafficMode.Clear && predicted>=0)
            decision=decision with {Mode=IceTrafficMode.Caution,WallId=traffic.CorridorDecision.BlockerId,
                PassageBlocked=true,SafePassage=false};
        // Static route obstructions remain candidates even when unrelated moving
        // chunks are present. Their proof comes from the completed terrain search.
        bool staticObstruction=decision.WallId!=0 && !MovingBlocker(decision.WallId,bodies);
        if(bodies.Length>0 && decision.WallId==0 && fixedBlocker is {} spire)
        {
            staticObstruction=true;
            c.IntentionalWait=true;
            decision=decision with {Mode=IceTrafficMode.Yield,
                WallId=System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(spire),PassageBlocked=true,
                BlockerVerified=true,ProvedBlocked=true,SafePassage=false};
        }
        if(decision.Mode!=IceTrafficMode.Clear)MotionController.AcceptSweep(c,decision.Command);
        IceClearanceController.Apply(c,snapshot,new(decision,geometry,departureIntent,travelling,planning,defending,
            corridorTravel,corridorUncertain,staticObstruction),elapsed);
    }

    private static void ApplyMissionIceClearance(Context c,PhysicsSnapshot snapshot,IceGeometry geometry,
        DestructibleLevelWall wall,NVector safeCommand,float elapsed)
    {
        var obstruction=new IceTrafficDecision(IceTrafficMode.Yield,safeCommand,
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wall),true,true,BlockerVerified:true);
        MotionController.AcceptSweep(c,safeCommand);
        IceClearanceController.Apply(c,snapshot,new IceNavigationResult(obstruction,geometry with{Walls=[wall]},
            c.IceRoute,Travelling:true,Planning:false,Defending:false,CorridorTravel:false,CorridorUncertain:false,
            StaticObstruction:true){WorkSite=true},elapsed);
        // A temporary stop before the port must not invite the crew to
        // disembark while automatic docking is still expected to resume.
        if(!c.IceTraffic.FireAllowed)
            c.IceMotion=c.MissionSettled && c.Docking.MissionDock?.Ice?.Wall==wall
                ?"ПОМЕХА — ЛЁД НА ПОДХОДЕ К ЦЕЛИ":"";
    }
}
