using System.Globalization;

namespace EnhancedAutopilot.Prototype;

// A message is a stable key and parameters; external mission/location data stays literal.
internal sealed record TerminalMessage(string Key, object[] Arguments, string? Literal = null)
{
    internal static TerminalMessage Text(string key, params object[] arguments) => new(key, arguments);
    internal static TerminalMessage Data(string value) => new("", Array.Empty<object>(), value);
    internal static string CalibrationPath(string language,string action)
    {
        string Label(string key)=>TerminalCatalog.Default.Get(key,language);
        return $"{Label("Config")} → {Label("AnalysisMenu")} → {Label(action)}";
    }
    internal string Render(string language, TerminalCatalog? catalog = null)
    {
        if (Literal != null) return Literal;
        catalog ??= TerminalCatalog.Default;
        return catalog.Format(Key, language, Arguments.Select(a => a is TerminalMessage message ? message.Render(language, catalog) : a).ToArray());
    }
}

// Compatibility boundary for the existing v5 console protocol. Navigation does not
// depend on the UI language, and older peers can keep sending their existing strings.
internal static class LegacyTerminalMessage
{
    internal static TerminalMessage Parse(string original)
    {
        var catalog = TerminalCatalog.Default;
        string canonical = original.ToUpperInvariant();
        const string incompatible="НЕСОВМЕСТИМЫЙ КОМПОНЕНТ (",unsupported=" НЕ ПОДДЕРЖИВАЕТСЯ АВТОПИЛОТОМ)";
        if(canonical.StartsWith(incompatible,StringComparison.Ordinal) && canonical.EndsWith(unsupported,StringComparison.Ordinal))
            return TerminalMessage.Text("IncompatibleComponent",TerminalMessage.Data(canonical[incompatible.Length..^unsupported.Length]));
        if (catalog.TryAlias(canonical, out string key)) return TerminalMessage.Text(key);
        const string attemptPrefix = "ПОПЫТКА ";
        if (canonical.StartsWith(attemptPrefix, StringComparison.Ordinal))
        {
            var counts = canonical[attemptPrefix.Length..].Split('/');
            if (counts.Length == 2 && Number(counts[0], out int attempt) && attempt > 0 &&
                Number(counts[1], out int maximum) && maximum >= attempt)
                return TerminalMessage.Text("ApproachAttempt", attempt, maximum);
        }
        foreach (var (prefix, suffix, id) in new[]
        {
            ("ОЖИДАНИЕ ВОЗВРАЩЕНИЯ ЭКИПАЖА (", ")", "CrewWaiting"),
            ("ОТПЛЫТИЕ ЧЕРЕЗ ", " С", "DepartureCountdown"),
            ("СТЫКОВКА ЧЕРЕЗ ", " СЕКУНД", "DockingCountdown"),
            ("ОЖИДАНИЕ ВОЗВРАЩЕНИЯ ЭКИПАЖА: ", "", "CrewWaitingReason"),
            ("ОТСЧЕТ: ", " С", "DepartureCountdownReason"),
            ("ОТСЧЁТ: ", " С", "DepartureCountdownReason")
        })
            if (canonical.StartsWith(prefix, StringComparison.Ordinal) && canonical.EndsWith(suffix, StringComparison.Ordinal) &&
                canonical.Length >= prefix.Length + suffix.Length &&
                Number(canonical.Substring(prefix.Length, canonical.Length - prefix.Length - suffix.Length), out int number))
                return TerminalMessage.Text(id, number);
        // A count in parentheses belongs to its localized template, before
        // treating parentheses as a generic list of status explanations.
        int reasonStart = canonical.IndexOf(" (", StringComparison.Ordinal);
        if (reasonStart > 0 && canonical.EndsWith(')') && catalog.TryAlias(canonical[..reasonStart], out key))
        {
            if(key=="CrewWaitingPlain")return TerminalMessage.Data(canonical);
            var result = TerminalMessage.Text(key);
            foreach (string reason in canonical[(reasonStart + 2)..^1].Split(") (", StringSplitOptions.None))
                result = TerminalMessage.Text("Status.WithReason", result, Parse(reason));
            return result;
        }
        const string directPrefix = "Автоматическое следование к ";
        if (original.StartsWith(directPrefix, StringComparison.Ordinal))
            return TerminalMessage.Text("DirectDestination", TerminalMessage.Data(original[directPrefix.Length..].ToUpperInvariant()));
        return TerminalMessage.Data(canonical);
    }
    private static bool Number(string value, out int number) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
}
