using Barotrauma;

using System.Reflection;
using System.Text;
using System.Collections;

namespace EnhancedAutopilot.Prototype;

// Native language/font selection is the only game-dependent localization layer.
internal static class TerminalText
{
    private static string cachedLanguage = "";
    private static readonly Dictionary<string,string> stateCache = new(StringComparer.Ordinal);
    private static FontSelection? fontSelection;
    private static int fontRevision;
    internal static void Initialize()
    {
        stateCache.Clear();cachedLanguage="";fontSelection=null;
    }
    internal static string Language => TerminalCatalog.Default.Language(GameSettings.CurrentConfig.Language.Value.ToString());
    internal static GUIFont Font
    {
        get
        {
            var catalog=TerminalCatalog.Default;
            string language=Language;
            var preferred=catalog.UseGeneralFont(language)?GUIStyle.Font:GUIStyle.MonospacedFont;
            var general=GUIStyle.Font;
            if(fontSelection==null || !fontSelection.Matches(catalog,language,preferred,general))
            {
                fontSelection=new FontSelection(catalog,language,preferred,general);
                fontRevision++;
            }
            return fontSelection.Selected;
        }
    }
    internal static int FontRevision { get { _=Font;return fontRevision; } }

    // Validate actual FreeType character indices, not advance widths or replacement glyphs.
    // Native GUIFont wrappers survive language/style reloads: cache the resolved font of
    // every character category too. Normal reads only compare those native instances.
    private sealed class FontSelection
    {
        private readonly TerminalCatalog catalog;
        private readonly string language;
        private readonly GUIFont preferred,general;
        private readonly string[] probes;
        private readonly object?[] preferredFonts,generalFonts;
        internal GUIFont Selected { get; }
        internal FontSelection(TerminalCatalog catalog,string language,GUIFont preferred,GUIFont general)
        {
            this.catalog=catalog;this.language=language;this.preferred=preferred;this.general=general;
            var texts=catalog.Keys.Select(key=>catalog.Get(key,language)).SelectMany(text=>new[]{text,text.ToUpperInvariant()}).ToList();
            texts.Add("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789[]()/\\|—:.-");
            // Names and arguments need the whole Russian alphabet, including letters
            // which happen not to occur in the current translated UI catalog.
            if(language=="ru") texts.Add("АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯабвгдеёжзийклмнопрстуфхцчшщъыьэюя");
            probes=texts.GroupBy(text=>TextManager.GetSpeciallyHandledCategories(text))
                .Select(group=>group.OrderBy(text=>text.Length).First()).ToArray();
            preferredFonts=probes.Select(text=>(object?)preferred.GetFontForStr(text)).ToArray();
            generalFonts=probes.Select(text=>(object?)general.GetFontForStr(text)).ToArray();
            if(Covers(preferred,texts)) Selected=preferred;
            else
            {
                Selected=general;
                bool covered=Covers(general,texts);
                Mod.Log(covered?"Terminal font: using native general font for "+language+" (preferred font lacks required glyphs)."
                    :"Terminal font: required glyphs unavailable for "+language+"; retaining native general font.");
            }
        }
        internal bool Matches(TerminalCatalog current,string currentLanguage,GUIFont currentPreferred,GUIFont currentGeneral)
        {
            if(!ReferenceEquals(catalog,current)||language!=currentLanguage ||
                !ReferenceEquals(preferred,currentPreferred)||!ReferenceEquals(general,currentGeneral))return false;
            for(int i=0;i<probes.Length;i++)
                if(!ReferenceEquals(preferredFonts[i],preferred.GetFontForStr(probes[i])) ||
                    !ReferenceEquals(generalFonts[i],general.GetFontForStr(probes[i])))return false;
            return true;
        }
        private static bool Covers(GUIFont font,IEnumerable<string> texts)
        {
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
            var checkedGlyphs=new HashSet<(object,int)>();
            var faces=new Dictionary<object,(object Face,MethodInfo Index,IDictionary? StaticAtlas)>();
            try
            {
                foreach(string text in texts)
                {
                    var native=font.GetFontForStr(text);
                    if(native==null)return false;
                    if(!faces.TryGetValue(native,out var entry))
                    {
                        object? face=native.GetType().GetField("face",flags)?.GetValue(native);
                        var index=face?.GetType().GetMethod("GetCharIndex",new[]{typeof(uint)});
                        if(face==null||index==null)return false;
                        // A static atlas never loads missing entries during drawing.
                        // A dynamic atlas is intentionally allowed to load them later.
                        object? dynamicLoading=native.GetType().GetProperty("DynamicLoading",flags)?.GetValue(native);
                        if(dynamicLoading is not bool)return false;
                        IDictionary? staticAtlas=null;
                        if(!(bool)dynamicLoading)
                        {
                            staticAtlas=native.GetType().GetField("texCoords",flags)?.GetValue(native) as IDictionary;
                            if(staticAtlas==null)return false;
                        }
                        faces.Add(native,entry=(face,index,staticAtlas));
                    }
                    foreach(var rune in text.EnumerateRunes())
                        if(!Rune.IsWhiteSpace(rune) && !Rune.IsControl(rune) && checkedGlyphs.Add((native,rune.Value)) &&
                            ((uint)entry.Index.Invoke(entry.Face,new object[]{(uint)rune.Value})! == 0 ||
                             entry.StaticAtlas!=null&&!entry.StaticAtlas.Contains((uint)rune.Value)))return false;
                }
                return true;
            }
            catch(Exception exception)
            {
                Mod.Log("Terminal font glyph check unavailable: "+exception.GetBaseException().Message);
                return false;
            }
        }
    }
    internal static string Upper(string text) => text.ToUpperInvariant();
    internal static string Get(string key) => TerminalCatalog.Default.Get(key, Language);
    internal static string Format(string key, params object[] arguments) => TerminalMessage.Text(key, arguments).Render(Language);
    internal static string State(string original)
    {
        string language = Language;
        if (cachedLanguage != language) { stateCache.Clear(); cachedLanguage = language; }
        if (stateCache.TryGetValue(original, out string? rendered)) return rendered;
        if (stateCache.Count >= 256) stateCache.Clear();
        return stateCache[original] = LegacyTerminalMessage.Parse(original).Render(language);
    }
}
