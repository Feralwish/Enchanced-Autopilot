#if CLIENT
using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// One local operator and one binding. No graph walks or control requests.
// Only a new failure may trigger a local incident export.
internal sealed class ReportObservation
{
    private static ReportObservation? last;
    private readonly object? session=GameMain.GameSession, level=Level.Loaded, connection=GameMain.Client;
    private readonly string? stream=PrototypeNetwork.AlertStream;
    private readonly Character actor;
    private readonly Submarine? station, vessel;
    internal readonly Steering Helm;
    internal double LastUse {get;private set;}
    internal readonly record struct Sample(double Time,ControlAnalysisReport Study,bool Powered,float Voltage,float Minimum);
    internal Sample? Latest {get;private set;}
    internal Sample? Incident {get;private set;}
    internal string[] IncidentEvidence {get;private set;}=[];

    private ReportObservation(Steering helm,Character user)
    {
        Helm=helm;
        actor=user;
        station=helm.Item.Submarine;
        vessel=helm.ControlledSub;
    }

    internal static void Reset()=>last=null;

    internal static bool InUseByOther(Steering helm) =>
        helm.user is {Removed:false,IsDead:false} other && other!=Character.Controlled &&
        (other.SelectedItem==helm.Item || other.SelectedSecondaryItem==helm.Item);

    private bool Current(double now) =>
        ReferenceEquals(GameMain.GameSession,session) && ReferenceEquals(Level.Loaded,level) &&
        ReferenceEquals(GameMain.Client,connection) && PrototypeNetwork.AlertStream==stream &&
        ReferenceEquals(Character.Controlled,actor) &&
        !actor.Removed && !actor.IsDead && !Helm.Item.Removed && now>=LastUse && !InUseByOther(Helm) &&
        ReferenceEquals(Helm.Item.Submarine,station) && ReferenceEquals(Helm.ControlledSub,vessel) &&
        (actor.Submarine==null || actor.Submarine==station);

    internal static ReportObservation? Recent()
    {
        if(last!=null && (!last.Current(Timing.TotalTime) || !DiagnosticScope.Eligible(last.Helm)))Reset();
        return last;
    }

    internal static void Observe(Steering helm)
    {
        try
        {
            double now=Timing.TotalTime;
            if(last!=null && !last.Current(now))Reset();
            if(Level.Loaded==null || GameMain.GameSession==null ||
                Character.Controlled is not {Removed:false,IsDead:false} user ||
                user.Submarine!=null && user.Submarine!=helm.Item.Submarine)return;
            if(user.SelectedItem!=helm.Item)
            {
                if(user.SelectedSecondaryItem!=helm.Item)return;
                if(user.SelectedItem is {} main && (main.GetComponent<Steering>()!=null || TacticalBridge.HasController(main)))return;
            }
            if(InUseByOther(helm) || !DiagnosticScope.Eligible(helm))return;
            if(last?.Helm!=helm)last=new(helm,user);
            last.LastUse=now;
            var report=PrototypeRuntime.IsAuthority?HelmControl.InspectStudy(helm):ControlAnalysisNetwork.Inspect(helm);
            if(report is not {} study || study.Reason=="AnalysisSync" || last.Latest?.Study==study)return;
            Powered p=helm is TacticalHelm && helm.sonar is {} sonar?sonar:helm;
            var reading=new Sample(now,study,helm.HasPower,p.Voltage,p.MinVoltage);
            last.Latest=reading;
            // A failed repeat can restore an older, valid calibration with a failure detail.
            if(study.Detail is "AnalysisTrialNoPower" or "AnalysisActuatorNoPower" ||
                study.State is ControlAnalysisState.Failed or ControlAnalysisState.Unsafe or
                ControlAnalysisState.Stale or ControlAnalysisState.Incompatible ||
                study.State==ControlAnalysisState.Interrupted && !string.IsNullOrEmpty(study.Detail))
            {
                last.Incident=reading;
                // Preserve the completed trial when a retry replaces the active study.
                last.IncidentEvidence=PrototypeRuntime.IsAuthority
                    ?HelmControl.InspectEvidence(helm).Take(129).ToArray():[];
                IncidentReports.Study(helm,study);
            }
        }
        catch(Exception ex)
        {
            // A faulty adapter must never interrupt the control loop.
            PrototypeDiagnostics.Faults.Record(DateTime.UtcNow,"report-observation",ex);
        }
    }
}
#endif
