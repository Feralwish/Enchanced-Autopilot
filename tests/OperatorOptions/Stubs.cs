namespace Barotrauma { internal sealed class Stub { } }
namespace Barotrauma
{
    internal sealed class TestFace
    {
        internal readonly HashSet<uint> Missing = new();
        internal int Calls;
        public uint GetCharIndex(uint value) { Calls++;return Missing.Contains(value)?0u:1u; }
    }
    internal sealed class ScalableFont
    {
        internal readonly TestFace face = new();
        internal readonly Dictionary<uint,int> texCoords = new();
        public bool DynamicLoading { get; set; } = true;
    }
    internal sealed class GUIFont
    {
        internal ScalableFont Native = new();
        internal ScalableFont GetFontForStr(string text) => Native;
    }
    internal static class TextManager
    {
        internal static int GetSpeciallyHandledCategories(string text)
            => text.Any(c=>c>='\u0400' && c<='\u04ff')?2:text.Any(c=>c>='\u4e00')?1:0;
    }
    internal static class GUIStyle { internal static GUIFont Font { get; } = new(); internal static GUIFont MonospacedFont { get; } = new(); }
    internal static class GameSettings { internal static TestConfig CurrentConfig { get; } = new(); }
    internal sealed class TestConfig { internal TestLanguage Language { get; } = new(); }
    internal sealed class TestLanguage { internal string Value { get; set; } = "russian"; }
    internal static class ContentPackageManager { internal static TestPackages EnabledPackages { get; } = new(); }
    internal sealed class TestPackages { internal TestPackage[] All { get; } = Array.Empty<TestPackage>(); }
    internal sealed class TestPackage { internal string Name { get; } = ""; internal string Dir { get; } = ""; }
}
namespace Barotrauma.Items.Components { internal sealed class Steering { } }
namespace EnhancedAutopilot
{
    internal sealed class TestSettings { internal Prototype.OperatorOptions Options { get; set; } = new(); }
    internal static class Mod
    {
        internal static bool IsOwnPackage(string name) => name=="Enhanced Autopilot";
        internal static TestSettings Settings { get; } = new();
        internal static bool FailSave;
        internal static void Log(string message) { }
        internal static bool SetOperatorOptions(Prototype.OperatorOptions options)
        { if (FailSave) return false; Settings.Options = options; return true; }
    }
}
namespace EnhancedAutopilot.Prototype
{
    internal static class CampaignSettings { internal static void Refresh() { } internal static bool PrepareChange()=>true; internal static void DefaultsRestored(){} }
    internal static class AutopilotScope { internal static bool Allows(Barotrauma.Items.Components.Steering terminal) => true; }
    internal static class OperatorNetwork { internal static void ResetCaches() { } }
}
