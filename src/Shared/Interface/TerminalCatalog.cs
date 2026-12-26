using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EnhancedAutopilot.Prototype;

// Only presentation strings can be overlaid. Protocol aliases and arities belong to the DLL.
internal sealed partial class TerminalCatalog
{
    private static readonly TerminalCatalog BuiltIn = LoadEmbedded();
    internal static TerminalCatalog Default { get; private set; } = BuiltIn;
    internal static void Activate(TerminalCatalog? catalog) => Default=catalog??BuiltIn;
    internal string[] Languages { get; private set; }
    private readonly Dictionary<string,string> languageNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> generalFonts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> argumentCounts = new(StringComparer.Ordinal);
    internal IEnumerable<string> Keys => entries.Keys;
    internal string Language(string? language) => languageNames.TryGetValue(language?.Trim() ?? "", out string? id) ? id : "en";
    internal bool UseGeneralFont(string language) => generalFonts.Contains(Language(language));
    private static TerminalCatalog LoadEmbedded()
        => new(EmbeddedDocument());
    // Clone only the mutable dictionaries when an external pack actually exists.
    private TerminalCatalog(TerminalCatalog baseline)
    {
        Languages=baseline.Languages;
        languageNames=new(baseline.languageNames,StringComparer.OrdinalIgnoreCase);
        generalFonts=new(baseline.generalFonts,StringComparer.Ordinal);
        foreach(var (key,values) in baseline.entries)entries.Add(key,new(values,StringComparer.Ordinal));
        aliases=baseline.aliases;
        argumentCounts=baseline.argumentCounts;
    }
    internal TerminalCatalog(XDocument document)
    {
        if (document.Root?.Name != "localization" || (string?)document.Root.Attribute("fallback") != "en")
            throw new FormatException("Localization requires an English fallback.");
        var languages = new List<string>();
        foreach (var language in document.Root.Elements("language"))
        {
            string id = (string?)language.Attribute("id") ?? "";
            string gameName = (string?)language.Attribute("game") ?? "";
            string font = (string?)language.Attribute("font") ?? "mono";
            if (!Regex.IsMatch(id, "^[a-z][a-z0-9-]*$") || string.IsNullOrWhiteSpace(gameName) ||
                font is not ("mono" or "general") || !languageNames.TryAdd(id, id) ||
                !languageNames.TryAdd(gameName, id)) throw new FormatException("Invalid or duplicate language definition.");
            languages.Add(id);
            if (font == "general") generalFonts.Add(id);
        }
        Languages = languages.ToArray();
        if (!Languages.Contains("en")) throw new FormatException("English fallback language is missing.");
        foreach (var message in document.Root.Elements("message"))
        {
            string key = (string?)message.Attribute("id") ?? "";
            if (string.IsNullOrWhiteSpace(key)) throw new FormatException("Missing message ID.");
            var translations = new Dictionary<string, string>(StringComparer.Ordinal);
            string? signature = null;
            int argumentCount = 0;
            foreach (string language in Languages)
            {
                var values = message.Elements(language).ToArray();
                if (values.Length != 1 || string.IsNullOrWhiteSpace(values[0].Value))
                    throw new FormatException($"{key}: missing or duplicate {language} translation.");
                string value = values[0].Value;
                if (!ValidCharacters(value)) throw new FormatException($"{key}/{language}: invalid text character.");
                var format = CompositeFormat.Parse(value);
                string indices = string.Join(",", Regex.Matches(value, @"(?<!\{)(?:\{\{)*\{(\d+)[^{}]*\}")
                    .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().Order());
                if (signature != null && signature != indices)
                    throw new FormatException($"{key}: translation parameter mismatch.");
                signature = indices;
                argumentCount = format.MinimumArgumentCount;
                translations.Add(language, value);
            }
            if (!entries.TryAdd(key, translations)) throw new FormatException($"Duplicate message ID: {key}");
            argumentCounts.Add(key, argumentCount);
            foreach (var alias in message.Elements("alias"))
                if (!aliases.TryAdd(alias.Value.ToUpperInvariant(), key)) throw new FormatException($"Duplicate status alias: {alias.Value}");
        }
        if (entries.Count == 0) throw new FormatException("Empty localization catalog.");
    }
    private static bool ValidCharacters(string value)
    {
        foreach (var rune in value.EnumerateRunes())
            if (rune.Value == 0xfffd || Rune.GetUnicodeCategory(rune) is UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned ||
                Rune.IsControl(rune) && rune.Value is not ('\n' or '\t')) return false;
        return true;
    }
    internal bool Has(string key) => entries.ContainsKey(key);
    internal bool TryAlias(string source, out string key) => aliases.TryGetValue(source.ToUpperInvariant(), out key!);
    internal int ArgumentCount(string key) => argumentCounts[key];
    internal string Get(string key, string language) => entries.TryGetValue(key, out var entry)
        ? entry.TryGetValue(Language(language),out var value) ? value : BuiltIn.entries[key]["en"]
        : key.ToUpperInvariant();
    internal string Format(string key, string language, params object[] arguments)
    {
        if (!entries.ContainsKey(key)) throw new KeyNotFoundException(key);
        if (arguments.Length != argumentCounts[key]) throw new FormatException($"{key}: expected {argumentCounts[key]} parameters.");
        return string.Format(CultureInfo.InvariantCulture, Get(key, language), arguments);
    }
}
