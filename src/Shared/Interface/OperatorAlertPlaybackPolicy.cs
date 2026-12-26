namespace EnhancedAutopilot.Prototype;

internal readonly record struct AlertPlaybackDecision(bool Play, bool Stop);
// No local fifteen-second timer: only an authority sequence may start a four-beep burst.
internal sealed class OperatorAlertPlaybackPolicy
{
    private int sequence;
    private byte kind;
    private bool active;
    internal AlertPlaybackDecision Update(int incomingSequence, byte incomingKind, bool allowed)
    {
        if (incomingSequence > 0 && incomingSequence < sequence)
        {
            bool staleStop = !allowed && active;
            if (staleStop) active = false;
            return new(false, staleStop);
        }
        bool valid = allowed && incomingSequence > 0 && incomingKind is 1 or 2;
        bool fresh = incomingSequence > sequence;
        bool stop = active && (!valid || fresh || incomingKind != kind);
        bool play = valid && fresh;
        if (incomingSequence > 0) sequence = incomingSequence;
        kind = incomingKind;
        active = valid && (play || active && !stop);
        return new(play, stop);
    }
}
