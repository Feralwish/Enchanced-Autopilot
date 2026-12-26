namespace EnhancedAutopilot.Prototype;

// Barotrauma registers one enum and derives the number of wire bits from its
// range. Keep the same explicit values and the default Int32 on both sides.
internal enum NativeHeader
{
    NavigationQuery = 0, OperatorQuery = 1, SettingsQuery = 2, AnalysisQuery = 3, JournalQuery = 4,
    NavigationState = 5, OperatorState = 6, SettingsState = 7, AnalysisState = 8, JournalState = 9
}
