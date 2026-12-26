namespace EnhancedAutopilot.Prototype;

// Pure permission rules. Incomplete CPU-budget work is never a blocked-passage proof.
internal static class IceClearancePolicy
{
    internal static bool Begin(bool silent,bool accelerated,bool proactive,bool travelling,
        bool obstructed,bool uncertain,bool safePassage,float blockedSeconds,float searchSeconds,
        bool unsafeHold,bool noSafeExit,bool defending)
    {
        // This is a complete timed passage of the whole hull, never merely a
        // command that can stop before hitting the wall. It overrides every protocol.
        if(!travelling||!obstructed||uncertain||safePassage)return false;
        if(defending&&noSafeExit)return true;
        if(!silent&&unsafeHold&&noSafeExit)return true;
        if(!silent&&proactive)return true;
        if(!silent&&accelerated)
            return !safePassage&&float.IsFinite(searchSeconds)&&searchSeconds>=5;
        return float.IsFinite(blockedSeconds)&&blockedSeconds>=10;
    }
}
