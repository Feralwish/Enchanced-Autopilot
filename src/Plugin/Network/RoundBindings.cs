namespace EnhancedAutopilot.Prototype;

// Drop entity references even when nobody opens the next round's terminal.
// Keep transport registrations and outstanding connection receipts alive.
internal static class RoundBindings
{
    internal static void Release()
    {
        PrototypeNetwork.ReleaseRound();
        OperatorNetwork.ReleaseRound();
        ControlAnalysisNetwork.ReleaseRound();
        VoyageJournalNetwork.ReleaseRound();
        ModSettingsNetwork.ReleaseRound();
    }
}
