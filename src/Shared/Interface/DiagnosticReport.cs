using Barotrauma.Items.Components;
using Barotrauma;
using System.Text;

namespace EnhancedAutopilot.Prototype;

// Immutable snapshot. A pause menu may remain open while the network session changes.
internal sealed record DiagnosticReport(DateTime CapturedUtc, ushort HelmId, string Text)
{
    private string? LocalText {get;init;}
    internal string Source {get;private init;}="none";
    private static string Legend<T>() where T:struct,Enum=>typeof(T).Name+" "+
        string.Join(" ",Enum.GetValues<T>().Select(v=>Convert.ToInt32(v)+"="+v));
    private static string Key(bool client)
    {
        string common="flags "+string.Join(" ",Enum.GetValues<FlightFlags>().Select(f=>$"{(uint)f:X}={f}"))+
            Environment.NewLine+Legend<NavigationOrder>()+" "+Legend<ControlAnalysisState>()+Environment.NewLine+Legend<HelmSignals>();
        if(client)return common+Environment.NewLine+"Local helm flags + received commands only. Server decisions require server ea_report.";
        return common+Environment.NewLine+Legend<NavigationPhase>()+" "+Legend<DemandSource>()+Environment.NewLine+
            Legend<MotionPriority>()+" "+Legend<PlannerMode>()+" 255=absent"+Environment.NewLine+
            Legend<FlightProfile>()+" "+Legend<SonarNavigationProblem>()+Environment.NewLine+Legend<ForecastFailure>()+
            Environment.NewLine+"power 0=none 1=engine 2=ballast 3=both 4=depth. Forecast = simulated direct candidate at first failed step, not actual contact.";
    }

    private static FlightRecorder? Recording(Steering? helm)
    {
        if(helm?.ControlledSub is not {} boat || !AutopilotScope.Allows(helm))return null;
#if CLIENT
        if(!PrototypeRuntime.IsAuthority)return PrototypeNetwork.ReportFlightLog(helm);
#elif CLIENT
        if(!PrototypeRuntime.IsAuthority)return PrototypeNetwork.FlightLog(helm,false,out _,out _);
#endif
        return PrototypeRuntime.IsCurrentLevel && PrototypeRuntime.TryContext(boat,out var c) && c.Owner==helm?c.Recorder:null;
    }

    internal static DiagnosticReport Capture(Steering? helm)=>Create(helm,null);

    internal static DiagnosticReport Create(Steering? helm,string? cause)
    {
        var now=DateTime.UtcNow;
        DiagnosticScope? scope=null;
        if(cause==null)
        {
            try{scope=DiagnosticScope.Find(helm);helm=scope.Focus;}
            catch(Exception e){PrototypeDiagnostics.Faults.Record(now,"report-scope",e);helm=null;}
        }
        var source=cause!=null?"saved":scope?.Source??"none";
        var context=new StringBuilder();
        if(cause!=null)context.AppendLine("ea_saved cause="+cause);
#if CLIENT
        try
        {
            var recent=ReportObservation.Recent();
            var immersive=ModSettingsNetwork.InspectImmersiveCalibration();
            context.AppendLine($"ea_context source={source} immersive={immersive?.ToString()??"unknown"} operatorPresent={Character.Controlled!=null} active={Mod.Active}");
            if(helm!=null && recent?.Helm==helm)
            {
                double time=Timing.TotalTime;
                context.AppendLine(FormattableString.Invariant($"ea_context lastSelectedSec={time-recent.LastUse:0.000}"));
                if(recent.Incident is {} incident)
                {
                    WriteSample(context,"ea_incident",incident,time);
                    if(recent.Latest!=incident)
                    {
                        foreach(string detail in recent.IncidentEvidence.Take(128))
                            context.AppendLine(DiagnosticText.Line("ea_incident "+detail));
                        if(recent.IncidentEvidence.Length>128)context.AppendLine("ea_incident truncated (128 lines)");
                    }
                }
                if(recent.Latest is {} latest && latest!=recent.Incident)WriteSample(context,"ea_observed",latest,time);
            }
        }
        catch(Exception ex){context.AppendLine($"ea_context unavailable ({ex.GetType().Name})");}
#else
        context.AppendLine($"ea_context source={source} immersive={Mod.Settings.ImmersiveCalibration} active={Mod.Active}");
#endif
        var reader=new DiagnosticReadout(helm){Station=scope?.Station};
        var text=new StringBuilder();
        text.AppendLine($"Enhanced Autopilot diagnostics v1 UTC={now:O}");
        // The relay expects the version line immediately after the v1 header.
        foreach(var section in DiagnosticReadout.Sections)
        {
            // A pinned incident uses cached control data. Never traverse the wiring graph during a tick.
            if(cause!=null && section.Name is "ea_circuit" or "ea_sonar" or "ea_mission" or "ea_dock" or "ea_drone" or "ea_perf" or "ea_route")continue;
            foreach(string line in reader.Lines(section))text.AppendLine(line);
            if(section.Name=="ea_status")
            {
                text.Append(context);
                if(scope!=null)
                    foreach(var line in scope.Lines())text.AppendLine("ea_posts "+DiagnosticText.Line(line));
                if(helm==null && scope?.Station==null)text.AppendLine(Level.Loaded==null
                    ?"ea_context no-level. Current session only. No vessel attached."
                    :"ea_context no-local-vessel");
            }
        }
        string full=text.ToString(),preview=FlightText.BoundSections(full);
        try
        {
            if(Recording(helm) is {} recorder)
            {
                bool client=!PrototypeRuntime.IsAuthority;
                var trace=FlightText.Format(recorder,Timing.TotalTime,client,Key(client),
                    FlightText.PreviewBytes-Encoding.UTF8.GetByteCount(preview),cause!=null);
                full+=trace.Full;
                preview+=trace.Preview;
            }
            else if(helm!=null)
            {
                string note="ea_trace unavailable for this helm"+Environment.NewLine;
                preview+=note;
                full+=note;
            }
        }
        catch(Exception ex)
        {
            string note="ea_trace unavailable ("+ex.GetType().Name+")"+Environment.NewLine;
            preview+=note;
            full+=note;
        }
        return new(now,helm?.Item.ID??0,preview){LocalText=full,Source=source};
    }

#if CLIENT
    internal static DiagnosticReport? Previous()
    {
        var saved=IncidentReports.Previous();
        return saved==null?null:new(saved.Utc,saved.Helm,saved.Text){Source="saved"};
    }

    internal bool NeedsDescription(string description)=>HelmId==0 && Source!="vessel" &&
        !Text.Contains("\nea_errors lastUtc=",StringComparison.Ordinal) &&
        !description.EnumerateRunes().Any(r=>!Rune.IsWhiteSpace(r) && Rune.GetUnicodeCategory(r) is not
            (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format));

    private static void WriteSample(StringBuilder text,string prefix,ReportObservation.Sample sample,double now)
    {
        var study=sample.Study;
        text.AppendLine(DiagnosticText.Line(FormattableString.Invariant(
            $"{prefix} ageSec={now-sample.Time:0.000} id={study.StudyId} study={study.State} step={study.Step} power={sample.Powered} voltage={sample.Voltage:0.0000} min={sample.Minimum:0.0000} drive={study.Drive} ballast={study.Ballast} detail={study.Detail} reason={study.Reason}")));
        if(!string.IsNullOrEmpty(study.WiringIssues))
            text.AppendLine(DiagnosticText.Line(prefix+" issues="+study.WiringIssues));
    }
#endif

    private static string Describe(string text,string description)=>string.IsNullOrWhiteSpace(description)
        ?text:text+Environment.NewLine+"Player description:"+Environment.NewLine+description.Trim()+Environment.NewLine;
    internal string WithDescription(string description)=>Describe(Text,description);

    internal string Save(string description="")
    {
        string directory=Path.Combine(Mod.DataDirectory,"Diagnostics");
        Directory.CreateDirectory(directory);
        string path=Path.Combine(directory,$"EA-{CapturedUtc:yyyyMMdd-HHmmss-fff}-{HelmId}-{Guid.NewGuid():N}.txt");
        using var file=new StreamWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None));
        file.Write(Describe(LocalText??Text,description));
        return path;
    }
}
