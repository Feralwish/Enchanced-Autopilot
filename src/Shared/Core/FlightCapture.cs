using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Context=EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// Observe completed work only. Never invoke a planner, a wiring survey or a network request.
internal static class FlightCapture
{
    internal static void Decision(Context c)
    {
        try
        {
            if(c.Owner is not {Item.Removed:false} helm || helm.ControlledSub==null)return;
            (c.Recorder??=new()).Observe(Timing.TotalTime,State(c,helm));
        }
        catch(Exception e){PrototypeDiagnostics.Faults.Record(DateTime.UtcNow,"trace-decision",e);}
    }

    private static FlightFlags Common(Steering helm,ControlAnalysisReport? study)=>
        (!helm.HasPower?FlightFlags.NoPower:0) | (!helm.AutoPilot?FlightFlags.Manual:helm.MaintainPos?FlightFlags.Hold:0) |
        (study?.Drive==true?FlightFlags.AnalysisDrive:0) | (study?.Ballast==true?FlightFlags.AnalysisBallast:0) |
        (study?.State is ControlAnalysisState.Failed or ControlAnalysisState.Interrupted or
            ControlAnalysisState.Stale or ControlAnalysisState.Unsafe or ControlAnalysisState.Incompatible?FlightFlags.ControlFault:0);

    private static HelmSignals Selector(Steering helm)=>
        (helm.LevelStartSelected?HelmSignals.Start:0) | (helm.LevelEndSelected?HelmSignals.End:0) |
        (helm.PosToMaintain!=null?HelmSignals.Anchor:0) | (helm.navigateTactically?HelmSignals.Tactical:0) |
        (helm.AIRamTimer>0?HelmSignals.Ram:0) | (helm.user?.IsBot==true?HelmSignals.Bot:0) |
        (HelmControl.CanOperate(helm,helm.user)?HelmSignals.Operating:0)
#if CLIENT
        | (helm.DisableControls?HelmSignals.Disabled:0)
#endif
        ;

    private static DockingAlignment? Pair(Context c)=>c.Docking.MissionAttachment??c.Docking.MissionDock?.Pair??c.Docking.Alignment??c.Return?.Pair;

    private static FlightState State(Context c,Steering helm)
    {
        var study=HelmControl.InspectStudy(helm);
        var pair=Pair(c);
        bool drives=c.Director.Drives && !c.Suspended;
        var flags=Common(helm,study);
        if(c.CheckingPower)flags|=FlightFlags.PowerCheck;
        if(c.PowerHold)flags|=FlightFlags.PowerHold;
        if(c.EmergencyStopped)flags|=FlightFlags.Emergency;
        if(c.UncontrolledDescent)flags|=FlightFlags.Descent;
        if(c.IntentionalWait)flags|=FlightFlags.Waiting;
        if(c.Docking.DockReady)flags|=FlightFlags.DockReady;
        if(c.MissionSettled)flags|=FlightFlags.Settled;
        if(c.MissionApproachAttempted)flags|=FlightFlags.Approach;
        if(c.MissionKeepDistance)flags|=FlightFlags.KeepDistance;
        if(c.MissionIce!=null)flags|=FlightFlags.IcePending;
        if(c.Output.Calibration!=null && !c.Output.CalibrationPaused)flags|=FlightFlags.Calibrated;
        if(c.LastPhysics?.Model.SupplyLimited==true)flags|=FlightFlags.SupplyLimited;
        if(pair?.HoldForClearance==true)flags|=FlightFlags.HoldClearance;
        if(pair?.Closing==true)flags|=FlightFlags.Closing;
        if(pair?.TransitBlocked==true)flags|=FlightFlags.TransitBlocked;
        if(c.Navigation.Blocked || c.MissionApproachUnavailable)flags|=FlightFlags.Blocked;
        if(c.Navigation.Active)flags|=FlightFlags.LocalRoute;
        if(c.MotionCheckPending || c.MotionBudgetLimited || c.Route.GeometryBudgetLimited || c.Navigation.BudgetLimited)flags|=FlightFlags.Budget;
        if(drives && (!c.ObstaclesCaptured || !c.ObstaclesComplete))flags|=FlightFlags.Incomplete;
        if(c.Coordination.Limited)flags|=FlightFlags.CarrierLimit;
        if(c.Suspended)flags|=FlightFlags.Suspended;
        if(c.Docking.MissionSecured || c.Director.Phase==NavigationPhase.Attached)flags|=FlightFlags.Attached;
        if(!string.IsNullOrEmpty(c.ControlProblem))flags|=FlightFlags.ControlFault;
        return new()
        {
            Helm=helm.Item.ID,Flags=flags,Selector=Selector(helm),Objective=c.Director.Order==NavigationOrder.Mission?c.ObjectiveId:-1,
            Route=c.Route.RouteGeneration,Retry=c.Route.Progress.RouteRetryFailures,OwnPort=pair?.Own.Item.ID??0,TargetPort=pair?.Target.Item.ID??0,
            Order=(byte)c.Director.Order,Phase=(byte)c.Director.Phase,Profile=(byte)Mod.Settings.Options.Profile,
            Source=drives?(byte)c.Demand.Source:(byte)0,Priority=drives && c.ObservedPriority is {} p?(byte)p:byte.MaxValue,
            Planner=drives && c.LastPlannerMode is {} mode?(byte)mode:byte.MaxValue,Sonar=(byte)c.SonarProblem,
            Obstruction=drives?(byte)c.DirectConflict.Reason:(byte)0,Study=(byte)(study?.State??0),StudyStep=study?.Step??0,
            PowerProblem=c.ControlProblem switch {ControlReadiness.EnginePower=>1,ControlReadiness.BallastPower=>2,
                ControlReadiness.EngineAndBallastPower=>3,ControlReadiness.InsufficientDepth=>4,_=>0}
        };
    }

    private static FlightSample Motion(Steering helm,Submarine boat,double now,XVector output)
    {
        var position=ConvertUnits.ToSimUnits(boat.WorldPosition);
        var velocity=boat.Velocity;
        Powered supply=helm is TacticalHelm && helm.sonar is {} sonar?sonar:helm;
        return new()
        {
            At=now,X=position.X,Y=position.Y,VX=velocity.X,VY=velocity.Y,SendX=output.X,SendY=output.Y,
            Voltage=supply.Voltage,Draw=supply.CurrPowerConsumption,Node=-1,Timer=-1,
            EngineVoltage=float.NaN,PumpVoltage=float.NaN,DriveDraw=float.NaN,
            SignalX=float.NaN,SignalY=float.NaN,
            Engine=float.NaN,Lift=float.NaN,Ballast=float.NaN,Water=float.NaN,DemandX=float.NaN,DemandY=float.NaN,
            GoalX=float.NaN,GoalY=float.NaN,PortX=float.NaN,PortY=float.NaN,SurveyMs=float.NaN,PlanMs=float.NaN,
            ConflictSeconds=float.NaN,ConflictMetres=float.NaN
        };
    }

    internal static void Poll(Context c,Steering helm,Submarine boat)
    {
        double now=Timing.TotalTime;
        if(c.Recorder!=null && !c.Recorder.Due(now))return;
        try
        {
            var trial=HelmControl.InspectTrial(helm);
            if(c.Recorder==null && trial==null)return;
            var log=c.Recorder??=new();
            log.Observe(now,State(c,helm));
            bool active=trial==null && !c.Suspended && c.Director.Drives;
            var frame=Motion(helm,boat,now,trial?.Command??(c.Suspended?new XVector(float.NaN):c.Output.Sent));
#if SERVER
            frame.Sequence=PrototypeNetwork.LastPublication(helm);
#endif
            if(active && c.Demand.Available){frame.DemandX=c.Demand.Value.X;frame.DemandY=c.Demand.Value.Y;}
            if(trial==null && !c.Suspended && !c.Output.CalibrationPaused)
            {
                frame.EngineVoltage=c.PowerReadings.EngineVoltage;
                frame.PumpVoltage=c.PowerReadings.PumpVoltage;
                frame.DriveDraw=c.PowerReadings.ReadDraw;
            }
            if((trial!=null?trial.Value.Reading:!c.Suspended && !c.Output.CalibrationPaused?c.LastPhysics:null) is {} snap)
            {
                frame.Engine=snap.State.EngineFraction;
                frame.Lift=snap.State.VerticalEngineFraction;
                frame.Water=snap.Model.FixedWaterVolume;
                if(snap.Model.BallastVolume>0)
                    frame.Ballast=(snap.State.WaterVolume-frame.Water)/snap.Model.BallastVolume;
            }
            if(c.Director.Order==NavigationOrder.Mission && c.Missions.Current?.PositionWorld is {} signal)
            {
                var delta=ConvertUnits.ToSimUnits(signal-boat.WorldPosition);
                frame.SignalX=delta.X;frame.SignalY=delta.Y;
            }
            if(active)
            {
                frame.Edges=c.Edges.Count;frame.Ice=c.Ice.Count;
                frame.Evaluated=c.Candidates;frame.Rejected=c.Rejected;
                if(c.DirectConflict.Reason!=ForecastFailure.None)
                {
                    frame.ConflictSeconds=c.DirectConflict.Seconds;
                    frame.ConflictMetres=c.DirectConflict.Travel;
                }
                if(c.RecordedCost is {} cost){frame.SurveyMs=(float)cost.Total;frame.PlanMs=(float)cost.Plan;}
                if(c.Route.TravelNodes is {} nodes && (uint)c.Route.Progress.GeometryIndex<(uint)nodes.Length)
                {
                    frame.Node=c.Route.Progress.GeometryIndex;
                    frame.GoalX=nodes[frame.Node].X-frame.X;
                    frame.GoalY=nodes[frame.Node].Y-frame.Y;
                }
                else if(helm.SteeringPath is {} path && path.CurrentIndex>=0 && path.CurrentIndex<path.Nodes.Count)
                {
                    frame.Node=path.CurrentIndex;
                    var delta=ConvertUnits.ToSimUnits(path.Nodes[frame.Node].WorldPosition-boat.WorldPosition);
                    frame.GoalX=delta.X;frame.GoalY=delta.Y;
                }
            }
            if(Pair(c) is {} pair && !pair.Own.Item.Removed && !pair.Target.Item.Removed)
            {
                var delta=ConvertUnits.ToSimUnits(pair.Target.Item.WorldPosition-pair.Own.Item.WorldPosition);
                frame.PortX=delta.X;frame.PortY=delta.Y;
                frame.Timer=c.Docking.Remaining;
            }
            log.Record(frame);
#if CLIENT
            IncidentReports.Sample(helm,log);
#endif
        }
        catch(Exception e){PrototypeDiagnostics.Faults.Record(DateTime.UtcNow,"trace-motion",e);}
    }

#if CLIENT
    internal static void Client(Steering helm)
    {
        try
        {
            if(helm.ControlledSub is not {} boat)return;
            double now=Timing.TotalTime;
            var log=PrototypeNetwork.FlightLog(helm,helm.AutoPilot || helm.Item==Character.Controlled?.SelectedItem ||
                helm.Item==Character.Controlled?.SelectedSecondaryItem,
                out double received,out uint sequence);
            if(log==null || !log.Due(now))return;
            var read=PrototypeNetwork.Inspect(helm);
            var study=ControlAnalysisNetwork.Inspect(helm);
            var flags=Common(helm,study);
            if(read.Standby)flags|=FlightFlags.Standby;
            if(read.View==null)flags|=PrototypeNetwork.State(helm)=="mode-mismatch"?FlightFlags.ModeMismatch:FlightFlags.Stale;
            if(read.View?.CanContinue==true)flags|=FlightFlags.CanContinue;
            int objective=-1;
            if(read.View is {} v)foreach(var row in v.Missions)if(row.Selected){objective=row.Id;break;}
            log.Observe(now,new(){Helm=helm.Item.ID,Flags=flags,Selector=Selector(helm),Objective=objective,Study=(byte)(study?.State??0),
                StudyStep=study?.Step??0,Order=(byte)(helm.LevelStartSelected?NavigationOrder.Mission:
                    helm.LevelEndSelected?NavigationOrder.Passage:NavigationOrder.None)});
            var sample=Motion(helm,boat,now,read.View==null?new XVector(float.NaN):read.Command);
            sample.Sequence=sequence;sample.Age=(float)(now-received);
            log.Record(sample);
            IncidentReports.Sample(helm,log);
        }
        catch(Exception e){PrototypeDiagnostics.Faults.Record(DateTime.UtcNow,"trace-client",e);}
    }
#endif
}
