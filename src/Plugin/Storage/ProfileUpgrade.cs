#if RELEASE_PACKAGE
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace EnhancedAutopilot;

// Called under the destination settings mutex. The directory itself is the
// commit marker: never merge an existing 3.x profile with older data, even
// after its owner has deliberately cleared all journals or calibrations.
internal static class ProfileUpgrade
{
    internal const string DirectoryName="EnhancedAutopilot3";
    private const string SourceName="EnhancedAutopilot";
    private const FileAttributes Special=FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.Device;

    // A busy mutex or interrupted reset on an existing profile is distinct
    // from a first import that never published the destination.
    internal static bool Published(string root)
    {
        try
        {
            return Attributes(Path.Combine(root,DirectoryName)) is {} flags &&
                (flags&Special)==FileAttributes.Directory;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return false;}
    }

    internal static void Ensure(string root,Action<string> warn)
    {
        string destination=Path.Combine(root,DirectoryName);
        if(Attributes(destination) is {} current)
        {
            if((current&Special)!=FileAttributes.Directory)
                throw new IOException("Invalid 3.x profile directory.");
            return;
        }

        string old=Path.Combine(root,SourceName);
        if(Attributes(old) is {} source && (source&Special)!=FileAttributes.Directory)
            throw new IOException("Invalid 2.x profile directory.");
        // A killed process may leave a partial staging folder. Start from the
        // untouched source again, never trust, publish or delete a prior stage.
        string staging=destination+".import-"+Guid.NewGuid().ToString("N");
        var created=new List<string>();
        Directory.CreateDirectory(staging);
        try
        {
            // These are also the fallback paths used by 2.x, independently
            // for settings and calibration. An unreadable current file is not
            // permission to fall back to a different, potentially stale file.
            CopyRoot("Settings.xml",".xml");
            CopyRoot("CalibrationProfiles.json",".xml.calibrations.json");
            foreach(string group in new[]{"VoyageSettings","Journals","Translations"})
            {
                string folder=Path.Combine(old,group);
                if(Attributes(folder) is not {} flags)continue;
                if((flags&Special)!=FileAttributes.Directory)
                {
                    warn("2.x profile: skipped non-directory or linked "+group);
                    continue;
                }
                foreach(string file in Directory.EnumerateFiles(folder))
                {
                    string name=Path.GetFileName(file);
                    if(Include(group,name))Copy(file,Path.Combine(group,name));
                }
            }
            // Same parent, one atomic rename, no replacement of a conflicting directory.
            Directory.Move(staging,destination);
        }
        catch
        {
            // Only temporary paths created by this invocation, in reverse order.
            // No recursive deletion, even if a different writer added files.
            try
            {
                foreach(string file in created)File.Delete(file);
                foreach(string? dir in created.Select(Path.GetDirectoryName).Distinct())
                    if(dir!=null && dir!=staging)Directory.Delete(dir);
                Directory.Delete(staging);
            }
            catch(Exception e){warn("3.x profile staging retained: "+e.Message);}
            throw;
        }

        void CopyRoot(string name,string fallback)
        {
            string path=Path.Combine(old,name);
            if(Attributes(path)==null)path=Path.Combine(root,SourceName+fallback);
            if(Attributes(path)!=null)Copy(path,name);
        }

        void Copy(string path,string relative)
        {
            if((File.GetAttributes(path)&Special)!=0)
            {
                warn("2.x profile: skipped non-file or linked "+relative);
                return;
            }
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            try { CheckDocument(input,relative); }
            catch(Exception e) when(e is XmlException or JsonException or InvalidDataException)
            {
                warn("2.x profile: invalid "+relative+" retained only in 2.x.");
                return;
            }
            input.Position=0;
            string target=Path.Combine(staging,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using(var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created.Add(target);
                input.CopyTo(output);
                output.Flush(true);
            }
            // CampaignSettings uses the original write time to confirm a legacy save slot.
            File.SetLastWriteTimeUtc(target,File.GetLastWriteTimeUtc(input.SafeFileHandle));
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try{return File.GetAttributes(path);}
        catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
    }

    private static bool Include(string group,string name)
    {
        if(group=="Translations")return name.EndsWith(".xml",StringComparison.OrdinalIgnoreCase);
        int split=name.IndexOf('.');
        if(split<0)return false;
        bool slot=split==24 && name[..split].All(Uri.IsHexDigit);
        if(group=="VoyageSettings")return slot && name[split..]==".xml";
        return (slot || name[..split]=="Practice") && name[split..] is ".json" or ".pending.json" or ".recovery.json";
    }

    private static void CheckDocument(Stream source,string relative)
    {
        if(relative.EndsWith(".xml",StringComparison.OrdinalIgnoreCase))
        {
            using var xml=XmlReader.Create(source,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit});
            var root=XDocument.Load(xml).Root;
            if(relative=="Settings.xml" && root?.Name!="EnhancedAutopilot" ||
               relative.StartsWith("VoyageSettings"+Path.DirectorySeparatorChar,StringComparison.Ordinal) &&
               (root?.Name!="VoyageSettings" || root.Element("OperatorOptions")==null))
                throw new InvalidDataException();
            return;
        }
        using var data=JsonDocument.Parse(source);
        var expected=relative=="CalibrationProfiles.json" ? JsonValueKind.Object : JsonValueKind.Array;
        if(data.RootElement.ValueKind!=expected)throw new InvalidDataException();
    }
}
#endif
