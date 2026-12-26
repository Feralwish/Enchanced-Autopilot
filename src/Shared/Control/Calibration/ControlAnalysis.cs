using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static class HelmControl
{
    internal static bool ControlAnalysisAvailable => true;

    private static uint nextStudyId;
    private static uint NewStudyId() => nextStudyId==uint.MaxValue ? nextStudyId=1 : ++nextStudyId;
    private sealed record DockingChange(CalibrationWiring Original,bool Blocked);
    private sealed class ControlStudy
    {
        internal uint Id=NewStudyId();
        internal required Submarine Vessel;
        internal required CalibrationOwner? Owner;
        internal required HashSet<Submarine> Connected;
        internal required int WiringRevision;
        internal bool Suspended;
        internal ControlPaths? Paths;
        internal ControlCoverage? Coverage;
        internal bool Reserve;
        internal CalibrationWiring? Wiring;
        internal CalibrationRecovery? Recovery;
        internal DriveProfileRecovery? DriveProfile;
        internal DockingChange? Docking;
        internal double NextWiringCheck;
        internal required ControlAnalysisReport Report;
        internal string[]? Evidence;
        internal PhysicsSnapshot? LastTrialReading;
        internal Character? Operator;
        internal bool Automatic;
        internal AutomaticCalibrationRetry Retry=new();
        internal NVector? Standby;
        internal CalibrationOrder? Order;
        internal double PhaseStart;
        internal double NextCheck;
        internal NVector PhaseOrigin;
        internal byte PhaseIndex;
        internal float PhaseWater;
        internal XVector Command;
        internal Context? Safety;
        internal bool DeliveryObserved;
        internal bool ResponseObserved;
        internal bool ExtendedPulse;
        internal bool ExtendedVerification;
        internal CalibrationStop? Stop;
        internal ControlCalibrationTrial? Trial;
        internal ControlCalibration? Calibration;
        internal ControlStudy? Previous;
    }

    private const float Pulse = 24;
    private const double PulseSeconds = 1.25;
    private const float Clearance = 6;
    private const float DriftPreviewSeconds = 3;
    private static readonly NVector[] TrialDirections = {new(1,1),new(1,-1),new(-1,1),new(-1,-1)};
    private static readonly Dictionary<Steering,ControlStudy> ControlStudies = new();
    internal static bool RequiresReanalysis(Steering terminal) =>
        ControlStudies.TryGetValue(terminal, out var study) &&
        study.Report is { State: ControlAnalysisState.Stale, Diagnostic: true };
    private sealed record RestoreCheck(Submarine Vessel,CalibrationOwner Owner,CalibrationWiring Wiring,
        int Revision,int SignalRevision,double RetryAt,double ReadAfter,bool ReadBlocked);
    private static readonly Dictionary<Steering,RestoreCheck> RestoreAttempted = new();

    // Diagnostic reads must not start a trial, refresh a graph or end an existing study.
    internal static (XVector Command,PhysicsSnapshot? Reading)? InspectTrial(Steering helm)
    {
        if(!ControlStudies.TryGetValue(helm,out var study) || study.Vessel!=helm.ControlledSub ||
            study.Report.State!=ControlAnalysisState.Testing)return null;
        return (study.Command,study.LastTrialReading);
    }

    internal static IEnumerable<string> InspectEvidence(Steering helm) =>
        PrototypeRuntime.IsCurrentLevel && ControlStudies.TryGetValue(helm,out var study) &&
        study.Vessel==helm.ControlledSub && study.Report.State!=ControlAnalysisState.Testing
            ? study.Evidence??[] : [];

    internal static ControlAnalysisReport? InspectStudy(Steering helm)
    {
        if(!PrototypeRuntime.IsCurrentLevel || !ControlStudies.TryGetValue(helm,out var study) ||
           study.Vessel!=helm.ControlledSub)return null;
        return study.Report.Present(study.Id,study.Suspended,study.Reserve || study.Coverage?.Reduced==true);
    }

    internal static ControlAnalysisReport ReadControlAnalysis(Steering helm)
    {
        if (!PrototypeRuntime.IsAuthority) return ControlAnalysisNetwork.Read(helm);
        PrototypeRuntime.EnsureContext();
        if (GetControlStudy(helm) is not { } study)
        {
            if(helm.ControlledSub is not {} vessel || Level.Loaded==null || !AutopilotScope.Allows(helm))
                return new(ControlAnalysisState.None,0,false,false,"","");
            return ControlAnalysisReport.FromWiring(ControlPaths.Capture(helm,OwnedControlVessels(vessel)));
        }
        if(study.Report.State==ControlAnalysisState.Stale)return study.Report with { StudyId=study.Id };
        string change=AnalysisChange(helm,study);
        if(change.Length!=0)EndStudy(helm,study,ControlAnalysisState.Stale,change);
        return study.Report.Present(study.Id,study.Suspended,study.Reserve || study.Coverage?.Reduced==true);
    }

    private static string AnalysisChange(Steering helm,ControlStudy study)
    {
        if(helm.ControlledSub!=study.Vessel || !AutopilotScope.Allows(helm) ||
            study.Owner!=CalibrationOwner.Capture(study.Vessel))return "AnalysisVesselChanged";
        var connected=OwnedControlVessels(study.Vessel);
        bool dockingChanged=!study.Connected.SetEquals(connected);
        // Never mix measurements from two installations during a trial.
        if(dockingChanged)
        {
            if(study.Calibration==null || study.Report.State!=ControlAnalysisState.Calibrated)
                return "AnalysisDockingChanged";
            // Refresh the existing routes, preserving signal history when
            // an independent craft leaves without changing any control pins.
            ControlWiring.Recipients(helm,ControlPaths.Drive,out _);
            ControlWiring.Recipients(helm,ControlPaths.Depth,out _);
        }
        else ControlWiring.Survey(helm);
        if(study.Report.State==ControlAnalysisState.Testing && study.Paths is {} tested &&
            !tested.Matches(helm,study.Connected))return "AnalysisWiringChanged";
        int revision=ControlWiring.TopologyRevision(helm);
        double now=Timing.TotalTime;
        var known=study.Wiring;
        if(!dockingChanged && revision==study.WiringRevision)
        {
            if(known==null || now<study.NextWiringCheck)return "";
            study.NextWiringCheck=now+3;
            if(known.Unchanged())return "";
        }
        if(known==null)return "AnalysisWiringChanged";
        var current=new CalibrationWiring(helm,connected);
        if(dockingChanged || study.Docking!=null)
        {
            // Keep the full profile while a measured branch is away. Only
            // ControlCoverage may select the applicable, still reachable pins.
            var original=study.Docking?.Original ?? known;
            if(original.SameControls(current))study.Docking=null;
            else
            {
                bool lostMeasured=study.Paths?.Pins.Any(pin=>!connected.Contains(pin.Item.Submarine))==true;
                bool reduced=lostMeasured && original.IsReduction(helm,current);
                study.Docking=new(original,!reduced);
                if(!reduced)study.Suspended=true;
            }
        }
        else if(!known.SameControls(current))return "AnalysisWiringChanged";
        study.Connected=connected;
        study.WiringRevision=revision;
        study.NextWiringCheck=now+3;
        study.Wiring=current;
        return "";
    }

    internal static bool ControlAnalysisRequest(Steering helm,ControlAnalysisAction action,Character? actor)
    {
        if(!ControlAnalysisAvailable && action is not (ControlAnalysisAction.Cancel or ControlAnalysisAction.Read))return false;
        if(!PrototypeRuntime.IsAuthority)return ControlAnalysisNetwork.Send(helm,action);
        PrototypeRuntime.EnsureContext();
        if(!Mod.Active || Level.Loaded==null || !AutopilotScope.Allows(helm) || helm.ControlledSub is not {} vessel ||
           !CanOperate(helm,actor))return false;
        var study = GetControlStudy(helm);
        if(action==ControlAnalysisAction.Cancel)
        {
            if(study==null || study.Operator!=actor || study.Report.State!=ControlAnalysisState.Testing)return false;
            EndStudy(helm,study,ControlAnalysisState.Interrupted);
            return true;
        }
        if(!Mod.Settings.ImmersiveCalibration)return false;
        if(action==ControlAnalysisAction.Analyze)
        {
            if(study?.Report.State==ControlAnalysisState.Testing)return false;
            if(study?.Calibration != null && AnalysisChange(helm,study).Length==0)return true;
            AnalyzeControls(helm,vessel);
            return true;
        }
        if(action==ControlAnalysisAction.AnalyzeAndVerify)
        {
            if(study?.Report.State==ControlAnalysisState.Testing)return false;
            var prior=study?.Calibration!=null && AnalysisChange(helm,study).Length==0 ? study : null;
            study=AnalyzeControls(helm,vessel);
            study.Previous=prior;
        }
        else if(action==ControlAnalysisAction.Open)
        {
            // Opening the page is read-only. Only a deliberate action may move the vessel.
            return true;
        }
        else if(action!=ControlAnalysisAction.Verify)return false;
        if(study==null ||
            study.Report.State is not (ControlAnalysisState.Ready or ControlAnalysisState.Verified or
                ControlAnalysisState.Unsafe or ControlAnalysisState.Interrupted or ControlAnalysisState.Failed or
                ControlAnalysisState.Incompatible or ControlAnalysisState.Calibrated))return false;
        string change=AnalysisChange(helm,study);
        if(change.Length!=0){EndStudy(helm,study,ControlAnalysisState.Stale,change);return false;}
        return BeginControlTrial(helm,study,actor,PhysicsCapture.Capture(helm,vessel),false,
            engageHold:action==ControlAnalysisAction.AnalyzeAndVerify);
    }

    private static ControlStudy AnalyzeControls(Steering helm,Submarine vessel)
    {
        ControlWiring.Recheck(helm);
        PhysicsCapture.Capture(helm,vessel);
        string reason=ControlWiring.Problem(helm);
        var connected = OwnedControlVessels(vessel);
        var paths=ControlPaths.Capture(helm,connected);
        var wiring=ControlAnalysisReport.FromWiring(paths);
        bool compatible=wiring.AnalysisNotRequired;
        string issue=ControlWiring.FirstIssue(helm,!wiring.Drive || ControlWiring.NeedsCalibration(helm,"velocity_x_out",connected)
            ?"velocity_x_out":"velocity_y_out");
        if(wiring.Drive && !wiring.Ballast &&
           ControlWiring.PotentialRecipients(helm,"velocity_y_out").Any(c=>c.Name=="set_speed" && c.Item.GetComponent<Pump>()!=null))
            issue="AnalysisPumpSpeed";
        return ControlStudies[helm]=new ControlStudy
        {
            Vessel=vessel,Owner=CalibrationOwner.Capture(vessel),Connected=connected,Paths=paths,
            WiringRevision=ControlWiring.TopologyRevision(helm),
            Report=wiring with {State=compatible?ControlAnalysisState.Ready:ControlAnalysisState.Incompatible,
                Reason=reason,Detail=compatible?"":issue,WiringIssues=compatible?"":ControlWiring.AnalysisIssues(helm)}
        };
    }

    // Called only when the operator explicitly requests a hold.
    // No controls are driven here. Starting still requires all normal checks.
    internal static void RearmAutomaticCalibration(Steering helm)
    {
        if(!PrototypeRuntime.IsAuthority || Mod.Settings.ImmersiveCalibration ||
            !ControlStudies.TryGetValue(helm,out var study) || study.Vessel!=helm.ControlledSub ||
            study.Report is not {State:ControlAnalysisState.Failed,Diagnostic:true} || study.Paths==null)return;
        study.Retry.Rearm(study.Paths.Pins,Timing.TotalTime);
    }

    internal static string? AutomaticCalibrationNotice(Steering helm)
    {
        if(!PrototypeRuntime.IsAuthority || Mod.Settings.ImmersiveCalibration || !ControlStudies.TryGetValue(helm,out var study) ||
           study.Vessel!=helm.ControlledSub || !study.Report.Diagnostic)
            return null;
        if(study.Report.State==ControlAnalysisState.Unsafe)
            return ControlReadiness.BlockedCalibration(study.Report.Detail);
        if(study.Report.State!=ControlAnalysisState.Failed)return null;
        if(study.Retry.Exhausted)return ControlReadiness.CalibrationRetry;
        return study.Retry.WaitingForStability(Timing.TotalTime)?ControlReadiness.CalibrationSettling:null;
    }

    internal static NVector CalibrationStandby(Steering helm,NVector fallback)
    {
        if(!ControlStudies.TryGetValue(helm,out var study) || study.Standby is not {} neutral ||
            study.Report.State==ControlAnalysisState.Stale || study.Paths?.Matches(helm,study.Connected)!=true)return fallback;
        var change=AnalysisChange(helm,study);
        if(change.Length==0)return neutral;
        EndStudy(helm,study,ControlAnalysisState.Stale,change);
        return fallback;
    }

    internal static bool TryStartAutomaticCalibration(Steering helm,Context context,Submarine vessel,
        PhysicsSnapshot snapshot,string problem)
    {
        if(!ControlAnalysisAvailable || Mod.Settings.ImmersiveCalibration || context.EmergencyStopped || context.Docking.Alignment!=null ||
           context.SonarProblem!=SonarNavigationProblem.None || !CanDriveTrial(helm,null,true) ||
           Timing.TotalTime<context.NextAutomaticCalibration ||
           problem is ControlReadiness.EnginePower or ControlReadiness.BallastPower or ControlReadiness.EngineAndBallastPower)
            return false;
        context.NextAutomaticCalibration=Timing.TotalTime+AutomaticCalibrationRetry.PollSeconds;
        if(PrototypeRuntime.MissionSelected(helm))
        {
            context.Missions.Update(helm,vessel);
            if(context.Missions.WaitingForSelection ||
               context.Missions.Current is {AwaitingConfirmation:true} or {ConditionsMet:true} or {IsDelivery:false,PositionWorld:null})
                return false;
        }
        ControlStudies.TryGetValue(helm,out var study);
        if(study==null || study.Report.State==ControlAnalysisState.Stale || AnalysisChange(helm,study).Length!=0 ||
            study.Suspended || problem==ControlReadiness.CalibrationRequired && !study.Report.Diagnostic ||
            study.Paths is {} paths && !paths.Matches(helm,study.Connected))
        {
            // Docking or a parameter edit can precede the periodic lookup.
            // Give the original circuit its saved profile before replacing
            // the failed study with another automatic motion trial.
            if(study?.Recovery!=null && GetControlStudy(helm,checkNow:true)?.Calibration!=null)return false;
            var prior=study is {Suspended:true,Calibration:not null}?study:null;
            study=AnalyzeControls(helm,vessel);
            study.Previous=prior;
        }
        if(!study.Report.Diagnostic || study.Report.State==ControlAnalysisState.Testing ||
            !study.Retry.Ready(study.Report.State==ControlAnalysisState.Failed,Timing.TotalTime,snapshot.State.Velocity))
            return false;
        if(!BeginControlTrial(helm,study,null,snapshot,true))return false;
        study.Retry.Started();
        PrototypeRuntime.InvalidateMotion(context);
        context.ControlProblem="";
        DriveControlTrial(helm);
        return true;
    }

    private static bool BeginControlTrial(Steering helm,ControlStudy study,Character? actor,PhysicsSnapshot snapshot,bool automatic,
        bool engageHold=false)
    {
        var vessel=study.Vessel;
        foreach(var pair in ControlStudies.ToArray())
        {
            if(pair.Value.Vessel!=vessel || pair.Value.Report.State!=ControlAnalysisState.Testing)continue;
            CheckControlTrialOwner(pair.Key);
            if(RunningControlTrial(pair.Key))return false;
        }
        var safety=new Context();
        var paths=ControlPaths.Capture(helm,study.Connected);
        string blocked="";
        if(!helm.HasPower)blocked="AnalysisTrialNoPower";
        else if(!automatic && !engageHold && (!helm.AutoPilot || !helm.MaintainPos))blocked="AnalysisTrialHoldRequired";
        else if(!(engageHold ? CanAccessTrialControls(helm) && CanOperateManualTrial(helm,actor) :
            CanDriveTrial(helm,actor,automatic)))blocked="AnalysisTrialControlLost";
        else if(HasIneligibleDocking(study))blocked="AnalysisTrialDocked";
        else if(!paths.HasDrive || !paths.HasDepth)
        {
            blocked=HasBlockedControl(helm,study.Connected)?"Control.RelayClosed":"AnalysisSignalMissing";
            if(paths.HasDrive && !paths.HasDepth && blocked=="AnalysisSignalMissing")
            {
                var cascade=ControlWiring.SecondaryBallast(helm).Take(12).ToArray();
                if(cascade.Length!=0)
                {
                    blocked="AnalysisSecondaryBallast";
                    study.Evidence=cascade.Select(pair=>FormattableString.Invariant(
                        $"secondaryHelm={pair.Controller.Item.ID} neutral={pair.Controller.NeutralBallastLevel:0.####} auto={pair.Controller.AutoPilot} powered={pair.Controller.HasPower} pump={pair.Pump.Item.ID} target={pair.Pump.Item.GetComponent<Pump>()?.TargetLevel:0.##}")).ToArray();
                }
            }
        }
        else if(!study.Report.Diagnostic && (!study.Report.Drive || !study.Report.Ballast))blocked="AnalysisSignalMissing";
        else if(!TrialAreaClear(helm,safety,vessel,snapshot,study.Report.Diagnostic))blocked="AnalysisRequireClearWater";
        if(blocked.Length>0)
        {
            if(!RestorePrevious(helm,study,blocked))
            {
                study.Report=study.Report with{State=ControlAnalysisState.Unsafe,Detail=blocked};
                WatchRecovery(helm,study);
            }
            return false;
        }
        var receiver=ControlWiring.DepthController(helm);
        if(receiver!=null && !new DepthLoop(receiver,receiver.NeutralBallastLevel,0).Live)
        {
            if(!RestorePrevious(helm,study,"AnalysisSecondaryBallast"))
                study.Report=study.Report with{State=ControlAnalysisState.Unsafe,Detail="AnalysisSecondaryBallast"};
            return false;
        }
        var trial=study.Report.Diagnostic ? new ControlCalibrationTrial(vessel,study.Connected,
            paths.Pins,
            ControlWiring.ValveControls(helm,study.Connected),receiver?.NeutralBallastLevel??helm.NeutralBallastLevel,
            ControlWiring.SpeedRegulatedEngines(helm,study.Connected),ControlWiring.FeedbackEngines(helm,study.Connected),paths,receiver,helm) : null;
        if(trial is {HasActuators:false})
        {
            if(!RestorePrevious(helm,study,"AnalysisSignalMissing"))
            {
                study.Report=study.Report with{State=ControlAnalysisState.Failed,Detail="AnalysisSignalMissing"};
                WatchRecovery(helm,study);
            }
            return false;
        }
        study.Docking=null;
        study.Wiring=trial==null?null:new CalibrationWiring(helm,study.Connected);
        study.Paths=paths;
        study.Coverage=null;
        study.Reserve=false;
        study.Suspended=false;
        study.NextWiringCheck=Timing.TotalTime+3;
        if(!automatic)
        {
            if(!PrototypeRuntime.ClaimNavigation(helm))
            {
                if(!RestorePrevious(helm,study,"AnalysisTrialControlLost"))
                    study.Report=study.Report with {State=ControlAnalysisState.Interrupted,Detail="AnalysisTrialControlLost"};
                return false;
            }
            helm.user=actor;
            if(engageHold && (!helm.AutoPilot || !helm.MaintainPos))
            {
                helm.AutoPilot=true;
                helm.SetMaintainPosition();
                helm.PosToMaintain=vessel.WorldPosition;
                NativeHelm.Stop(helm);
                helm.unsentChanges=true;
            }
        }
        study.Id=NewStudyId();
        study.Recovery=null;
        study.Evidence=null;
        study.Automatic=automatic;
        study.Standby=null;
        study.Order=automatic?CurrentCalibrationOrder(helm,vessel):null;
        study.Operator=actor;
        study.Safety=safety;
        study.PhaseStart=study.NextCheck=Timing.TotalTimeUnpaused;
        study.LastTrialReading=snapshot;
        study.PhaseOrigin=snapshot.State.Position;
        study.DeliveryObserved=study.ResponseObserved=false;
        study.ExtendedPulse=false;
        study.ExtendedVerification=false;
        study.Stop=null;
        study.PhaseIndex=0;
        study.Calibration = null;
        study.Trial = trial;
        study.Command = study.Trial?.Command ?? new(Pulse,0);
        study.Report=study.Report with{State=ControlAnalysisState.Testing,Step=study.Trial?.DisplayStep??0,
            Reason=study.Report.Diagnostic?study.Report.Reason:"",Detail=""};
        return true;
    }

    internal static bool CanOperate(Steering helm,Character? actor) =>
        actor is {Removed:false,IsDead:false,IsIncapacitated:false} &&
        (actor.SelectedItem==helm.Item || actor.SelectedSecondaryItem==helm.Item);

    private static bool CanAccessTrialControls(Steering helm) =>
        helm.HasPower && helm.IsActive && helm.Item.Condition>0 &&
#if CLIENT
        !helm.DisableControls &&
#endif
        !helm.navigateTactically && helm.AIRamTimer<=0 && helm.lastReceivedSteeringSignalTime<Timing.TotalTime-1;

    private static bool CanOperateManualTrial(Steering helm,Character? actor) =>
        Mod.Settings.ImmersiveCalibration && CanOperate(helm,actor) &&
        (helm.user==actor || !CanOperate(helm,helm.user));

    private static bool CanDriveTrial(Steering helm,Character? actor,bool automatic) =>
        helm.AutoPilot && CanAccessTrialControls(helm) &&
        (automatic
            ? !Mod.Settings.ImmersiveCalibration && PrototypeRuntime.Selected(helm) &&
              helm.ControlledSub is {} vessel && PrototypeRuntime.TryContext(vessel,out var context) &&
              context.Owner==helm && !context.EmergencyStopped && ManeuverController.ReadSonarProblem(helm,context)==SonarNavigationProblem.None
            : helm.MaintainPos && CanOperateManualTrial(helm,actor));

    private static HashSet<Submarine> OwnedControlVessels(Submarine vessel) =>
        vessel.GetConnectedSubs().Where(sub=>AutopilotScope.SameFleet(vessel,sub)).Append(vessel).ToHashSet();

    private static bool HasBlockedControl(Steering helm,HashSet<Submarine> owned)=>
        ControlWiring.TemporarilyUnavailableRecipients(helm,"velocity_x_out").Any(c=>owned.Contains(c.Item.Submarine)) ||
        ControlWiring.TemporarilyUnavailableRecipients(helm,"velocity_y_out").Any(c=>owned.Contains(c.Item.Submarine));

    private static bool HasIneligibleDocking(ControlStudy study) =>
        study.Vessel.GetConnectedSubs().Append(study.Vessel)
            .Any(v=>!AutopilotScope.SameFleet(study.Vessel,v) || v.PhysicsBody?.BodyType!=BodyType.Dynamic);

    private static bool CanCheckResponse(PhysicsModel model, string reason)
    {
        if (model.CanPredict) return true;
        if (reason is not (ControlReadiness.EnginePower or ControlReadiness.BallastPower or ControlReadiness.EngineAndBallastPower))
            return false;
        // Validate the remaining physical inputs. Actual response is measured on the
        // real equipment during each pulse, including on branches that are idle now.
        return (model with
        {
            HorizontalForce = Math.Max(1, model.HorizontalForce),
            PumpFlowPerSecond = Math.Max(1, model.PumpFlowPerSecond)
        }).CanPredict;
    }

    private static bool TrialAreaClear(Steering helm,Context safety,Submarine vessel,PhysicsSnapshot snapshot,bool diagnostic)
    {
        if (!snapshot.State.IsFinite || (diagnostic
            ? !float.IsFinite(snapshot.Model.Mass) || snapshot.Model.Mass <= 0 ||
              !float.IsFinite(snapshot.Model.TotalHullVolume) || snapshot.Model.TotalHullVolume <= 0 ||
              !float.IsFinite(snapshot.Model.NeutralBallastLevel) || snapshot.Model.NeutralBallastLevel is < 0 or > 1
            : !CanCheckResponse(snapshot.Model,ControlWiring.Problem(helm)))) return false;
        VesselSystems.UpdateHull(safety,vessel);
        safety.ObstaclesCaptured=false;
        if(safety.Hull.Length<3 || !WorldSurvey.CollectObstacles(safety,vessel,snapshot.State,snapshot.Model) || safety.Threats.Count>0)return false;
        NVector position=snapshot.State.Position;
        NVector drift=snapshot.State.Velocity*DriftPreviewSeconds;
        NVector projected=position+drift;
        float diverRadius=safety.Hull.Max(p=>p.Length())+Clearance;
        float driftSquared=drift.LengthSquared();
        foreach(var character in Character.CharacterList)
        {
            if(character is not {Removed:false,IsDead:false,IsHuman:true,CurrentHull:null})continue;
            var diver=GameVector.Num(ConvertUnits.ToSimUnits(character.WorldPosition))-position;
            float fraction=driftSquared>0?Math.Clamp(NVector.Dot(diver,drift)/driftSquared,0,1):0;
            if(NVector.DistanceSquared(diver,drift*fraction)<diverRadius*diverRadius)return false;
        }
        foreach(var edge in safety.Edges)
        {
            if(!GeometrySweep.SafeMotion(safety.Hull,position,projected,edge,0,DriftPreviewSeconds,.75f))return false;
            foreach(var direction in TrialDirections)
            {
                NVector offset=direction*Clearance;
                if(GeometrySweep.Intersects(safety.Hull,position,position+offset,edge,0,0,.75f) ||
                   !GeometrySweep.SafeMotion(safety.Hull,position,projected+offset,edge,0,DriftPreviewSeconds,.75f))
                    return false;
            }
        }
        return true;
    }

    private static CalibrationOrder? CurrentCalibrationOrder(Steering helm,Submarine vessel)
    {
        if(Mod.Settings.ImmersiveCalibration || !PrototypeRuntime.Selected(helm) ||
            !PrototypeRuntime.TryContext(vessel,out var context) || context.Owner!=helm || context.EmergencyStopped)return null;
        return new(helm,helm.LevelStartSelected,helm.LevelStartSelected?context.Missions.Current?.Id:null,
            context.Return?.Carrier);
    }

    internal static void CheckControlTrialOwner(Steering helm)
    {
        if(!PrototypeRuntime.IsAuthority || !ControlStudies.TryGetValue(helm,out var study) ||
           study.Report.State!=ControlAnalysisState.Testing)return;
        if(!helm.Item.Removed && AutopilotScope.Allows(helm) && helm.ControlledSub==study.Vessel &&
            study.Owner==CalibrationOwner.Capture(study.Vessel))
        {
            var current=study.Automatic?CurrentCalibrationOrder(helm,study.Vessel):null;
            if(study.Order==current && CanDriveTrial(helm,study.Operator,study.Automatic))return;
            var interruption=CalibrationOrder.Interruption(study.Order,current,helm.HasPower,
                !study.Automatic && CanOperateManualTrial(helm,study.Operator));
            EndStudy(helm,study,interruption.State,interruption.Detail);
            return;
        }
        EndStudy(helm,study,ControlAnalysisState.Interrupted,"AnalysisTrialControlLost");
    }

    internal static bool RunningControlTrial(Steering helm) => PrototypeRuntime.IsAuthority &&
        ControlStudies.TryGetValue(helm,out var study) && study.Report.State==ControlAnalysisState.Testing;

    internal static bool DriveControlTrial(Steering helm)
    {
        if(!PrototypeRuntime.IsAuthority || !ControlStudies.TryGetValue(helm,out var study))return false;
        if(study.Report.State!=ControlAnalysisState.Testing)
        {
            // Both native position hold and BASU can drive this helm. Read
            // the completed frame before either writer replaces its command.
            if(study.Report.State==ControlAnalysisState.Calibrated && study.Vessel==helm.ControlledSub &&
                !study.Suspended)study.Coverage?.ObserveBrake(Timing.TotalTime);
            return false;
        }
        CheckControlTrialOwner(helm);
        study=ControlStudies[helm];
        if(study.Report.State!=ControlAnalysisState.Testing)return false;
        if(helm.ControlledSub!=study.Vessel)
        {
            EndStudy(helm,study,ControlAnalysisState.Stale,"AnalysisVesselChanged");
            return false;
        }
        double now=Timing.TotalTimeUnpaused;
        if(study.Trial is {DepthAvailable:false})
        {
            EndStudy(helm,study,ControlAnalysisState.Interrupted,"AnalysisSecondaryBallast");
            return false;
        }
        if(now<study.NextCheck && study.Trial is {} pendingTrial)
        {
            pendingTrial.ObserveValves(now);
            if(pendingTrial.DirectionChanged)
            {
                EndStudy(helm,study,ControlAnalysisState.Failed,pendingTrial.FailureDetail("AnalysisDriveDirectionChanged"));
                return false;
            }
        }
        if(now>=study.NextCheck)
        {
            study.NextCheck=now+.15;
            var snapshot=PhysicsCapture.CaptureTrial(helm,study.Vessel,study.Trial?.TrialLevelInputs);
            study.LastTrialReading=snapshot;
            string change=AnalysisChange(helm,study);
            if(change.Length!=0)
            {
                EndStudy(helm,study,ControlAnalysisState.Stale,change);
                return false;
            }
            if(HasIneligibleDocking(study) || !TrialAreaClear(helm,study.Safety!,study.Vessel,snapshot,study.Report.Diagnostic))
            {
                EndStudy(helm,study,ControlAnalysisState.Interrupted,"AnalysisTrialAreaChanged");
                return false;
            }
            if(study.Trial is {} moving && (study.Stop!=null || moving.Extended) &&
                moving.MotionProblem() is {} issue)
            {
                EndStudy(helm,study,ControlAnalysisState.Failed,issue);
                return false;
            }
            if(study.Stop is {} stop)
            {
                if(stop.Observe(snapshot.State.Velocity,now))
                {
                    study.Stop=null;
                    return study.Trial is {} pending
                        ? AdvanceCalibration(helm,study,pending,snapshot,now)
                        : AdvanceResponseTrial(helm,study,snapshot,now);
                }
                if(stop.Expired(now))
                {
                    EndStudy(helm,study,ControlAnalysisState.Failed,"AnalysisStopFailed");
                    return false;
                }
                return BrakeBetweenPhases(helm,study,snapshot,now);
            }
            var position=snapshot.State.Position;
            var direction=study.Trial?.TravelDirection(study.Command)??study.Command;
            var displacement=position-study.PhaseOrigin;
            if(study.Trial is {Extended:true} && CalibrationSampleWindow.OppositeTravel(direction,displacement))
            {
                EndStudy(helm,study,ControlAnalysisState.Failed,"AnalysisTrialNoTravel");
                return false;
            }
            bool travelConfirmed=CalibrationSampleWindow.ReachedTravel(direction,displacement);
            if (study.Trial is { } trial)
                return SampleCalibration(helm,study,trial,snapshot,now,travelConfirmed,displacement.LengthSquared());
            double phaseTime=now-study.PhaseStart;
            if(phaseTime>=.25)ObserveTrial(helm,study,snapshot);
            if(!study.ResponseObserved && phaseTime>=StartupPowerWindow.CheckSeconds)
            {
                string problem=ControlWiring.Problem(helm);
                string requiredPower=study.Report.Step<2 ? ControlReadiness.EnginePower : ControlReadiness.BallastPower;
                if(problem==requiredPower || problem==ControlReadiness.EngineAndBallastPower)
                {
                    EndStudy(helm,study,ControlAnalysisState.Failed,"AnalysisActuatorNoPower");
                    return false;
                }
            }
            if(!study.ResponseObserved && phaseTime>=PulseSeconds)
            {
                study.ExtendedPulse=study.ExtendedVerification=true;
                study.Report=study.Report with { Detail="AnalysisExtendedResponseCheck" };
            }
            bool verified=study.ResponseObserved && (!study.ExtendedPulse || travelConfirmed);
            if(study.ExtendedPulse && !verified && phaseTime>=CalibrationSampleWindow.TravelLimit)
            {
                EndStudy(helm,study,ControlAnalysisState.Failed,study.ResponseObserved?"AnalysisTrialNoTravel":
                    study.DeliveryObserved?"AnalysisActuatorUnresponsive":"AnalysisSignalMissing");
                return false;
            }
            if(verified && phaseTime>=PulseSeconds)
            {
                if(study.ExtendedVerification)return BrakeBetweenPhases(helm,study,snapshot,now);
                return AdvanceResponseTrial(helm,study,snapshot,now);
            }
        }
        HelmOutput.SendTrial(helm,study.Vessel,study.Automatic,study.Command);
        return true;
    }

    private static bool StartTrialBraking(Steering helm,ControlStudy study,PhysicsSnapshot snapshot,double now)
    {
        // The last survey snapshot predates the proof of indirect level inputs.
        if(study.Trial?.TrialLevelInputs is {} levels)
        {
            snapshot=PhysicsCapture.CaptureTrial(helm,study.Vessel,levels);
            study.LastTrialReading=snapshot;
        }
        return BrakeBetweenPhases(helm,study,snapshot,now);
    }

    private static bool BrakeBetweenPhases(Steering helm, ControlStudy study, PhysicsSnapshot snapshot, double now)
    {
        study.Stop ??= new(now);
        study.Report=study.Report with { Detail="AnalysisStoppingBetweenPhases" };
        study.Command=GameVector.Xna(study.Trial?.Brake(snapshot.Model,snapshot.State) ??
            CalibrationStop.Command(snapshot.Model,snapshot.State));
        HelmOutput.SendTrial(helm,study.Vessel,study.Automatic,study.Command);
        return true;
    }

    private static bool AdvanceResponseTrial(Steering helm,ControlStudy study,PhysicsSnapshot snapshot,double now)
    {
        byte next=++study.PhaseIndex;
        if(next==4)
        {
            EndStudy(helm,study,ControlAnalysisState.Verified);
            return false;
        }
        SetTrialPhase(study,snapshot,next);
        study.Report=study.Report with { Detail="" };
        study.PhaseStart=now;
        study.PhaseOrigin=snapshot.State.Position;
        study.DeliveryObserved=study.ResponseObserved=study.ExtendedPulse=false;
        HelmOutput.SendTrial(helm,study.Vessel,study.Automatic,study.Command);
        return true;
    }

    private static bool SampleCalibration(Steering helm, ControlStudy study, ControlCalibrationTrial trial,
        PhysicsSnapshot snapshot,double now,bool travelConfirmed,float distanceSquared)
    {
        double phaseTime = now - study.PhaseStart;
        if (trial.Sample(phaseTime,travelConfirmed,now,snapshot.State.Velocity.X,snapshot.State.Velocity.Y))
        {
            // A zero helm command can still drive a lift motor off neutral.
            if(trial.LastSampleExtended)return BrakeBetweenPhases(helm,study,snapshot,now);
            return AdvanceCalibration(helm,study,trial,snapshot,now);
        }
        else if (trial.DirectionChanged || phaseTime >= trial.PhaseLimit ||
            !trial.Extended && trial.WaitingForTurn && phaseTime>=CalibrationSampleWindow.StandardLimit &&
            distanceSquared>=CalibrationSampleWindow.TravelMetres*CalibrationSampleWindow.TravelMetres)
        {
            if(TryReserve(helm,study,trial))return false;
            if (trial.PrepareExtendedPass()) return StartTrialBraking(helm,study,snapshot,now);
            EndStudy(helm,study,ControlAnalysisState.Failed,
                trial.FailureDetail(trial.Extended && !travelConfirmed ? "AnalysisTrialNoTravel" : "AnalysisCalibrationUnstable"));
            return false;
        }
        HelmOutput.SendTrial(helm,study.Vessel,study.Automatic,study.Command);
        return true;
    }

    private static bool TryReserve(Steering helm,ControlStudy study,ControlCalibrationTrial trial)
    {
        if(study.Paths is not {} paths || !paths.Matches(helm,study.Connected) ||
            paths.Reserve(trial,helm.NeutralBallastLevel) is not {} direct)return false;
        // An incomplete trial is session-local. Never overwrite a durable
        // calibration with a provisional direct path.
        study.Calibration=direct;
        study.Coverage=new(paths,direct);
        study.Reserve=true;
        EndStudy(helm,study,ControlAnalysisState.Calibrated,"AnalysisControlReserve");
        return true;
    }

    private static bool AdvanceCalibration(Steering helm,ControlStudy study,ControlCalibrationTrial trial,PhysicsSnapshot snapshot,double now)
    {
        if(trial.Finished)
        {
            study.Calibration=trial.Finish(ControlWiring.DepthController(helm)?.NeutralBallastLevel??helm.NeutralBallastLevel);
            if(study.Calibration==null && TryReserve(helm,study,trial))return false;
            if(study.Calibration==null && trial.PrepareExtendedPass())return StartTrialBraking(helm,study,snapshot,now);
            string detail=trial.FailureDetail("AnalysisCalibrationUnverified");
            if(study.Calibration is {} calibration)
            {
                var wiring=new CalibrationWiring(helm,study.Connected);
                if(study.Wiring?.SameControls(wiring)!=true)
                {
                    EndStudy(helm,study,ControlAnalysisState.Stale,"AnalysisWiringChanged");
                    return false;
                }
                study.Wiring=wiring;
                study.Coverage=new(study.Paths!,calibration);
                // Arm the observer before the first hold command. Selection
                // during navigation still validates all current inputs.
                if(trial.HasConditionalBrake)study.Coverage.Select(helm,study.Connected,out _);
                detail="AnalysisNoCampaignProfile";
                if(study.Owner is {} owner && owner==CalibrationOwner.Capture(study.Vessel))
                {
                    var saved=calibration.Save(wiring);
                    var measured=study.Paths!.Save(wiring);
                    detail=saved==null || measured==null?"AnalysisProfileAmbiguous":
                        ControlCalibrationStorage.Save(owner,wiring.Fingerprint,saved with{Paths=measured},
                            wiring.ParametersFingerprint)?"":"AnalysisProfileWriteFailed";
                }
            }
            bool completingHold=study.Calibration!=null && !study.Automatic && helm.MaintainPos;
            EndStudy(helm,study,study.Calibration!=null?ControlAnalysisState.Calibrated:ControlAnalysisState.Failed,detail);
            // EndStudy has issued the final stop. Do not let native hold
            // overwrite it with a second command in the same frame.
            return completingHold;
        }
        study.Command=trial.Command;
        study.PhaseStart=now;
        study.PhaseOrigin=snapshot.State.Position;
        study.Report=study.Report with { Step=trial.DisplayStep,Detail=trial.Extended?"AnalysisExtendedResponseCheck":"" };
        HelmOutput.SendTrial(helm,study.Vessel,study.Automatic,study.Command);
        return true;
    }

    private static void SetTrialPhase(ControlStudy study,PhysicsSnapshot snapshot,byte phase)
    {
        if(phase==1)
        {
            study.Report=study.Report with{Step=1};
            study.Command=new(-Pulse,0);
            return;
        }
        var model=snapshot.Model;
        float neutral=model.NeutralBallastLevel;
        float level=Math.Clamp((snapshot.State.WaterVolume-model.FixedWaterVolume)/model.BallastVolume,0,1);
        // Prime toward neutral first, so a nearly empty or full tank can still
        // demonstrate a response in both directions. Move the target by a small
        // fraction of the current fill instead of applying a fixed deflection.
        bool empty=phase==2?level>neutral:study.Report.Step==3;
        float target=Math.Clamp(level+(empty?-.07f:.07f),0,1);
        float command=target<neutral?100*(1-target/neutral):
            neutral<1?-100*(target-neutral)/(1-neutral):0;
        study.Report=study.Report with{Step=empty?(byte)2:(byte)3};
        study.Command=new(0,command);
        study.PhaseWater=snapshot.State.WaterVolume-model.FixedWaterVolume;
    }

    private static void ObserveTrial(Steering helm,ControlStudy study,PhysicsSnapshot snapshot)
    {
        if(study.Report.Step<2)
        {
            float expected=study.Vessel.FlippedX?-study.Command.X:study.Command.X;
            var engines=ControlWiring.Recipients(helm,"velocity_x_out",out _)
                .Where(c=>c.Name=="set_force" && study.Connected.Contains(c.Item.Submarine) && ControlWiring.Serviceable(c))
                .Select(c=>c.Item.GetComponent<Engine>()).OfType<Engine>().ToArray();
            // A selectable auxiliary drive may receive the command while its supply is off.
            // Verify delivery and thrust on the live motors in the same capture.
            var live=engines.Where(e=>e.HasPower && e.Item.Condition>0 && e.IsActive && e.MaxForce>0).ToArray();
            bool delivered=live.Length>0 && live.All(e=>e.lastReceivedTargetForce is float force && Math.Abs(force-expected)<1);
            study.DeliveryObserved|=delivered;
            study.ResponseObserved|=delivered && live.Any(e=>e.Force*expected>Pulse*Pulse*.25f) &&
                live.Sum(e=>e.Force*expected*e.MaxForce)>0;
        }
        else
        {
            float neutral=helm.NeutralBallastLevel;
            float y=study.Command.Y/100;
            float expected=100*(y>0?neutral*(1-y):neutral-(1-neutral)*y);
            var pumps=ControlWiring.Recipients(helm,"velocity_y_out",out _)
                .Where(c=>c.Name=="set_targetlevel" && study.Connected.Contains(c.Item.Submarine) && ControlWiring.Serviceable(c))
                .Select(c=>c.Item.GetComponent<Pump>()).OfType<Pump>().ToArray();
            var live=pumps.Where(p=>BallastCoverage.Voltage(p,p.Voltage)>0).ToArray();
            bool delivered=live.Length>0 && live.All(p=>p.TargetLevel is float target && Math.Abs(target-expected)<1);
            study.DeliveryObserved|=delivered;
            bool empty=study.Report.Step==2;
            float water=snapshot.State.WaterVolume-snapshot.Model.FixedWaterVolume;
            float change=(water-study.PhaseWater)*(empty?-1:1);
            study.ResponseObserved|=delivered && live.Any(p=>p.IsActive && !p.Disabled &&
                p.CurrFlow>.01f && (empty?p.FlowPercentage<0:p.FlowPercentage>0)) &&
                change>Math.Max(.01f,snapshot.Model.BallastVolume*.0001f);
        }
    }

    private static bool CanRecoverProfile(Steering helm,ControlStudy previous)
    {
        if(previous.DriveProfile?.WaitingForDrive==true)return false;
        if(AnalysisChange(helm,previous).Length!=0 || previous.Docking?.Blocked==true)return false;
        // The very same pins may now be driving an unmeasured reserve.
        // Keep the failed trial and its retry budget until the branch is idle.
        return !previous.Suspended || previous.Paths?.Matches(helm,previous.Connected)==true &&
            previous.Coverage?.CanRecover(helm,previous.Connected)==true;
    }

    private static bool RestorePrevious(Steering helm,ControlStudy study,string detail)
    {
        var previous=study.Previous;
        if(previous?.Calibration is not {} saved)return false;
        previous.NextWiringCheck=0;
        if(!CanRecoverProfile(helm,previous))return false;
        study.Previous=null;
        saved.RequireValidation();
        previous.Report=previous.Report with{Detail=detail.Length==0?"AnalysisInterrupted":detail};
        ControlStudies[helm]=previous;
        return true;
    }

    private static void WatchRecovery(Steering helm,ControlStudy study)
    {
        if(study.Recovery!=null || study.Owner==null || helm.Item.Removed || helm.ControlledSub!=study.Vessel)return;
        var observed=study.Wiring??new CalibrationWiring(helm,OwnedControlVessels(study.Vessel));
        study.Recovery=new(observed,ControlWiring.TopologyRevision(helm),Timing.TotalTime+3);
    }

    private static void EndStudy(Steering helm,ControlStudy study,ControlAnalysisState state,string detail="")
    {
        if(study.Report.State==ControlAnalysisState.Testing && !helm.Item.Removed && helm.AutoPilot && helm.MaintainPos)
        {
            NativeHelm.Stop(helm);
            helm.RefreshPosToMaintain();
        }
        bool automatic=study.Automatic;
        study.Standby=automatic && state==ControlAnalysisState.Failed &&
            study.Trial is {DirectionChanged:false,HasNeutral:true} trial ? trial.Neutral : null;
        if(automatic && state==ControlAnalysisState.Failed && study.Paths is {} paths)
            study.Retry.Failed(detail,paths.Pins,Timing.TotalTime);
        study.Automatic=false;
        if(automatic && PrototypeRuntime.TryContext(study.Vessel,out var context) && context.Owner==helm)
        {
            context.UntilPlan=0;
            var idle=state==ControlAnalysisState.Calibrated && study.Calibration!=null
                ? study.Calibration.IdleWire : GameVector.Xna(study.Standby??NVector.Zero);
            context.Output.SetIdle(helm,idle);
        }
        study.Operator=null;
        study.Safety=null;
        study.Stop=null;
        if(study.Trial is {} completed)study.Evidence=completed.Evidence();
        study.Trial = null;
        if((state==ControlAnalysisState.Interrupted || state==ControlAnalysisState.Failed &&
            detail=="AnalysisActuatorNoPower") && RestorePrevious(helm,study,detail))return;
        bool retainPrevious=state==ControlAnalysisState.Failed && study.Previous?.Suspended==true ||
            state==ControlAnalysisState.Interrupted && study.Previous?.DriveProfile?.Parked==true;
        if(!retainPrevious)study.Previous=null;
        study.DriveProfile=null;
        if (state != ControlAnalysisState.Calibrated)
        {
            if(state==ControlAnalysisState.Stale)study.Wiring=null;
            if(state is ControlAnalysisState.Failed or ControlAnalysisState.Unsafe or ControlAnalysisState.Stale)
                WatchRecovery(helm,study);
            study.Calibration=null;
            study.Coverage=null;
            study.Docking=null;
            study.Reserve=study.Suspended=false;
        }
        study.Report=study.Report with{State=state,
            Drive=state==ControlAnalysisState.Calibrated || study.Report.Drive,
            Ballast=state==ControlAnalysisState.Calibrated || study.Report.Ballast,
            Reason=state != ControlAnalysisState.Calibrated && study.Report.Diagnostic?study.Report.Reason:"",Detail=detail};
    }

    internal static ControlCalibration? CalibratedControls(Steering helm,IIdleSupply idle,out string interrupted)
    {
        interrupted="";
        var study=GetControlStudy(helm);
        if(study?.Calibration==null && study?.Previous is {Calibration:not null,Suspended:true} previous &&
            study.Report.State!=ControlAnalysisState.Testing && CanRecoverProfile(helm,previous))
        {
            previous.Calibration.RequireValidation();
            study=ControlStudies[helm]=previous;
        }
        if(study?.Calibration is not {} calibration)return null;
        var parked=study.DriveProfile is {Parked:true} ? study.DriveProfile : null;
        if(parked!=null && study.Suspended && parked.Accepts(calibration,study.Paths,helm,study.Connected))
            study.NextWiringCheck=0;
        string change = AnalysisChange(helm, study);
        if(change.Length==0 && study.Coverage!=null)
        {
            if(study.Docking is {Blocked:true})return null;
            var state=study.Coverage.Select(helm,study.Connected,out var working);
            if(state==CoverageState.Unmeasured || parked?.Accepts(working,study.Paths,helm,study.Connected)==false ||
                calibration.FeedbackDepth is {} feedbackDepth &&
                (!feedbackDepth.Live || ControlWiring.DepthController(helm)!=feedbackDepth.Receiver))
            {
                // A temporary selector can expose a receiver that was absent
                // during the trial. Keep the known profile parked and never
                // send its inverse to the new configuration.
                if(!study.Suspended)calibration.RequireValidation();
                study.Suspended=true;
                return null;
            }
            if(study.Suspended)
            {
                study.Suspended=false;
                // Select just verified this frame's auxiliary thrust. It
                // belongs to the resumed view, not to the parked commands.
                working?.RequireValidation(preserveBrake:state==CoverageState.Ready);
            }
            if(state==CoverageState.Interrupted)
            {
                interrupted=study.Coverage.Interruption;
                if(!calibration.PendingValidation)calibration.RequireValidation();
                return calibration;
            }
            if(working==null)change="AnalysisWiringChanged";
            else if(working.FeedbackMatches(Timing.TotalTime,study.Vessel.Velocity.X,idle))
            {
                if(ReferenceEquals(working,calibration) && !working.PendingValidation)
                {
                    if(parked!=null)parked.Confirmed();
                    else if(study.DriveProfile!=null)study.DriveProfile.ObserveDrive(Timing.TotalTime);
                    else if(working.HorizontalInputs.Length>0)
                    {
                        var relays=ControlWiring.DriveRelays(helm);
                        if((working.HorizontalInputs.Length>1 || relays.Count>0) &&
                            working.HorizontalInputs.Any(ControlStandby.Supplied))study.DriveProfile=new(working,helm);
                    }
                }
                return working;
            }
            else
            {
                change=working.DirectionFault()??"AnalysisCalibrationChanged";
                if(change=="AnalysisCalibrationChanged" && study.DriveProfile?.TryPark(working)==true)
                {
                    study.Suspended=true;
                    return null;
                }
            }
        }
        if(change.Length==0)change="AnalysisWiringChanged";
        PrototypeDiagnostics.Sample(helm,"CalibrationOutdated",0,0,change);
        EndStudy(helm, study, ControlAnalysisState.Stale, change);
        return null;
    }

    private static ControlStudy? GetControlStudy(Steering helm,bool checkNow=false)
    {
        if (helm.ControlledSub is not { } vessel || Level.Loaded == null || !AutopilotScope.Allows(helm))return null;
        var owner=CalibrationOwner.Capture(vessel);
        double now=Timing.TotalTime;
        CalibrationWiring? recovered=null;
        if(ControlStudies.TryGetValue(helm,out var study))
        {
            if(study.Vessel==vessel && study.Owner==owner)
            {
                // A failed disk read can be followed by an unsafe or failed
                // trial. Keep that study (including its motion retry budget)
                // until a compatible profile has actually been recovered.
                if(owner==null || study.Calibration!=null || study.Report.State==ControlAnalysisState.Testing)return study;
                if(study.Recovery is {} recovery)
                {
                    int current=ControlWiring.TopologyRevision(helm);
                    if(checkNow || recovery.Due(current,now))recovered=recovery.Changed(helm,OwnedControlVessels(vessel),current,now);
                }
                if(recovered==null && (!RestoreAttempted.TryGetValue(helm,out var deferred) || !deferred.ReadBlocked ||
                    deferred.Vessel!=vessel || deferred.Owner!=owner || now<deferred.ReadAfter))return study;
            }
            else
            {
                EndStudy(helm,study,ControlAnalysisState.Interrupted);
                ControlStudies.Remove(helm);
                RestoreAttempted.Remove(helm);
                study=null;
            }
        }
        if(owner is not {} savedOwner)return study;
        int revision=ControlWiring.TopologyRevision(helm), signal=ControlWiring.SignalRevision(helm);
        if(RestoreAttempted.TryGetValue(helm,out var attempted) && recovered==null && attempted.Vessel==vessel &&
           attempted.Owner==savedOwner && revision==attempted.Revision && signal==attempted.SignalRevision)
        {
            if(now<attempted.RetryAt && now<attempted.ReadAfter)return study;
            if(now<attempted.ReadAfter && attempted.Wiring.Vessels.SetEquals(OwnedControlVessels(vessel)) && attempted.Wiring.Unchanged())
            {
                RestoreAttempted[helm]=attempted with{RetryAt=now+3};
                return study;
            }
        }
        if(!ControlCalibrationStorage.Exists)
        {
            if(study!=null && attempted!=null)
                RestoreAttempted[helm]=attempted with{ReadAfter=now+15};
            return study;
        }
        var connected = OwnedControlVessels(vessel);
        var wiring = recovered??new CalibrationWiring(helm, connected);
        var saved = ControlCalibrationStorage.ReadProfile(savedOwner,wiring,helm,connected,out bool blocked);
        RestoreAttempted[helm]=new(vessel,savedOwner,wiring,revision,signal,now+3,now+15,blocked);
        if (saved == null || ControlCalibration.Load(saved, wiring, helm, vessel.FlippedX,
            saved.ValvePumps==null ? null : ControlWiring.ValveControls(helm,connected),
            saved.SpeedLoss==null ? null : ControlWiring.SpeedRegulatedEngines(helm,connected),
            saved.Corrections==null ? null : ControlWiring.FeedbackEngines(helm,connected,liveOnly:false)) is not { } calibration)
            return study;

        ControlWiring.Recipients(helm, "velocity_x_out", out _);
        ControlWiring.Recipients(helm, "velocity_y_out", out _);
        var active=ControlPaths.Capture(helm,connected);
        var measured=ControlPaths.Restore(saved.Paths,wiring,calibration,active);
        if(measured==null || !measured.Covers(active))return study;
        RestoreAttempted.Remove(helm);
        return ControlStudies[helm] = new ControlStudy
        {
            Vessel = vessel, Owner=savedOwner, Connected = connected, WiringRevision = ControlWiring.TopologyRevision(helm),
            Wiring=wiring,Paths=measured,Coverage=new(measured,calibration),
            NextWiringCheck=Timing.TotalTime+3,
            Calibration = calibration, Retry=study?.Retry??new(),
            Report = new(ControlAnalysisState.Calibrated, 0, true, true, "", "AnalysisCalibrationSaved", Diagnostic: true)
        };
    }

    // FailSafe must not re-enter AnalysisChange, restore Previous, touch
    // the native terminal, or ask a faulty device for its state again.
    internal static void AbortFaultedControlTrial(Steering terminal)
    {
        if(terminal is null)return;
        if(ControlStudies.TryGetValue(terminal,out var study) &&
            (study.Report.State==ControlAnalysisState.Testing || study.Trial!=null || study.Previous!=null))
        {
            ControlStudies.Remove(terminal);
            RestoreAttempted.Remove(terminal);
            study.Report=study.Report with {State=ControlAnalysisState.Interrupted,Detail="AnalysisInterrupted"};
            study.Previous=null;
            study.Trial=null;
            study.Calibration=null;
            study.Coverage=null;
            study.Paths=null;
            study.Wiring=null;
            study.Docking=null;
            study.Standby=null;
            study.Command=default;
            study.Automatic=false;
            study.Operator=null;
            study.Order=null;
            study.Safety=null;
            study.Stop=null;
        }
        foreach(var context in PrototypeRuntime.ActiveContexts)
        {
            if(!ReferenceEquals(context.Owner,terminal))continue;
            context.Output.ClearCommand();
            context.Output.BindCalibration(null, false);
            context.UntilPlan=0;
        }
    }

    internal static void StopControlTrial(Steering helm)
    {
        if(RunningControlTrial(helm))EndStudy(helm,ControlStudies[helm],ControlAnalysisState.Interrupted);
    }

    internal static bool DeleteCalibrations()
    {
        if(!ControlCalibrationStorage.DeleteAll())return false;
        ResetControlStudies();
        foreach(var context in PrototypeRuntime.ActiveContexts)
        {
            if(!context.Output.BindCalibration(null, false))continue;
            PrototypeRuntime.InvalidateMotion(context);
            context.UntilPlan=0;
        }
        return true;
    }

    internal static void ResetControlStudies()
    {
        foreach(var (helm,study) in ControlStudies)
            if(!helm.Item.Removed)
            {
                study.Previous=null;
                EndStudy(helm,study,ControlAnalysisState.Interrupted);
            }
        ControlStudies.Clear();
        RestoreAttempted.Clear();
    }
}
