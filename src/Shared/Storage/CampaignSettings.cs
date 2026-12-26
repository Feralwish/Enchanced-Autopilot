using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Barotrauma;

namespace EnhancedAutopilot.Prototype;

internal static class CampaignSettings
{
    private static GameSession? session;
    private static string? savePath, campaignSeed;
    private static bool initialized, readFailed, readingLegacy;
    private static long retryAt;
    private static readonly HashSet<string> skippedLegacy=new();
    // The journal and calibration store both already scope their records by seed.
    // Preserve their existing slot names, even when settings need a new sidecar.
    internal static string? Key {get;private set;}
    internal static string? ProfileKey {get;private set;}
    private static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
    private static string PathFor(string key)=>Path.Combine(Mod.DataDirectory,"VoyageSettings",key+".xml");

    // Called on the navigation path. Throttle background retries, but a
    // deliberate edit must always try to recover before deriving new options.
    internal static void Refresh()=>TryRefresh(false);
    internal static bool PrepareChange()=>TryRefresh(true);

    private static bool TryRefresh(bool editing)
    {
        if(!PrototypeRuntime.IsAuthority)return false;
        var current=GameMain.GameSession;
        bool campaign=current?.GameMode is CampaignMode;
        string? path=campaign?current!.DataPath.SavePath:null;
        string? seed=campaign?current!.Map?.Seed:null;
        bool waiting=campaign && (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(seed));
        bool same=initialized && ReferenceEquals(session,current) && path==savePath && seed==campaignSeed;
        if(same)
        {
            if(!readFailed)return !waiting;
            if(!editing && System.Environment.TickCount64<retryAt)return false;
        }
        else
        {
            if(initialized)OperatorControl.CampaignChanged();
            initialized=true;
            session=current;
            savePath=path;
            campaignSeed=seed;
            Key=ProfileKey=null;
            readFailed=readingLegacy=false;
            Mod.Settings.Options=Mod.DefaultVoyageOptions;
        }
        // A campaign map can arrive after GameSession. An early edit must not
        // leak into global defaults or create a seedless settings file.
        if(waiting)return false;
        try
        {
            if(!string.IsNullOrWhiteSpace(path))
            {
                // Other campaign data still needs the slot key if the XML is locked.
                string save=Path.GetFullPath(path);
                if(OperatingSystem.IsWindows())save=save.ToUpperInvariant();
                Key=Hash(save);
                ProfileKey=Hash(save+"\0"+seed);
                Mod.Settings.Options=Read(Key,ProfileKey,seed!);
            }
            if(readFailed)OperatorControl.CampaignChanged();
            readFailed=false;
            return true;
        }
        catch(Exception error)
        {
            if(!readFailed)Mod.Log("Campaign settings read: "+error.Message);
            readFailed=true;
            retryAt=System.Environment.TickCount64+1000;
            return false;
        }
    }

    private static OperatorOptions Read(string slot,string profile,string seed)
    {
        // A failed exact read must never fall back to another profile, even
        // if the locked or malformed file later disappears.
        bool allowLegacy=!readFailed || readingLegacy;
        readingLegacy=false;
        try
        {
            using var exact=File.OpenRead(PathFor(profile));
            return Parse(exact);
        }
        catch(FileNotFoundException) when(allowLegacy){}
        catch(DirectoryNotFoundException) when(allowLegacy){}
        readingLegacy=true;
        try
        {
            using var legacy=File.OpenRead(PathFor(slot));
            if(VoyageJournal.ConfirmsLegacySettings(slot,seed,File.GetLastWriteTimeUtc(legacy.SafeFileHandle)))
                return Parse(legacy);
            if(skippedLegacy.Add(slot))
                Mod.Log("Legacy voyage settings left unchanged: campaign ownership could not be verified for "+slot);
            return Mod.DefaultVoyageOptions;
        }
        catch(FileNotFoundException) when(!readFailed){return Mod.DefaultVoyageOptions;}
        catch(DirectoryNotFoundException) when(!readFailed){return Mod.DefaultVoyageOptions;}
    }

    private static OperatorOptions Parse(Stream input)
    {
        var root=XDocument.Load(input).Root;
        if(root?.Name!="VoyageSettings" || root.Element("OperatorOptions")==null)
            throw new InvalidDataException("Invalid VoyageSettings profile");
        return OperatorOptions.Load(root);
    }

    internal static bool Save(string key,OperatorOptions options)
    {
        // Never retry here: the caller may already have computed options from
        // fallback values. Recovery belongs before the change is constructed.
        if(readFailed || key!=Key || ProfileKey==null || !options.IsValid || !PrototypeRuntime.IsAuthority ||
            GameMain.GameSession is not {GameMode:CampaignMode} current || !ReferenceEquals(current,session) ||
            current.DataPath.SavePath!=savePath || current.Map?.Seed!=campaignSeed)return false;
        try
        {
            string path=PathFor(ProfileKey);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var root=new XElement("VoyageSettings");
            options.WriteTo(root);
            new XDocument(root).Save(path+".tmp");
            File.Move(path+".tmp",path,true);
            return true;
        }
        catch(Exception error){Mod.Log("Campaign settings write: "+error.Message);return false;}
    }

    // RestoreDefaults has already committed the explicit removal of sidecars.
    internal static void DefaultsRestored()
    {
        if(Key!=null)readFailed=false;
        skippedLegacy.Clear();
        retryAt=0;
    }
    internal static void Reset()
    {
        session=null;savePath=campaignSeed=Key=ProfileKey=null;
        initialized=readFailed=readingLegacy=false;retryAt=0;
        skippedLegacy.Clear();
    }
}
