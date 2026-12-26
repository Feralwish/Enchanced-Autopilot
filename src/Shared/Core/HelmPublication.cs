using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeRuntime
{
    internal static Vector2 PublishedCommand(Steering terminal) =>
        Selected(terminal) && terminal.HasPower && !terminal.Item.Removed &&
        terminal.ControlledSub is {} vessel && TryContext(vessel,out var c) &&
        c.Owner==terminal && !c.Suspended && !c.EmergencyStopped &&
        c.MissionMode==MissionSelected(terminal) ? c.Output.Sent : Vector2.Zero;

    internal static void RevokeDescentOffers(Context c)
    {
        if(!c.Descent.Ready)return;
        // A remote terminal can already point at the next craft. The resume
        // offer belongs to the hull whose observation was interrupted.
        foreach(var pair in ActiveVessels)
            if(ReferenceEquals(pair.Value,c))
            {
                PrototypeNetwork.InvalidateModeRequests(pair.Key);
                return;
            }
    }
}
