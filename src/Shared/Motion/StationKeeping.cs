using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class MotionController
{
    internal static NVector KeepPosition(Steering terminal, Context context, PhysicsSnapshot snapshot, NVector anchor,
        List<ObstacleEdge>? approachEdges=null)
    {
        context.IceRouteNodes=Array.Empty<NVector>();
        context.LastPlannerMode=null;
        context.MotionCheckPending=false;
        bool complete = approachEdges!=null || WorldSurvey.CollectObstacles(context, terminal.ControlledSub!, snapshot.State, snapshot.Model);
        if(NVector.Distance(snapshot.State.Position,anchor)<.5f && snapshot.State.Velocity.LengthSquared()<.0225f)
            context.HoldingSettled=true;
        float error=NVector.Distance(snapshot.State.Position,anchor);
        float speed=snapshot.State.Velocity.Length();
        if(error<.75f && speed<.1f)context.QuietHold=true;
        else if(error>2 || speed>.25f)context.QuietHold=false;
        // A crew berth survives power cycling and is committed before the
        // narrower quiet-hold tolerance. Neither case authorizes a fast leg.
        bool approach=MissionDockProgress.ApproachSpeed(context.HoldingSettled,context.Missions.CrewBerth==anchor);
        context.BerthRecovery=complete && context.Director.Phase!=NavigationPhase.DescentHold && approachEdges==null && error>.75f
            ? StationController.PrepareBerthRecovery(context,terminal.ControlledSub!,snapshot,anchor) : null;
        // Balance the live flow before the first arrival as well as during
        // crew hold. Waiting for confirmation can leave us outside its radius.
        bool missionStand=context.Director.Phase==NavigationPhase.Mission && context.MissionAnchor==anchor &&
            approachEdges==null && context.Docking.Alignment==null;
        bool wreckStand=context.Wreck.Host!=null && (context.MissionAnchor==anchor || context.Wreck.Anchor==anchor);
        bool compensate=context.BerthRecovery!=null || complete && (missionStand || wreckStand || context.Director.Phase==NavigationPhase.DescentHold);
        NVector Flow(NVector p)=>compensate?RouteFlow.Sample(
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Currents),p):NVector.Zero;
        var current=Flow(snapshot.State.Position);
        NVector command = PositionKeeper.Command(snapshot.Model, snapshot.State, anchor, approach, context.QuietHold,
            current:current);
        if(context.BerthRecovery is {} recovery)command=recovery.Evaluate(Flow,context.QuietHold);
        else if (complete && snapshot.Model.CanPredict)
        {
            var geometry=GeometryIndex.Get(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(approachEdges ?? context.Edges));
            var predicted = snapshot.State;
            for (int i = 0; i < 8; i++)
            {
                var flow=Flow(predicted.Position);
                var next = PhysicsPredictor.Step(snapshot.Model, predicted,
                    PositionKeeper.Command(snapshot.Model, predicted, anchor, approach, context.QuietHold,current:flow), .25f,flow);
                bool blocked = !next.IsFinite;
                foreach (var edge in geometry.Query(context.Hull,predicted.Position,next.Position,i*.25f,.25f,.5f))
                    if (!GeometrySweep.SafeMotion(context.Hull, predicted.Position, next.Position, edge, i * .25f, .25f, .5f))
                    { blocked = true; break; }
                if (blocked) { command = PhysicsPredictor.BrakeCommand(snapshot.Model, snapshot.State,current); break; }
                predicted = next;
            }
        }
        else command = PhysicsPredictor.BrakeCommand(snapshot.Model, snapshot.State);
        context.Demand.Offer(DemandSource.Station,command);
        context.Detail = $"{(approach?"Final approach":"Holding fixed end approach")}; error={(anchor - snapshot.State.Position).Length():0.000}; speed={snapshot.State.Velocity.Length():0.000}";
        return current;
    }
}
