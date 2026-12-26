namespace EnhancedAutopilot.Prototype;

// One in-flight change per terminal. A poll or an old acknowledgement cannot confirm it.
internal sealed class OperatorPending
{
    private uint request;
    private double sent;
    private OptionRequestStatus status;
    private string? epoch;
    private OperatorView? expected;
    internal OptionRequestStatus Status(double now)
    {
        if (status == OptionRequestStatus.Pending && (now<sent || now-sent>=2))status=OptionRequestStatus.Rejected;
        return status;
    }
    internal bool Begin(uint sequence, double now,string? serverEpoch=null,OperatorView? expectedView=null)
    {
        if (Status(now) == OptionRequestStatus.Pending) return false;
        request = sequence; sent = now; status = OptionRequestStatus.Pending;
        epoch=serverEpoch;
        expected=expectedView;
        return true;
    }
    internal bool Complete(uint sequence, bool accepted, double now,string? serverEpoch=null,OperatorView? applied=null)
    {
        if (Status(now) != OptionRequestStatus.Pending || request != sequence) return false;
        status = accepted && epoch==serverEpoch && expected==applied
            ? OptionRequestStatus.Accepted : OptionRequestStatus.Rejected;
        return true;
    }
}
