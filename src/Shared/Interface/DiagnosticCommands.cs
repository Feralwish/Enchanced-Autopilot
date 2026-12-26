using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// Local diagnostics only. A server never runs these on behalf of a client.
internal sealed class DiagnosticCommands : IDisposable
{
    private readonly List<DebugConsole.Command> owned=new();
    private readonly List<(string Name,string Help)> installed=new();
    private long? lastReport;
    internal void Install()
    {
        foreach(var section in DiagnosticReadout.Sections)
            Register(section.Name,section.Help,helm=>
            {
                var scope=DiagnosticScope.Find(helm);
                var readout=new DiagnosticReadout(scope.Focus){Station=scope.Station};
                foreach(string line in readout.Lines(section))Mod.Log(line);
                if(section.Name=="ea_status")
                    foreach(var line in scope.Lines())Mod.Log("ea_posts "+DiagnosticText.Line(line));
            });
        Register("ea_report","Save local diagnostics with onboard posts. A selected helm sets the focus.",Save);
        Register("ea_help","List available Enhanced Autopilot commands.",Help);
#if CLIENT
        Register("ea_report_last","Export the last saved incident to a local TXT.",_=>
        {
            if(DiagnosticReport.Previous() is {} previous)Export(previous);
            else Mod.Log("ea_report_last no saved incident");
        });
        Register("ea_resync","Request fresh state for the selected helm without changing orders.",Refresh);
        Register("ea_loc_status","Show the active language, sources and translation coverage.",_=>AutopilotLocalization.Status());
        Register("ea_loc_check","Check enabled translation packs without applying them.",_=>AutopilotLocalization.Check());
        Register("ea_loc_reload","Reload enabled translation packs and steering orders.",_=>AutopilotLocalization.Reload());
        Register("ea_loc_export","Export a new English XML translation template.",_=>AutopilotLocalization.Export());
#endif
    }

    private void Register(string name,string help,Action<Steering?> run)
    {
        try
        {
            if(DebugConsole.FindCommand(name)!=null)
            {
                Mod.Log($"{name} already registered. Skipping this command.");
                return;
            }
            var command=new DebugConsole.Command(name,help,args=>
            {
                if(!Mod.Active)return;
                try
                {
#if CLIENT
                    if(args.Length!=0){Mod.Log("Usage: "+name);return;}
                    run(name=="ea_resync"?SelectedHelm():ReportHelm());
#else
                    if(args.Length==0){run(null);return;}
                    if(args.Length==1 && ushort.TryParse(args[0],out var id) &&
                       Resolve(Entity.FindEntityByID(id) as Item) is {} helm){run(helm);return;}
                    Mod.Log("Usage: "+name+" [terminal ID]");
#endif
                }
                catch(Exception error){Mod.Log($"{name} failed ({error.GetType().Name})");}
            },null,false);
#if CLIENT
            command.RelayToServer=false;
            command.OnClientExecute=command.OnExecute;
#else
            command.OnClientRequestExecute=static (_,_,_)=>{};
#endif
            DebugConsole.Commands.Add(command);
            owned.Add(command);
            installed.Add((name,help));
        }
        catch(Exception error){Mod.Log($"Cannot register {name} ({error.GetType().Name})");}
    }

    public void Dispose()
    {
        foreach(var command in owned)
        {
            DebugConsole.Commands.Remove(command);
            command.Dispose();
        }
        owned.Clear();
        installed.Clear();
    }

    private static Steering? Resolve(Item? item)=>item is {Removed:false}?TacticalBridge.Resolve(item):null;
#if CLIENT
    internal static Steering? ReportHelm()
    {
        static Steering? Existing(Item? item)=>item is {Removed:false} && TacticalBridge.ExistingHelm(item) is {} h &&
            DiagnosticScope.Eligible(h)?h:null;
        var actor=Character.Controlled;
        return Existing(actor?.SelectedItem)??Existing(actor?.SelectedSecondaryItem);
    }

    internal static Steering? SelectedHelm()
    {
        var actor=Character.Controlled;
        return Resolve(actor?.SelectedItem)??Resolve(actor?.SelectedSecondaryItem);
    }
#endif

    private void Help(Steering? _)
    {
#if CLIENT
        Mod.Log("ea_help Run ea_report for the current snapshot or ea_report_last for the last saved incident.");
#else
        Mod.Log("ea_help Append a helm ID to inspect one helm, e.g. ea_report 582.");
#endif
        foreach(var item in installed)Mod.Log($"ea_help {item.Name} - {item.Help}");
    }

    private void Save(Steering? helm)
    {
        if(lastReport is {} previous && System.Diagnostics.Stopwatch.GetElapsedTime(previous).TotalSeconds<2)
        {Mod.Log("ea_report throttled (2s)");return;}
        Export(DiagnosticReport.Capture(helm));
    }
    private void Export(DiagnosticReport report)
    {
        if(lastReport is {} previous && System.Diagnostics.Stopwatch.GetElapsedTime(previous).TotalSeconds<2)
        {Mod.Log("ea_report throttled (2s)");return;}
        string path=report.Save();
        lastReport=System.Diagnostics.Stopwatch.GetTimestamp();
        Mod.Log($"ea_report saved ({report.Source}, helm={report.HelmId}) {path}");
    }

#if CLIENT
    private static void Refresh(Steering? helm)
    {
        string result=GameMain.Client==null?"offline":helm==null?"no-terminal":OperatorNetwork.Refresh(helm);
        Mod.Log("ea_resync "+result);
    }
#endif
}
