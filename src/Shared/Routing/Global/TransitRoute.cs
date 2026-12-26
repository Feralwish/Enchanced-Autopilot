using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class RoutePlanner
{
    // Only the director can authorize an early transfer of the last leg.
    // A non-null result hands the verified arrival back in this same cycle.
    internal static NVector? FollowTransit(Steering terminal, Context context, Submarine vessel, PhysicsSnapshot snapshot, float elapsed,
        NVector destination, float radius, bool returning, Func<Steering,Context,PhysicsSnapshot,NVector,bool>? acceptLastLeg)
    {
        var transit = context.Route;
        transit.RefreshClearance();
        // Don't rebuild an unreachable native path on every tick.
        if (transit.GeometryFallback && transit.ClearanceGuide==null && transit.UntilPath > 0 &&
            (terminal.SteeringPath is not { Unreachable: false } available || available.Nodes.Count == 0))
        {
            RouteMonitor.ScheduleRouteRetry(transit.Progress);
            if (RouteMonitor.RouteRetryDue(transit.Progress))
            {
                transit.ResetGeometry();
                transit.InvalidateTransitPath();
                terminal.steeringPath = null;
            }
        }
        if (transit.UntilPath <= 0 && (transit.GeometryPath != null || transit.GeometryFallback))
        {
            transit.ResetGeometry(retainObservation: true);
            transit.InvalidateTransitPath();
        }
        TryDetour(context,snapshot,destination);
        if (PrepareGeometryRoute(terminal, context, snapshot, destination, radius)) return null;
        if (transit.TravelNodes is {} leg)
            transit.AcceptTransitPath(leg);
        else if (transit.GeometryFallback && transit.UntilPath <= 0)
        {
            if (returning) BuildPath(terminal, destination);
            else BuildPathToEnd(terminal);
            transit.AcceptTransitPath(null);
        }
        var path = terminal.SteeringPath;
        context.IceRoute=NVector.Zero;
        NVector route;
        bool final;
        if (transit.TravelNodes==null && (path == null || path.Unreachable || path.Nodes.Count == 0))
        {
            context.Navigation.Reset();
            context.Detail = "No reachable native route";context.LastPlannerMode=PlannerMode.Unavailable;
            context.Demand.Offer(DemandSource.Safety,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
            context.Planner.Reset();
        }
        else
        {
            bool complete = WorldSurvey.CollectObstacles(context, vessel, snapshot.State, snapshot.Model);
            bool pointExit=!returning && Level.Loaded is {EndOutpost:null};
            if(transit.ArrivalNodes==null)
            {
                var nativeNodes=transit.GeometryPath ?? path!.Nodes.Select(n=>GameVector.Num(ConvertUnits.ToSimUnits(n.WorldPosition))).ToArray();
                transit.SetNativeNodes(ExitApproach.Trim(nativeNodes,snapshot.State.Position,destination,radius,pointExit));
            }
            if(transit.ArrivalNodes is not { Length: > 0 } nodes)
            {
                transit.RejectNativeNodes();
                terminal.steeringPath=null;
                context.Navigation.Reset();context.Planner.Reset();
                context.LastPlannerMode=PlannerMode.Unavailable;
                context.Demand.Offer(DemandSource.Safety,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
                context.Detail="Invalid route coordinates; retry scheduled";
                RouteMonitor.ScheduleRouteRetry(context.Route.Progress);
                return null;
            }
            context.Route.Progress.Available();
            int index=RouteMonitor.RouteProgressIndex(terminal,context,nodes,snapshot.State.Position);
            final = index>=nodes.Length-1;
            NVector target = nodes[^1];
            float stopping = snapshot.Model.StoppingDistanceX(snapshot.State.Velocity.X);
            bool mayFinish = complete && final && transit.ClearanceGuide==null;
            bool confirmed = mayFinish && pointExit && vessel.AtEndExit;
            float tolerance = Math.Clamp(stopping + 12, 12, OutpostHandoff.MaxDistance);
            RouteAim Preview()
            {
                float lookahead=RoutePreview.Distance(snapshot,context.Hull,Mod.Settings.Options.Profile!=FlightProfile.Silent);
                return RouteLookahead.Select(nodes,index,snapshot.State.Position,context.Hull,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Edges),lookahead,true,
                    WorldSurvey.PreferredClearance(context,snapshot),context.EnvironmentPenalty,RouteLookahead.Metric(snapshot.Model));
            }
            RouteAim? preview=null;
            bool approach=mayFinish;
            if(!final && complete && !pointExit && !returning && transit.ClearanceGuide==null &&
                !context.Combat.RecentDiversion && !context.Navigation.Active &&
                OutpostHandoff.CanJoinLastLeg(nodes,index,snapshot.State.Position,context.Hull,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Edges)))
            {
                preview=Preview();
                approach=preview.Value.NodeIndex==nodes.Length-1 && preview.Value.Target==target;
            }
            bool connected = approach && !pointExit &&
                RouteMonitor.CanFinishRoute(context,snapshot.State.Position,target,OutpostHandoff.MaxDistance);
            if (connected && !returning && acceptLastLeg?.Invoke(terminal, context, snapshot, target)==true)
            {
                transit.SetArrivalPoint(target);
                context.HoldingSettled=false; context.QuietHold=false;
                context.Planner.Reset();
                return target;
            }
            if (mayFinish && (pointExit
                ? ExitApproach.TryStop(snapshot.State.Position,destination,ref target,tolerance,context.Hull,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Edges),
                    context.ObstaclesComplete,context.Combat.Diverted,confirmed)
                : connected && NVector.DistanceSquared(snapshot.State.Position,target)<=tolerance*tolerance))
            {
                // Begin braking on time. Until the game confirms the exit,
                // keep the route watchdog alive if the last metres are blocked.
                if(!pointExit || confirmed)transit.SetArrivalPoint(target);
                context.HoldingSettled=false; context.QuietHold=false;
                context.Planner.Reset();
                route=target-snapshot.State.Position;
                MotionController.KeepPosition(terminal, context, snapshot, target);
            }
            else
            {
                NVector? corridorVelocity=null;
                if(complete)
                {
                    // Aim through a chain of visible waypoints instead of decelerating
                    // toward each nearby vertex as though it were the final destination.
                    var aim=preview??Preview();
                    route=aim.Target-snapshot.State.Position;
                    if(transit.GeometryPath!=null) corridorVelocity=RouteLookahead.CorridorVelocity(snapshot,nodes,index,aim);
                }
                else route=nodes[index]-snapshot.State.Position;
                context.IceRouteNodes=IceRouteContinuation.Capture(nodes,index);
                var motion=ManeuverController.PlanRouteMotion(context,vessel,snapshot,route,elapsed,complete,corridorVelocity);
                route=motion.Route;
                var intent=motion.Intent;
                var decision=motion.Decision;
                context.Demand.Course(decision.Command,intent.Mode!=EncounterMode.Route,!decision.Safe);
                if(!decision.Safe && !decision.BudgetLimited) PrototypeDiagnostics.CaptureBlocked(snapshot,context.Hull,context.Edges,route);
                context.Detail = snapshot.Model.CanPredict
                    ? $"encounter={intent.Mode}; enemy={intent.TargetId}; gun={intent.GunId}; motion={intent.Offset}; contact={context.Combat.ContactRisk}; {decision.Mode}; safe={decision.Safe}; checks={decision.EdgeChecks}; bounded={decision.BudgetLimited}; {context.Detail}"
                    : "Unavailable: no supported powered engine/ballast wiring or invalid model";
                context.Detail+=$"; localRoute={context.Navigation.Active}; searchBounded={context.Navigation.BudgetLimited}; noCorridor={context.Navigation.Blocked}; routeNodes={context.Navigation.Path.Length}";
                if(intent.Mode!=EncounterMode.Route)route=intent.Offset;
            }
            context.IceRoute=route;
            // Local detours and ice avoidance may travel far without advancing the
            // route. A loop cannot keep the same global route alive indefinitely.
            if(transit.HoldAnchor==null && RouteNeedsRecalculation(context,nodes,index,snapshot,elapsed))
            {
                MotionController.KeepPosition(terminal,context,snapshot,snapshot.State.Position);
                context.Detail=context.Route.Progress.Stuck>=RouteProgressWatchdog.Timeout
                    ?"Route progress timeout; global route invalidated for recalculation"
                    :"Return corridor blocked; recalculating to the same destination";
            }
        }
        return null;
    }

    internal static void BuildPathToEnd(Steering terminal)
    {
        if(Level.Loaded!=null)BuildPath(terminal,GameVector.Num(ConvertUnits.ToSimUnits(Level.Loaded.EndExitPosition)));
    }
    private static void BuildPath(Steering terminal,NVector destination)
    {
        if (!AutopilotScope.Allows(terminal)) return;
        if (Level.Loaded == null) return;
        terminal.pathFinder ??= new PathFinder(WayPoint.WayPointList, isCharacter: false) { GetNodePenalty = terminal.GetNodePenalty };
        terminal.steeringPath = terminal.pathFinder.FindPath(
            ConvertUnits.ToSimUnits(terminal.ControlledSub?.WorldPosition ?? terminal.Item.WorldPosition),
            GameVector.Xna(destination), null, "Autopilot+ destination");
    }
}
