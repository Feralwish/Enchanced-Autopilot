using System.Xml;
using System.Xml.Linq;
using System.Text.RegularExpressions;

namespace EnhancedAutopilot.Prototype;

internal sealed partial class TerminalCatalog
{

    private static XDocument ReadXml(Stream stream)
    {
        using var reader=XmlReader.Create(stream,new XmlReaderSettings
        { DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=2_000_000 });
        return XDocument.Load(reader);
    }
    private static XDocument Resource(string name)
    {
        using var stream=typeof(TerminalCatalog).Assembly.GetManifestResourceStream("EnhancedAutopilot.Localization."+name+".xml")
            ?? throw new FormatException("Missing embedded localization resource: "+name);
        return ReadXml(stream);
    }
    internal static XDocument EmbeddedDocument()
    {
        var metadata=Resource("catalog");
        var result=Compose(metadata,metadata.Root!.Elements("language").ToDictionary(
            e=>(string)e.Attribute("id")!,e=>Resource((string)e.Attribute("id")!),StringComparer.Ordinal));
        var orders=metadata.Root.Elements("language").ToDictionary(
            e=>(string)e.Attribute("id")!,e=>Resource("orders-"+(string)e.Attribute("id")!).Root!.Element("override")!);
        foreach(string key in OrderKeys)
            result.Root!.Add(new XElement("message",new XAttribute("id",key),
                orders.Select(pair=>new XElement(pair.Key,pair.Value.Elements(key).Single().Value))));
        return result;
    }
    // Keep the set of writable game tags fixed, even when adding a new language.
    internal static string[] OrderKeys => ["orderoptions.steer",
        "orderdialog.steer.navigateback","orderdialogself.steer.navigateback",
        "orderdialog.steer.navigatetodestination","orderdialogself.steer.navigatetodestination"];
    private static XDocument Compose(XDocument metadata,IReadOnlyDictionary<string,XDocument> files)
    {
        var result=new XDocument(metadata);
        var root=result.Root;
        if(root?.Name!="localization")throw new FormatException("Invalid localization catalog root.");
        var messages=root.Elements("message").ToDictionary(e=>(string?)e.Attribute("id") ?? "",StringComparer.Ordinal);
        foreach(var language in root.Elements("language"))
        {
            string id=(string?)language.Attribute("id") ?? "";
            if(!Regex.IsMatch(id,"^[a-z][a-z0-9-]*$"))throw new FormatException("Invalid language ID.");
            var translations=files[id].Root;
            if(translations?.Name!="translations" || (string?)translations.Attribute("language")!=id)
                throw new FormatException("Incorrect translation language: "+id);
            var values=translations.Elements("message").ToDictionary(e=>(string?)e.Attribute("id") ?? "",StringComparer.Ordinal);
            if(!messages.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(values.Keys))
                throw new FormatException(id+": missing or unknown translation keys.");
            foreach(var (key,message) in messages)
            {
                if(message.Elements(id).Any() || values[key].HasElements)
                    throw new FormatException(id+": expected plain translation text.");
                message.Add(new XElement(id,values[key].Value));
            }
        }
        return result;
    }

    private readonly Dictionary<string,Dictionary<string,string>> sources = new(StringComparer.Ordinal);
    internal int ProblemCount {get;private set;}
    internal List<string> Problems {get;} = new();
    internal IEnumerable<string> ExternalLanguages => sources.Keys;
    internal string Coverage(string gameLanguage)
    {
        string lang=Language(gameLanguage);
        sources.TryGetValue(lang,out var byKey);
        int count=byKey?.Count??0;
        string packs=byKey==null?"":" | "+string.Join(", ",byKey.Values.GroupBy(s=>s).Select(g=>$"{g.Key} ({g.Count()})"));
        string fallback=BuiltIn.Languages.Contains(lang)?lang:"en";
        string percent=(100.0*count/entries.Count).ToString("0.#",System.Globalization.CultureInfo.InvariantCulture);
        return $"{lang}: DLL {fallback} {entries.Count-count}/{entries.Count} | external {count}/{entries.Count} ({percent}%){packs}";
    }
    private void Problem(string text)
    {
        ProblemCount++;
        if(Problems.Count<25) Problems.Add(text);
    }

    internal static XDocument Template()
        =>new(new XElement("translations",new XAttribute("language","English"),new XAttribute("api","1"),
            new XComment("Use the game's English language name. Keep IDs, placeholders, [name] and the order of the three steering labels."),
            BuiltIn.Keys.Select(key=>new XElement("message",new XAttribute("id",key),BuiltIn.Get(key,"en")))));

    internal static TerminalCatalog Scan(IEnumerable<(string Name,string Directory)> packages)
    {
        // Construct a complete snapshot before publishing it. A removed file must not survive reload.
        TerminalCatalog? snapshot=null;
        TerminalCatalog Candidate()=>snapshot??=new TerminalCatalog(BuiltIn);
        int remaining=64;
        foreach(var package in packages)
        {
            try
            {
                string root=Path.Combine(package.Directory,"EnhancedAutomation");
                string path=Path.Combine(root,"Autopilot");
                if(!Directory.Exists(path))continue;
                if(IsLink(root)||IsLink(path)) {Candidate().Problem(package.Name+": linked folder skipped");continue;}
                foreach(string file in Directory.EnumerateFiles(path,"*.xml").Take(remaining+1).Order(StringComparer.Ordinal))
                {
                    var catalog=Candidate();
                    if(remaining--==0){catalog.Problem("More than 64 translation files, extra files skipped");return catalog;}
                    string source=package.Name+"/"+Path.GetFileName(file);
                    try
                    {
                        if(IsLink(file))throw new FormatException("linked file skipped");
                        using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                        if(stream.Length>512*1024)throw new FormatException("maximum file size is 512 KiB");
                        catalog.Apply(source,ReadXml(stream));
                    }
                    catch(Exception ex) when(Recoverable(ex))
                    {
                        catalog.Problem(source+": "+(ex is XmlException xml?$"invalid XML at {xml.LineNumber}:{xml.LinePosition}":
                            ex is FormatException?ex.Message:ex.GetType().Name));
                    }
                }
            }
            catch(Exception ex) when(Recoverable(ex)){Candidate().Problem(package.Name+": "+ex.GetType().Name);}
        }
        return snapshot??BuiltIn;
    }
    private static bool Recoverable(Exception ex)=>ex is IOException or UnauthorizedAccessException or XmlException
        or FormatException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException;
    private static bool IsLink(string path)=>(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0;

    private void Apply(string source,XDocument document)
    {
        var root=document.Root;
        if(root?.Name!="translations" || (string?)root.Attribute("api")!="1")
            throw new FormatException("expected translations api=\"1\"");
        string game=((string?)root.Attribute("language")??"").Trim();
        if(!Regex.IsMatch(game,@"\A[a-zA-Z][a-zA-Z0-9 ()_-]{0,62}\z"))
            throw new FormatException("expected a game language name");
        bool known=languageNames.TryGetValue(game,out var language);
        string id=language??game.ToLowerInvariant();
        if(root.Elements().Any(e=>e.Name!="message"))Problem(source+": expected message elements");
        var rows=root.Elements("message").Take(2049).ToArray();
        if(rows.Length is 0 or >2048)throw new FormatException("expected 1 to 2048 messages");
        foreach(var group in rows.GroupBy(row=>(string?)row.Attribute("id")??"",StringComparer.Ordinal))
        {
            string key=group.Key;
            string label=source+" "+(key.Length>80?"(invalid id)":key);
            if(!entries.TryGetValue(key,out var entry)){Problem(label+": unknown id");continue;}
            if(group.Skip(1).Any()){Problem(label+": duplicate id");continue;}
            var row=group.First();
            if(row.HasElements||!ValidTranslation(key,row.Value))
            {Problem(label+": invalid text, placeholders or order syntax");continue;}
            if(!known)
            {
                languageNames.Add(game,id);
                Languages=[..Languages,id];
                generalFonts.Add(id);
                known=true;
            }
            if(!sources.TryGetValue(id,out var byKey))sources[id]=byKey=new(StringComparer.Ordinal);
            if(!byKey.TryAdd(key,source)){Problem(label+": already supplied by "+byKey[key]);continue;}
            entry[id]=row.Value;
        }
    }

    private static bool ValidTranslation(string key,string text)
    {
        if(string.IsNullOrWhiteSpace(text)||text.Length>4096||!ValidCharacters(text))return false;
        // API 1 accepts only the positional tokens present in the English source.
        // Never allow format widths or arbitrary format specifiers supplied by a pack.
        static string Tokens(string value)=>string.Join(",",Regex.Matches(value,@"\{[0-9]+\}|\[name\]|[{}]")
            .Select(m=>m.Value).Order(StringComparer.Ordinal));
        if(Tokens(text)!=Tokens(BuiltIn.Get(key,"en")))return false;
        if(key=="orderoptions.steer")
        {
            var labels=text.Split(',','，');
            return labels.Length==3 && labels.All(s=>!string.IsNullOrWhiteSpace(s));
        }
        return true;
    }
}
