using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;

namespace EnhancedAutopilot;

// Neither a remote helm nor an operator uniquely identifies a session on a
// console. Keep drafts and cached reports only for the binding that drew them.
internal readonly struct TerminalBinding
{
    internal static bool LinkedDisplay(Item item)=>Character.Controlled is {} actor &&
        (actor.SelectedItem!=null || actor.SelectedSecondaryItem!=null) &&
        actor.SelectedItem!=item && actor.SelectedSecondaryItem!=item;
    private readonly Steering? helm;
    private readonly Submarine? vessel;
    private readonly Character? actor;

    internal TerminalBinding(Steering current)
    {
        helm=current;
        vessel=current.ControlledSub;
        actor=Character.Controlled;
    }

    internal bool Matches(Steering current) =>
        ReferenceEquals(helm,current) && ReferenceEquals(vessel,current.ControlledSub) &&
        ReferenceEquals(actor,Character.Controlled);
}

// Both panels display the same report. On the host, reading it can involve
// checking the wiring and connected vessels. Avoid doing that every draw.
internal sealed partial class AnalysisPanel
{
    private double readAt=double.NegativeInfinity;
    private TerminalBinding binding;
    private ControlAnalysisReport report;

    internal ControlAnalysisReport Read(Steering helm)
    {
        double now=Timing.TotalTime;
        if(!binding.Matches(helm) || now<readAt || now-readAt>=.20)
        {
            report=PrototypeRuntime.ReadControlAnalysis(helm);
            binding=new(helm);
            readAt=now;
        }
        return report;
    }

    internal void Request(Steering helm,ControlAnalysisReport displayed)
    {
        // The authority validates the displayed study and action again.
        readAt=double.NegativeInfinity;
        if(binding.Matches(helm) && displayed==report)
            PrototypeRuntime.RequestDisplayedAnalysis(helm,displayed,Character.Controlled);
    }

    internal static string ActionKey(ControlAnalysisReport report) => report.State switch
    {
        ControlAnalysisState.Testing => "AnalysisCancelRun",
        ControlAnalysisState.None => "AnalysisRun",
        _ => "AnalysisRepeat"
    };

    internal string Hint(Steering helm,ConsoleSnapshot snapshot)
    {
        if(snapshot.Motion!=ControlReadiness.CalibrationRequired || snapshot.Stale ||
           !PrototypeRuntime.ControlAnalysisAvailable || !helm.HasPower || helm.DisableControls)return "";
        ModSettingsNetwork.Poll();
        if(ModSettingsNetwork.ReadImmersiveCalibration()!=true)return "";
        var current=Read(helm);
        if(current.Reason=="AnalysisSync" || current.State==ControlAnalysisState.Testing)return "";
        return Prototype.TerminalMessage.CalibrationPath(TerminalText.Language,ActionKey(current));
    }
}
