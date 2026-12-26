using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class MotionController
{
    // The dynamic sweep runs after selection. No other planner may replace
    // its trajectory before the final profile conversion.
    internal static void AcceptSweep(Context c,NVector command)=>c.Output.Request(GameVector.Xna(command));

    // Route/hold -> validated acoustic detour -> ice-specific sweep -> safe slew.
    // Incomplete scenes always retain the emergency stop, including between ticks.
    internal static void ApplyCommand(Steering terminal,Context context,PhysicsSnapshot snapshot,float elapsed,float frameSeconds)
    {
        context.IntentionalWait=false;
        var planned=context.Demand.Value;
        // Slewing or averaging a timed escape can keep the previous thrust
        // through a crossing. Preserve only this tick's chosen command.
        bool crossing=context.CrossingCommand==planned;
        bool complete=context.ObstaclesCaptured && context.ObstaclesComplete && context.Hull.Length>=3;
        bool braking=context.Demand.Source==DemandSource.Safety ||
            context.LastPlannerMode is PlannerMode.Brake or PlannerMode.Unavailable ||
            context.MotionCheckPending || planned==PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State);
        var priority=NavigationDirector.Motion(context.Demand.Available && CommandSmoother.AllowAdjustments(snapshot,complete,planned),
            EmergencyController.NeedsLanding(context,snapshot),
            braking || crossing || context.Demand.Source>=DemandSource.Maneuver || context.Route.Progress.Recovery!=0 || context.Combat.Mode!=EncounterMode.Route ||
                context.SonarProblem!=SonarNavigationProblem.None,
            context.Demand.Source!=DemandSource.Travel || context.Route.HoldAnchor!=null || context.MissionAnchor!=null || context.Docking.Alignment!=null ||
                context.BerthRecovery!=null);
        context.ObservedPriority=priority;
        if(priority==MotionPriority.Unverified)
        {
            context.ObservedReason=context.Demand.Invalid?CommandReason.InvalidBrake:
                !context.Demand.Available?CommandReason.MissingDemandBrake:
                !complete?CommandReason.SurveyBrake:CommandReason.ModelBrake;
            context.LandingX=null;
            context.Profiles.ResetRoute();
            IceController.ResetIceTrafficCore(context,preserveClearance:true);
            context.IceTraffic.Execution.Reset();
            context.Smoother.Reset();
            context.Output.Request(GameVector.Xna(context.Profiles.ToCommand(PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State))));
            context.Detail+="; restricted=unverified-motion";
            context.Docking.RevokeClearance();
            return;
        }
        bool landingVerified=false;
        if(priority==MotionPriority.Descent)
        {
            landingVerified=EmergencyController.PlanLanding(terminal,context,snapshot,ref planned);
            braking=true;
        }
        else context.LandingX=null;
        var silent=context.Profiles.PlanSilentRoute(terminal.ControlledSub!,snapshot,context.Hull,context.Edges,context.Threats,
            context.IceRoute,planned,elapsed,priority==MotionPriority.Travel && context.IceRoute.LengthSquared()>1);
        var currents=System.Runtime.InteropServices.CollectionsMarshal.AsSpan(context.Currents);
        var accepted=CommandSmoother.ValidateDetour(snapshot,context.Hull,context.Edges,complete,planned,silent.CommandVirtual,currents:currents);
        if(accepted!=silent.CommandVirtual)context.Profiles.ResetRoute();
        context.IntentionalWait=silent.Mode==SilentRouteMode.Wait && accepted==silent.CommandVirtual;
        var reason=CommandReasons.Planned(context.Director.Phase,context.Demand.Source,context.LastPlannerMode,
            context.MotionCheckPending,crossing,context.Route.Progress.Recovery!=0,context.Navigation.Active);
        if(priority==MotionPriority.Descent)
            reason=landingVerified?CommandReason.Landing:context.Wreck.Host==null?CommandReason.LandingBrake:CommandReason.DescentHold;
        if(context.IntentionalWait)reason=CommandReason.SilentWait;
        else if(accepted==silent.CommandVirtual && silent.Mode is SilentRouteMode.DetourAbove or SilentRouteMode.DetourBelow)
            reason=CommandReason.SilentBypass;
        // Compare consecutive demands in the current virtual force range.
        float fraction=context.Profiles.State.Fraction;
        if(Math.Abs(context.SmoothingFraction-fraction)>.001f)
            context.Smoother.Reset(new(context.Smoother.Value.X*context.SmoothingFraction/fraction,context.Smoother.Value.Y));
        context.SmoothingFraction=fraction;
        float stopBeforeX=0;
        NVector? primaryDemand=null;
        bool detour=context.LastPlannerMode is PlannerMode.DetourAbove or PlannerMode.DetourBelow;
        if(priority==MotionPriority.Travel && !context.UncontrolledDescent &&
            (context.LastPlannerMode==PlannerMode.Cruise || detour) &&
            context.Profiles.State.Profile!=FlightProfile.Silent && context.Combat.ContactRisk==0 && context.Return==null)
        {
            var filtered=context.Smoother.CruiseDemand(snapshot,context.Hull,context.Edges,accepted,context.IceRoute.X,elapsed,detour,currents);
            // Slewing from the previous thrust can take more room than the
            // constant pulse, particularly when reverse thrust is weaker.
            if(filtered!=accepted || accepted.X*snapshot.State.Velocity.X<0)stopBeforeX=context.IceRoute.X;
            if(detour && filtered!=accepted)primaryDemand=accepted;
            // A temporary drop in available thrust is not an instruction
            // to reverse on an open leg. Keep all other controllers in
            // command and let live ice recheck the optional coast below.
            if(!detour && !context.Coordination.Limited && filtered.X*snapshot.State.Velocity.X<0 && accepted.X*snapshot.State.Velocity.X<0 &&
                fraction<(context.Profiles.State.Profile==FlightProfile.Full?1f:.75f) &&
                !context.Docking.DockingInProgress && !context.EmergencyStopped && !context.CheckingPower && !context.PowerHold &&
                !context.Navigation.Active && !context.Navigation.Blocked && !context.Navigation.BudgetLimited &&
                context.Threats.Count==0 && context.Currents.Count==0 && context.Ice.Count==0 &&
                !context.IceTraffic.WasBlocking && string.IsNullOrEmpty(context.IceMotion) &&
                CommandSmoother.CanCoast(snapshot,context.Hull,context.Edges,filtered,context.IceRoute,context.IceRouteNodes))
            {
                primaryDemand=filtered;
                filtered.X=0;
            }
            accepted=filtered;
        }
        context.Output.Request(GameVector.Xna(accepted));
        // Ice avoidance checks the actual curved trajectory, including a possible
        // emergency escape. A static hull approximation cannot overrule that proof.
        bool berthRecovery=context.BerthRecovery!=null;
        IceController.UpdateIceTraffic(terminal,context,snapshot,elapsed,landingVerified && accepted==planned,primaryDemand);
        // A gun task can coexist with an unchanged travel command.
        reason=CommandReasons.Ice(reason,GameVector.Num(context.Output.Requested)!=accepted,context.IntentionalWait);
        if(!PhysicsPredictor.Finite(GameVector.Num(context.Output.Requested)))
        {
            context.Output.Request(GameVector.Xna(PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State)));
            braking=true;
            reason=CommandReason.InvalidBrake;
        }
        if(context.Docking.Alignment is {} alignment)alignment.StagingAlternative=null;
        // Never soften a curved-ice escape/brake after its final safety check. Otherwise validate
        // the actual slew trajectory and braking tail before advancing it at native update rate.
        bool smooth=!braking && !crossing && !berthRecovery && context.Docking.Alignment==null && context.Route.Progress.Recovery==0 && context.Ice.Count==0 &&
            string.IsNullOrEmpty(context.IceMotion) && !context.IceTraffic.LocalWallsPresent &&
            silent.Mode is not (SilentRouteMode.DetourAbove or SilentRouteMode.DetourBelow or SilentRouteMode.Wait);
        if(smooth && context.SonarProblem==SonarNavigationProblem.None && context.Route.HoldAnchor==null &&
            (context.MissionAnchor==null || !context.Missions.CrewBerth.HasValue) && context.Return==null)
        {
            var original=GameVector.Num(context.Output.Requested);
            var limited=context.BallastHistory.Inflow.LimitFill(original);
            // Preserve the planner's dive unless the changed trajectory and
            // its full stopping tail are clear, including the overhead space.
            if(limited!=original && CommandSmoother.ValidateDetour(snapshot,context.Hull,context.Edges,
                complete,original,limited,ballastRecovery:true,currents:currents)==limited)
            {
                context.Output.Request(GameVector.Xna(limited));
                context.Detail+="; ballast=fill-limited";
                smooth=false;
                reason=CommandReason.BallastLimit;
            }
        }
        context.Smoother.Prepare(snapshot,context.Hull,context.Edges,context.Threats,GameVector.Num(context.Output.Requested),smooth,stopBeforeX,currents);
        context.Output.Request(GameVector.Xna(context.Profiles.ToCommand(context.Smoother.Step(frameSeconds))));
        context.ObservedReason=reason;
        context.Detail+=$"; iceTargets={context.Ice.Count}; profile={context.Profiles.State.Profile}; thrust={context.Profiles.State.Fraction}; policy={context.Profiles.State.Reason}";
    }

    internal static void AdvanceCommand(Context context, float elapsed)
    {
        if (context.Smoother.Running)
            context.Output.Request(GameVector.Xna(context.Profiles.ToCommand(context.Smoother.Step(elapsed))));
    }
}
