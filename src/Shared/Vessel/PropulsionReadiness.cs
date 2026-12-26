using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using System.Diagnostics;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class VesselSystems
{
    internal static PropulsionState PreparePropulsion(Steering terminal, Context context, Submarine vessel, bool missionMode,
        Stopwatch watch, out PhysicsSnapshot snapshot, out XVector standby)
    {
        snapshot = default;
        standby=default;
        context.PowerReadings.BeginCapture();
        var calibration = HelmControl.CalibratedControls(terminal,context.PowerReadings,out string signalLoss);
        if (context.Output.BindCalibration(calibration, signalLoss.Length != 0))
        {
            EmergencyController.InterruptDescent(context);
            PrototypeRuntime.InvalidateMotion(context);
        }
        if(context.Output.CalibrationPaused)
        {
            context.PowerWindow.Interrupt();
            if(context.ControlProblem!=signalLoss)PrototypeRuntime.InvalidateMotion(context);
            context.ControlProblem=signalLoss;
            context.CheckingPower=false;
            context.Detail="Calibration suspended: "+signalLoss;
            return PropulsionState.Unavailable;
        }
        snapshot = PhysicsCapture.CaptureForMotion(terminal, vessel, context.PowerReadings, calibration, context.BallastHistory);
        context.LastPhysics=snapshot;
        // Keep pumping and navigating with the surviving controls. This is a
        // live warning, not a second stop or an instruction to abandon the goal.
        context.UncontrolledDescent=snapshot.Model.CannotArrestDescent(snapshot.State.Velocity.Y);
        if(!context.UncontrolledDescent)context.LandingX=null;
        if (context.PowerReadings.Restored)
            context.PowerWindow.ObserveSupplyRestored(Timing.TotalTime);
        string priorProblem=context.ControlProblem;
        bool wasCheckingPower = context.CheckingPower;
        context.ControlProblem=ControlWiring.Problem(terminal);
        if (!snapshot.Model.CanPredict && calibration == null &&
            !context.Descent.Confirmed && HelmControl.TryStartAutomaticCalibration(terminal,context,vessel,snapshot,context.ControlProblem))
            return PropulsionState.Calibrating;
        if (!snapshot.Model.CanPredict && calibration == null &&
            HelmControl.RequiresReanalysis(terminal))
            context.ControlProblem = "ТРЕБУЕТСЯ ПОВТОРНЫЙ АНАЛИЗ";
        bool awaitingCalibration=calibration==null && !snapshot.Model.CanPredict &&
            (context.ControlProblem==ControlReadiness.CalibrationRequired || ControlReadiness.IsUnsupportedScheme(context.ControlProblem));
        if(awaitingCalibration && HelmControl.AutomaticCalibrationNotice(terminal) is {} notice)
            context.ControlProblem=notice;
        context.CheckingPower = false;
        // A powered subset can produce a valid motion model while the water
        // in an unpowered tank puts neutral buoyancy outside its control range.
        bool partialPower=snapshot.Model.CanPredict && context.ControlProblem==ControlReadiness.BallastPower;
        bool lostDepth=context.ControlProblem==ControlReadiness.InsufficientDepth;
        // The coverage check above already distinguishes a cold tank that
        // could restore lift from flooding that would overwhelm every tank.
        // In the latter case the surviving controls still own the descent.
        bool falling=lostDepth && context.UncontrolledDescent && snapshot.State.IsFinite;
        if(!snapshot.Model.CanPredict || (lostDepth && !falling) || partialPower)
        {
            context.PowerWindow.Interrupt();
            string problem = context.ControlProblem;
            bool engine = problem is ControlReadiness.EnginePower or ControlReadiness.EngineAndBallastPower;
            bool ballast = problem is ControlReadiness.BallastPower or ControlReadiness.EngineAndBallastPower;
            var command = PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State);
            float limit=Mod.Settings.Options.Profile==FlightProfile.Full?100:
                Mod.Settings.Options.Profile==FlightProfile.Cruise||context.Profiles.State.SilentBattle?75:20;
            PrototypeRuntime.InvalidateMotion(context);
            if (engine || ballast)
            {
                if (!context.PowerHold)
                    context.PropulsionInterruption = (Timing.TotalTime, snapshot.State.Position);
                context.PowerHold=true;
                if(!context.Descent.Confirmed)
                    command=HoldForPropulsionPower(context,vessel,snapshot,command,engine,ballast);
                if (context.SonarProblem == SonarNavigationProblem.None)
                {
                    double now = Timing.TotalTime;
                    if (context.PowerWindow.CanProbe(now))
                    {
                        command = AddStartupLoad(terminal, context, vessel, snapshot, command, engine, ballast, out var probe);
                        context.PowerWindow.Pending=probe;
                    }
                }
                else if(!context.Descent.Confirmed)context.ControlProblem = "";
            }
            command.X = HelmPowerBudget.Standby(command.X,limit,context.PowerReadings.HelmPowerFraction);
            // The profile limits requested thrust. A learned neutral is already
            // in wire units: clipping its offset can turn a stop into reverse.
            if(awaitingCalibration)
                command=HelmControl.CalibrationStandby(terminal,command);
            standby=GameVector.Xna(command);
            // This measurement precedes the final encoder. Only Commit can
            // confirm that a pulse was actually emitted.
            var pending=context.PowerWindow.Pending;
            context.Detail = (pending!=StartupProbe.None ? $"Power probe requested ({pending}): " : "Unavailable: ") +
                problem + "; " + ControlWiring.Detail(terminal)+$"; helmPower={context.PowerReadings.HelmPowerFraction}; command={standby}";
            watch.Stop();
            if(PrototypeDiagnostics.Due(terminal))PrototypeDiagnostics.Sample(terminal,pending!=StartupProbe.None?"CheckingPropulsionPower":"ControlUnavailable",0,watch.Elapsed.TotalMilliseconds,
                context.Detail+$"; ballast={snapshot.Model.BallastVolume}; pump={snapshot.Model.PumpFlowPerSecond}; force={snapshot.Model.HorizontalForce}");
            return engine || ballast ? PropulsionState.NoPower : PropulsionState.Unavailable;
        }
        bool reuseRoute = false;
        if(context.PowerHold)
        {
            // A demand-fed branch can dip below minimum voltage as engine load
            // changes. Restarting a stationary route calculation removes that
            // load, which can otherwise repeat the same cold start indefinitely.
            reuseRoute = StartupPowerWindow.BriefInterruption(context.PropulsionInterruption,
                    Timing.TotalTime,snapshot.State.Position) &&
                (context.Route.GeometryPath != null || context.Route.GeometryJob != null) &&
                context.Docking.Alignment == null && context.Route.HoldAnchor == null && context.MissionAnchor == null;
            // Resume the outpost approach locally when the ship is still beside its
            // intended ports. AlignPorts will select the pair again and check the corridor.
            bool resumeDock = !missionMode && context.Docking.Alignment is {Valid:true} dock &&
                dock.Target.Item.Submarine == Level.Loaded.EndOutpost && dock.Own.Item.Submarine == vessel &&
                NVector.Distance(snapshot.State.Position, dock.Geometry.Staging) <=
                    Math.Max(20, context.Hull.Length == 0 ? 0 : context.Hull.Max(p=>p.Length()) + 10);
            // A brief outage at the established arrival point must not turn a
            // settled hold back into a transit. KeepPosition rechecks the hull.
            NVector? arrival=!missionMode && context.Return==null && context.Docking.Alignment==null &&
                context.Route.HoldAnchor is {} hold && NVector.DistanceSquared(snapshot.State.Position,hold)<4
                ?hold:null;
            context.PowerHold=false;
            context.PropulsionInterruption = null;
            context.PowerHoldAnchor = null;
            if (!reuseRoute) PrototypeRuntime.ResetNavigationCore(context,false,retainObservation:true);
            if(resumeDock || arrival.HasValue)context.Route.SetArrivalPoint(resumeDock?snapshot.State.Position:arrival);
            ManeuverController.RefreshSonarGate(terminal,context);
        }
        if (calibration is { PendingValidation: true })
        {
            context.PowerWindow.Interrupt();
            context.ControlProblem = "ПРОВЕРКА СОХРАНЁННОЙ КАЛИБРОВКИ";
            context.Detail = "Checking stored actuator calibration";
            return PropulsionState.Unavailable;
        }
        context.PowerWindow.ObserveReady(Timing.TotalTime);
        if(priorProblem.Length>0 && !wasCheckingPower && !reuseRoute){context.Route.InvalidateTransitPath();context.UntilPlan=0;}
        return PropulsionState.Ready;
    }

    internal static void ResetStartupPower(Context c,bool preservePower)
    {
        c.PropulsionInterruption = null;
        if(c.CheckingPower)c.Output.ClearCommand();
        c.CheckingPower = false;
        if(preservePower)c.PowerWindow.Interrupt();
        else c.PowerWindow.Reset();
    }
}
