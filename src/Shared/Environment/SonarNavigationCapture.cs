using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal static class SonarNavigationCapture
{
    internal static SonarNavigationProblem Problem(Steering terminal)
    {
        var sonar=terminal.Item.GetComponent<Sonar>();
        if(sonar==null)return SonarNavigationProblem.Missing;
        bool connected=true, receiverPowered=true;
        if(sonar.UseTransducers)
        {
            // Steering selects the vessel from the first receiver. Sonar can
            // still use a second live receiver wired to it on that same vessel.
            connected=receiverPowered=false;
            if (terminal.ControlledSub is {} vessel &&
                sonar.connectedTransducers.FirstOrDefault()?.Transducer?.Item.Submarine==vessel)
            {
                foreach (var entry in sonar.connectedTransducers)
                {
                    if (entry is not {DisconnectTimer:>0} || entry.Transducer is not {IsActive:true} transducer ||
                        transducer.Item.Removed || !(transducer.Item.Condition>0) || transducer.Item.Submarine!=vessel)
                        continue;
                    connected=true;
                    if (transducer.HasPower) { receiverPowered=true; break; }
                }
            }
        }
        if(TacticalSonarModes.TryNavigationState(terminal.Item,out bool powered,out bool scanning))
            return SonarNavigationGate.Check(true,!sonar.Item.Removed&&sonar.Item.Condition>0,
                powered&&receiverPowered,sonar.UseTransducers,connected,scanning);
        return SonarNavigationGate.Check(true,!sonar.Item.Removed&&sonar.Item.Condition>0&&sonar.IsActive,
            sonar.HasPower && receiverPowered,sonar.UseTransducers,connected,sonar.CurrentMode==Sonar.Mode.Active);
    }
}
