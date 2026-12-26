using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

public sealed class AutopilotSettings
{
    internal const string DefaultConsoleColor = "#36E558";
    public bool Enabled { get; set; } = true;
    public bool RequireSonar { get; set; } = true;
    public bool ImmersiveCalibration { get; set; } = true;
    public bool InterfaceHints {get;set;}=true;
    public string ConsoleColor { get; set; } = DefaultConsoleColor;
    public string ErrorColor { get; set; } = "#EF7777";
    public string WarningColor { get; set; } = "#F2D45C";
    internal Prototype.OperatorOptions Options { get; set; } = new();
}

public sealed partial class Mod
{
    public static AutopilotSettings Settings { get; private set; } = new();
    private static string? ConfigOverride=>Environment.GetEnvironmentVariable("ENHANCED_AUTOPILOT_NATIVE_CONFIG");
    private static string ConfigDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Daedalic Entertainment GmbH","Barotrauma","ModConfigs");
#if RELEASE_PACKAGE
    private const string ProfileName=ProfileUpgrade.DirectoryName;
    // Keep a failed first import isolated for the lifetime of this plugin.
    // A settings setter, host disconnect or report must not publish a profile.
    private static string? deferredDirectory;
    private static bool ImportDeferred=>deferredDirectory!=null && ConfigOverride==null;
#else
    private const string ProfileName="EnhancedAutopilotNativeBeta";
#endif
    internal static string DataDirectory=>ConfigOverride is {Length:>0} path ? path+".data" :
#if RELEASE_PACKAGE
        deferredDirectory ??
#endif
        Path.Combine(ConfigDirectory,ProfileName);
    internal static string ConfigPath=>ConfigOverride ?? Path.Combine(DataDirectory,"Settings.xml");
    private static bool recoveryPending;
    internal static string CalibrationPath=>ConfigOverride is {Length:>0} path ? path+".calibrations.json" :
        Path.Combine(DataDirectory,"CalibrationProfiles.json");
    internal static Prototype.OperatorOptions DefaultVoyageOptions {get;private set;}=new();

    private static void LoadSettings()
    {
#if RELEASE_PACKAGE
        if(ImportDeferred)return;
#endif
        Settings = new();
        DefaultVoyageOptions=new();
        Prototype.CampaignSettings.Reset();
        Prototype.OperatorControl.ResetAuthority();
        // Complete any interrupted settings reset before a campaign reads
        // its per-save overrides. Do not disable navigation for read-only
        // profiles. A write must first succeed at the same recovery check.
        recoveryPending=!WithSettingsLock(_=>true,loading:true);
#if RELEASE_PACKAGE
        if(recoveryPending && ConfigOverride==null && !ProfileUpgrade.Published(ConfigDirectory))
        {
            string temporary=ProfileName+".deferred-"+Guid.NewGuid().ToString("N");
            deferredDirectory=Path.Combine(ConfigDirectory,temporary);
            Log("2.x profile import deferred. Settings changes are disabled until restart. Session files: "+temporary,Color.Yellow);
            return;
        }
#endif
        try
        {
            if (!File.Exists(ConfigPath)) return;
            var root = ReadSettings(ConfigPath).Root;
            if (bool.TryParse(root?.Element("Enabled")?.Value, out bool enabled)) Settings.Enabled = enabled;
            if (bool.TryParse(root?.Element("RequireSonar")?.Value, out bool requireSonar)) Settings.RequireSonar = requireSonar;
            if (bool.TryParse(root?.Element("ImmersiveCalibration")?.Value, out bool immersive))
                Settings.ImmersiveCalibration = immersive;
            if(bool.TryParse(root?.Element("InterfaceHints")?.Value,out bool hints))Settings.InterfaceHints=hints;
            if (TryColor(root?.Element("ConsoleColor")?.Value, out string color)) Settings.ConsoleColor = color;
            if(TryColor(root?.Element("ErrorColor")?.Value,out string error))Settings.ErrorColor=error;
            if(TryColor(root?.Element("WarningColor")?.Value,out string warning))Settings.WarningColor=warning;
            Settings.Options=DefaultVoyageOptions=Prototype.OperatorOptions.Load(root);
        }
        catch (Exception e) { Log("Config defaults: " + e.Message, Color.Yellow); }
    }
    internal static bool TryColor(string? value,out string color)
    {
        color=value?.Trim().Trim('[',']').ToUpperInvariant() ?? "";
        return color.Length==7 && color[0]=='#' && color.AsSpan(1).ToString().All(Uri.IsHexDigit);
    }
    internal static bool SetRequireSonar(bool value)
    {
        if (!WriteSettings(root => root.SetElementValue("RequireSonar", value))) return false;
        Settings.RequireSonar = value;
        return true;
    }
    internal static bool SetInterfaceHints(bool enabled)
    {
        if(!WriteSettings(root=>root.SetElementValue("InterfaceHints",enabled)))return false;
        Settings.InterfaceHints=enabled;
        return true;
    }
    internal static bool SetConsoleColor(string value)
    {
        if(!TacticalBridge.AllowsCustomPalette || !TryColor(value,out string color))return false;
        if (!WriteSettings(root => root.SetElementValue("ConsoleColor", color))) return false;
        Settings.ConsoleColor=color;
        return true;
    }
    internal static bool SetConsoleColors(string panel,string failure,string warning)
    {
        if(!TryColor(panel,out panel) || !TryColor(failure,out failure) || !TryColor(warning,out warning))return false;
        if(!WriteSettings(root=>
        {
            root.SetElementValue("ConsoleColor",panel);
            root.SetElementValue("ErrorColor",failure);
            root.SetElementValue("WarningColor",warning);
        }))return false;
        Settings.ConsoleColor=panel;Settings.ErrorColor=failure;Settings.WarningColor=warning;
        return true;
    }
    internal static bool SetImmersiveCalibration(bool value)
    {
        if (!WriteSettings(root => root.SetElementValue("ImmersiveCalibration", value))) return false;
        Settings.ImmersiveCalibration = value;
        return true;
    }
    internal static bool SetOperatorOptions(Prototype.OperatorOptions options)
    {
        // Validate every field even for internal callers; unsupported integrations must not activate from XML.
        if (!options.IsValid) return false;
        if(recoveryPending)
        {
            // A change calculated from fallback values cannot be replayed
            // against a recovered profile. Publish it for a fresh edit.
            if(!WithSettingsLock(_=>true))return false;
            recoveryPending=false;
            Prototype.CampaignSettings.Reset();
            Prototype.CampaignSettings.Refresh();
            Prototype.OperatorControl.CampaignChanged();
            return false;
        }
        if(Prototype.CampaignSettings.Key is {} key)
        {
            if(!WithSettingsLock(_=>Prototype.CampaignSettings.Save(key,options)))return false;
        }
        else
        {
            if(!WriteSettings(options.WriteTo))return false;
            DefaultVoyageOptions=options;
        }
        Settings.Options = options;
        return true;
    }
    // A child server can share Settings.xml with the menu host. An operator's
    // request resets gameplay on the server and presentation only on that
    // operator's client, after the server confirms the change.
#if CLIENT
    internal static bool RestoreLocalPresentation()=>ResetSettings(shared:false);
#endif
    internal static bool RestoreDefaults()=>ResetSettings(shared:true);

    private static bool ResetSettings(bool shared)
    {
        var defaults=new AutopilotSettings();
#if CLIENT
        bool palette=TacticalBridge.AllowsCustomPalette;
#endif
        if(!WriteSettings(root=>
        {
            if(shared)
            {
                root.SetElementValue("RequireSonar",defaults.RequireSonar);
                root.SetElementValue("ImmersiveCalibration",defaults.ImmersiveCalibration);
                defaults.Options.WriteTo(root);
            }
#if CLIENT
            root.SetElementValue("InterfaceHints",defaults.InterfaceHints);
            if(palette)
            {
                root.SetElementValue("ConsoleColor",defaults.ConsoleColor);
                root.SetElementValue("ErrorColor",defaults.ErrorColor);
                root.SetElementValue("WarningColor",defaults.WarningColor);
            }
#endif
        },resetVoyages:shared))return false;
#if CLIENT
        Settings.InterfaceHints=defaults.InterfaceHints;
        if(palette)
        {
            Settings.ConsoleColor=defaults.ConsoleColor;
            Settings.ErrorColor=defaults.ErrorColor;
            Settings.WarningColor=defaults.WarningColor;
        }
#endif
        if(shared)
        {
            recoveryPending=false;
            Settings.RequireSonar=defaults.RequireSonar;
            Settings.ImmersiveCalibration=defaults.ImmersiveCalibration;
            Settings.Options=DefaultVoyageOptions=defaults.Options;
            Prototype.OperatorControl.SettingsRestored();
        }
        return true;
    }

    private static XDocument ReadSettings(string path)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        return XDocument.Load(stream);
    }

    // The local host and the game client share this XML, even though their
    // setters run in different processes. Hold one short lease for the entire
    // read-modify-replace operation so unrelated edits survive on both sides.
    private static string SettingsLockName(string path)
    {
        var full=Path.GetFullPath(path);
        if(OperatingSystem.IsWindows())full=full.ToUpperInvariant();
        return "EnhancedAutopilot.Native.Settings."+Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full)));
    }

    private static bool WithSettingsLock(Func<string,bool> operation,bool loading=false)
    {
#if RELEASE_PACKAGE
        if(ImportDeferred)return false;
#endif
        try
        {
            string path=ConfigPath;
            using var mutex=new Mutex(false,SettingsLockName(path));
            int wait=150;
#if RELEASE_PACKAGE
            // A second process may start while the first is importing a large journal.
            if(loading && ConfigOverride==null)wait=5000;
#endif
            try
            {
                if(!mutex.WaitOne(wait))throw new IOException("Settings file busy. Try again.");
            }
            catch(AbandonedMutexException) { /* Acquired. Read the last atomic commit. */ }
            try
            {
#if RELEASE_PACKAGE
                if(loading && ConfigOverride==null)
                    ProfileUpgrade.Ensure(ConfigDirectory,msg=>Log(msg,Color.Yellow));
#endif
                VoyageSettingsReset.Recover(DataDirectory,path);
                return operation(path);
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error) { Log("Settings: " + error.Message, Color.Yellow); return false; }
    }
    private static bool WriteSettings(Action<XElement> update,bool resetVoyages=false) =>
        WithSettingsLock(path=>
        {
            string? directory=Path.GetDirectoryName(path);
            if(!string.IsNullOrEmpty(directory))Directory.CreateDirectory(directory);
            var document=File.Exists(path) ? ReadSettings(path) : new XDocument(new XElement("EnhancedAutopilot"));
            if(document.Root==null)return false;
            update(document.Root);
            if(resetVoyages)VoyageSettingsReset.Commit(DataDirectory,path,document,msg=>Log(msg,Color.Yellow));
            else
            {
                string temporary=path+".tmp";
                document.Save(temporary);
                File.Move(temporary,path,true);
            }
            return true;
        });

}
