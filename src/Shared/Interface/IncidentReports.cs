#if CLIENT
using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// Only the local player's boat is eligible. A report stays separate from every
// live preview, including a new round that reuses the same entity IDs.
internal static class IncidentReports
{
    private static IncidentStore? cache;
    private static string? directory;
    private static double last=double.NegativeInfinity;
    private static WeakReference<Steering>? lastHelm;
    private static uint lastStudy;
    private static int lastPriority;
    private static IncidentStore Store
    {
        get
        {
            string root=Mod.DataDirectory;
            if(cache==null || root!=directory)
            {
                directory=root;
                cache=new(Path.Combine(root,"Diagnostics"));
            }
            return cache;
        }
    }

    internal static SavedIncident? Previous()=>Store.Read();
    internal static bool SaveFailed=>cache?.Failed==true;
    internal static void EndRound()
    {
        last=double.NegativeInfinity;
        lastHelm=null;
        lastStudy=0;
        lastPriority=0;
        cache?.Flush(500);
    }

    internal static void Study(Steering helm,ControlAnalysisReport study)
    {
        if(study.State==ControlAnalysisState.Interrupted && study.Detail=="AnalysisInterrupted")return;
        if(lastHelm!=null && lastHelm.TryGetTarget(out var prior) && prior==helm &&
            lastStudy==study.StudyId && study.StudyId!=0)return;
        Save(helm,"analysis",study.StudyId,2);
    }

    internal static void Sample(Steering helm,FlightRecorder log)
    {
        // Called only at recording cadence. A pin can be made between samples.
        if(Timing.TotalTime-log.IncidentAt is not (>=0 and <.5))return;
        var cause=log.IncidentCause;
        if((cause & (FlightFlags.Emergency|FlightFlags.Descent|FlightFlags.PowerHold|FlightFlags.Suspended|
            FlightFlags.ModeMismatch|FlightFlags.Stale|FlightFlags.NoPower))==0)return;
        int priority=(cause&(FlightFlags.Emergency|FlightFlags.Descent))!=0?3:
            (cause&(FlightFlags.PowerHold|FlightFlags.Suspended))!=0?2:1;
        if(priority==1 && !log.WasUnderway || log.IncidentAt<=last && priority<=lastPriority)return;
        if(Character.Controlled is not {Removed:false} actor || actor.Submarine!=helm.Item.Submarine ||
            actor.TeamID!=helm.Item.Submarine?.TeamID)return;
        Save(helm,cause.ToString(),0,priority);
    }

    private static void Save(Steering helm,string cause,uint study,int priority)
    {
        try
        {
            double now=Timing.TotalTime;
            // Debounce concurrent symptoms, but never suppress escalation to an emergency.
            if(now-last is >=0 and <2 && (priority<lastPriority || priority==lastPriority && study==0))return;
            if(!Mod.Active || !DiagnosticScope.Eligible(helm) || helm.ControlledSub==null)return;
            last=now;
            lastHelm=new(helm);
            lastStudy=study;
            lastPriority=priority;
            var report=DiagnosticReport.Create(helm,cause);
            Store.Remember(new(report.CapturedUtc,report.HelmId,report.Text));
        }
        catch(Exception ex){PrototypeDiagnostics.Faults.Record(DateTime.UtcNow,"incident-capture",ex);}
    }
}
#endif
