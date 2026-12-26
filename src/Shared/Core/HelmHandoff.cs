namespace EnhancedAutopilot.Prototype;

internal enum HandoffReason : byte { Selector, ExplicitClaim, ManualHold }
internal readonly record struct HelmHandoff(ushort From,ushort To,HandoffReason Reason,double At)
{
    internal HelmHandoff Assign(ushort previous,ushort next,HandoffReason reason,double now)
    {
        // A removed console can have been detached before its replacement
        // claims the vessel. Never keep a reference to the old item.
        ushort from=previous==0?To:previous;
        return from==next ? this : new(from,next,reason,now);
    }
}
