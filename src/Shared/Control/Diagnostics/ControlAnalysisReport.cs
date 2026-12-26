namespace EnhancedAutopilot.Prototype;

internal enum ControlAnalysisState : byte { None, Ready, Incompatible, Stale, Testing, Verified, Failed, Interrupted, Unsafe, Calibrated }
internal enum ControlAnalysisAction : byte { Read, Analyze, Verify, Cancel, Open, AnalyzeAndVerify }

internal readonly record struct ControlAnalysisReport(ControlAnalysisState State, byte Step,
    bool Drive, bool Ballast, string Reason, string Detail, bool Diagnostic = false, string WiringIssues = "", uint StudyId = 0)
{
    // Both flags and Diagnostic are already sent to clients. No study or test pulse
    // is needed to tell a native pair from a circuit with an unmeasured branch.
    internal static ControlAnalysisReport FromWiring(ControlPaths paths) =>
        new(ControlAnalysisState.None,0,
            paths.Pins.Any(p=>p.Name=="set_force" && paths.IsDirect(p)),
            paths.Pins.Any(p=>p.Name=="set_targetlevel" && paths.IsDirect(p)),
            "","",Diagnostic:paths.RequiresTest);

    internal bool AnalysisNotRequired =>
        State is ControlAnalysisState.None or ControlAnalysisState.Ready &&
        Drive && Ballast && !Diagnostic && Reason!="AnalysisSync";

    internal ControlAnalysisReport Present(uint id,bool suspended,bool reserve)
    {
        var report=this with {StudyId=id};
        if(report.State!=ControlAnalysisState.Calibrated)return report;
        if(suspended)return report with {State=ControlAnalysisState.Stale,Detail="AnalysisWiringChanged"};
        if(reserve && (report.Detail.Length==0 || report.Detail=="AnalysisCalibrationSaved"))
            return report with {Detail="AnalysisControlReserve"};
        return report;
    }
}
