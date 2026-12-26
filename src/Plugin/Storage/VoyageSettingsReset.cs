using System.Xml.Linq;

namespace EnhancedAutopilot;

// The caller holds the Settings.xml mutex from recovery through commit.
// Only an atomic replacement of Settings.xml publishes the new reset ID.
internal static class VoyageSettingsReset
{
    private const string Marker="VoyageResetId", Suffix=".voyage-reset-";

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
    }

    private static string[] Entries(string dataDirectory,string pattern)
    {
        string folder=Path.Combine(dataDirectory,"VoyageSettings");
        foreach(string path in new[]{dataDirectory,folder})
        {
            if(Attributes(path) is not {} flags)return [];
            if((flags & (FileAttributes.Directory|FileAttributes.ReparsePoint))!=FileAttributes.Directory)
                throw new IOException("Unsafe voyage directory: "+path);
        }
        return Directory.GetFileSystemEntries(folder,pattern);
    }

    private static bool IsProfile(string path)
    {
        string name=Path.GetFileName(path);
        return name.Length>24 && name[24..] is ".xml" or ".xml.tmp" && name[..24].All(Uri.IsHexDigit);
    }

    private static void CheckFile(string path,bool writing=true)
    {
        var forbidden=FileAttributes.Directory|FileAttributes.ReparsePoint;
        if(writing)forbidden|=FileAttributes.ReadOnly;
        if(Attributes(path) is {} flags && (flags & forbidden)!=0)
            throw new IOException("Cannot reset "+path);
    }

    internal static void Recover(string dataDirectory,string configPath)
    {
        var backups=new List<(string Original,string Backup)>();
        string? id=null;
        foreach(string path in Entries(dataDirectory,"*"+Suffix+"*"))
        {
            int split=path.LastIndexOf(Suffix,StringComparison.Ordinal);
            if(split<0 || !IsProfile(path[..split]))continue;
            string value=path[(split+Suffix.Length)..];
            if(value.Length!=32 || !Guid.TryParseExact(value,"N",out _))continue;
            if(id!=null && id!=value)throw new IOException("Conflicting voyage resets in "+dataDirectory);
            id=value;
            CheckFile(path);
            backups.Add((path[..split],path));
        }
        if(backups.Count==0)return;
        CheckFile(configPath,writing:false);
        bool committed=false;
        if(Attributes(configPath)!=null)
        {
            using var input=File.OpenRead(configPath);
            committed=(string?)XDocument.Load(input).Root?.Element(Marker)==id;
        }
        if(!committed)
            foreach(var pair in backups)
                if(Attributes(pair.Original)!=null)throw new IOException("Cannot overwrite "+pair.Original);
        foreach(var pair in backups)
            if(committed)File.Delete(pair.Backup);
            else File.Move(pair.Backup,pair.Original);
    }

    internal static void Commit(string dataDirectory,string configPath,XDocument document,Action<string> warn)
    {
        var profiles=Entries(dataDirectory,"*").Where(IsProfile).ToArray();
        string id=Guid.NewGuid().ToString("N"), temporary=configPath+".tmp";
        CheckFile(configPath);
        CheckFile(temporary);
        foreach(string file in profiles)CheckFile(file);
        document.Root!.SetElementValue(Marker,id);
        document.Save(temporary);
        int staged=0;
        try
        {
            for(;staged<profiles.Length;staged++)File.Move(profiles[staged],profiles[staged]+Suffix+id);
            File.Move(temporary,configPath,true);
        }
        catch
        {
            // A lock on Settings.xml may prevent even reading the old ID.
            while(staged>0)
            {
                string file=profiles[--staged];
                try { File.Move(file+Suffix+id,file); }
                catch(Exception error){warn("Voyage reset rollback pending: "+error.Message);}
            }
            throw;
        }
        foreach(string file in profiles)
        {
            try { File.Delete(file+Suffix+id); }
            catch(Exception error){warn("Voyage reset cleanup pending: "+error.Message);}
        }
    }
}
