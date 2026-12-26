using System.Globalization;
using System.Text;
namespace EnhancedAutopilot.Prototype;

internal static class DiagnosticText
{
    // Opaque comparison keys for user-defined seeds and complete ordered manifests.
    internal static string Fingerprint(string input) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(input)).AsSpan(0,8));

    internal static string MapSeed(string? seed)
    {
        if(string.IsNullOrEmpty(seed))return "missing";
        // A custom seed is free text. Only disclose standard location pairs.
        if(seed.Length<=128 && System.Text.RegularExpressions.Regex.IsMatch(seed,
            @"\A(?:LocationName\.[a-zA-Z_]{1,32}\.[0-9]{1,10}){2}\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant))return seed;
        return "tag-"+Fingerprint(seed);
    }

    internal static string Identifier(string? id) =>
        id is {Length:>0 and <=64} && id.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? id : "?";

    // Bounded single-line records even when a server or a mod supplies unusual display text.
    internal static string Line(string input)
    {
        // Old peers may include the radio channel in a wiring status.
        if(input.Contains("channel=",StringComparison.OrdinalIgnoreCase))
            input=System.Text.RegularExpressions.Regex.Replace(input,@"(?i)channel=[+-]?[0-9]+","channel=hidden");
        const int limit=720;
        var result=new StringBuilder(Math.Min(input.Length,limit));
        foreach(var rune in input.EnumerateRunes())
        {
            if(result.Length+rune.Utf16SequenceLength>limit-3){result.Append("...");break;}
            if(Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
               UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)result.Append(' ');
            else result.Append(rune);
        }
        return result.ToString();
    }
}
