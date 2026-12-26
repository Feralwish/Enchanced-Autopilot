using Barotrauma;
using HarmonyLib;
using System.Collections.Immutable;
using System.Reflection;
using System.Xml.Linq;
using Directory=System.IO.Directory;
using Path=System.IO.Path;

namespace EnhancedAutopilot.Prototype;

// A client can translate its UI independently. No packages or text are sent over the wire.
internal static class AutopilotLocalization
{
    internal static void Initialize(Harmony harmony)
    {
        try
        {
            Reload(false);
            if(!NativeOrderText.Available)return;
            harmony.Patch(typeof(TextManager).GetMethod(nameof(TextManager.LanguageChanged),Type.EmptyTypes)!,
                postfix:new HarmonyMethod(typeof(AutopilotLocalization),nameof(LanguageChanged)));
        }
        catch(Exception ex){Mod.Log("Optional localization integration: "+ex.GetBaseException().Message);}
    }
    private static void LanguageChanged()
    {
        if(Mod.Active)NativeOrderText.Refresh();
    }
    private static TerminalCatalog Scan()=>TerminalCatalog.Scan(
        ContentPackageManager.EnabledPackages.All.Select(p=>(p.Name,p.Dir)));

    internal static void Reload(bool verbose=true)
    {
        var next=Scan();
        TerminalCatalog.Activate(next);
#if CLIENT
        TerminalText.Initialize();
#endif
        NativeOrderText.Refresh();
        if(verbose||next.ProblemCount>0)Describe(next,"ea_loc_reload",true);
    }
    internal static void Dispose()
    {
        TerminalCatalog.Activate(null);
        NativeOrderText.Dispose();
    }
    private static void Describe(TerminalCatalog catalog,string command,bool list)
    {
        string game=GameSettings.CurrentConfig.Language.Value.ToString();
        Mod.Log($"{command} game={game} | {catalog.Coverage(game)} | issues={catalog.ProblemCount}");
        if(!list)return;
        var available=TextManager.AvailableLanguages.Select(lang=>catalog.Language(lang.Value.ToString())).ToHashSet();
        foreach(string language in catalog.ExternalLanguages)
        {
            if(language!=catalog.Language(game))Mod.Log(command+" "+catalog.Coverage(language));
            if(!available.Contains(language))Mod.Log(command+" unknown game language: "+language);
        }
        foreach(string issue in catalog.Problems)Mod.Log(command+" "+issue);
        if(catalog.ProblemCount>catalog.Problems.Count)Mod.Log(command+" showing the first "+catalog.Problems.Count+" issues.");
    }
#if CLIENT
    internal static void Status()
    {
        Describe(TerminalCatalog.Default,"ea_loc_status",false);
        Mod.Log("ea_loc_status steering orders: "+(NativeOrderText.Available?"loaded":"game defaults"));
    }
    internal static void Check()=>Describe(Scan(),"ea_loc_check",true);
    internal static void Export()
    {
        string folder=Path.Combine(Mod.DataDirectory,"Translations");
        Directory.CreateDirectory(folder);
        string file=Path.Combine(folder,$"template-{Mod.Version}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}.xml");
        using(var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            TerminalCatalog.Template().Save(stream);
        Mod.Log("ea_loc_export "+Path.GetFullPath(file));
    }
#endif
}

// Only the five native steer tags need to cross into Barotrauma's localization system.
// Own one separate in-memory pack. Never mutate another mod's pack or intercept Get().
internal static class NativeOrderText
{
    private static TextPack? installed;
    private static TextFile? owner;
    internal static bool Available=>installed!=null;

    internal static void Refresh()
    {
        try
        {
            Remove();
            var package=ContentPackageManager.EnabledPackages.All.FirstOrDefault(p=>Mod.IsOwnPackage(p.Name));
            if(package==null)return;
            var language=GameSettings.CurrentConfig.Language;
            if(!TextManager.TextPacks.TryGetValue(language,out var packs)||packs.Count==0)return;
            // ContentFile requires a real package path for its checksum. The manifest is
            // metadata only. The pack starts cold and is populated before publication.
            owner??=new TextFile(package,ContentPath.FromRaw(package,"%ModDir%/filelist.xml"));
            string game=language.Value.ToString();
            var metadata=new XElement("infotexts",new XAttribute("language",game),
                new XAttribute("translatedname",packs[0].TranslatedName),new XAttribute("nowhitespace",packs[0].NoWhitespace));
            var pack=new TextPack(owner,metadata.FromPackage(package),language,false);
            var contents=TerminalCatalog.OrderKeys.ToImmutableDictionary(key=>key.ToIdentifier(),
                key=>ImmutableArray.Create(new TextPack.Text(TerminalCatalog.Default.Get(key,game),true,pack)));
            // The public loader always reopens XML on disk. Keep the one private binding
            // isolated and fail back to vanilla orders on an incompatible game update.
            var field=typeof(TextPack).GetField("texts",BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public);
            if(field?.FieldType!=contents.GetType())throw new NotSupportedException("TextPack layout changed.");
            field.SetValue(pack,contents);
            if(!TextManager.TextPacks.TryUpdate(language,packs.Add(pack),packs))
                throw new InvalidOperationException("Language changed while installing orders.");
            installed=pack;
            TextManager.IncrementLanguageVersion();
        }
        catch(Exception ex){Mod.Log("Steering order translation: "+ex.GetBaseException().Message);}
    }

    internal static void Dispose()
    {
        owner=null;
        Remove();
    }

    private static void Remove()
    {
        if(installed is not {} pack)return;
        var language=pack.Language;
        while(TextManager.TextPacks.TryGetValue(language,out var packs)&&packs.Contains(pack))
        {
            if(!TextManager.TextPacks.TryUpdate(language,packs.Remove(pack),packs))continue;
            TextManager.IncrementLanguageVersion();
            break;
        }
        installed=null;
    }
}
