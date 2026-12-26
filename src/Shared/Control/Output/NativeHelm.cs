using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot.Prototype;

internal static class NativeHelm
{
    // Both adapters use wire values here, including replicated and trial
    // samples. Never allow a non-finite value into the native steering state.
    internal static void Write(Steering terminal,Vector2 command)
    {
        if(!float.IsFinite(command.X) || !float.IsFinite(command.Y))
            throw new ArithmeticException("Invalid control output");
        terminal.TargetVelocity=command;
    }

    internal static void Stop(Steering terminal)=>Write(terminal,Vector2.Zero);
}
