namespace EnhancedAutopilot.Prototype;

internal static class StoredModData
{
    internal static bool DeleteCampaignFiles(string directory,string extension,bool includePractice=false,Func<bool>? commit=null)
    {
        try
        {
            var folder=new DirectoryInfo(Path.Combine(Mod.DataDirectory,directory));
            // DirectoryInfo.Exists also returns false for access errors, which must not
            // permit a global reset to commit while the campaigns remain unchanged.
            try { _=File.GetAttributes(folder.FullName); }
            catch(DirectoryNotFoundException){return commit?.Invoke()??true;}
            catch(FileNotFoundException){return commit?.Invoke()??true;}
            if((folder.Attributes & FileAttributes.ReparsePoint)!=0)return false;

            return DeleteFiles(folder.EnumerateFiles().Where(file=>
            {
                string name=file.Name;
                if(name.EndsWith(".tmp",StringComparison.Ordinal))name=name[..^4];
                if(!name.EndsWith(extension,StringComparison.Ordinal))return false;
                string key=name[..^extension.Length];
                if(directory=="Journals" && key.EndsWith(".pending",StringComparison.Ordinal))key=key[..^8];
                else if(directory=="Journals" && key.EndsWith(".recovery",StringComparison.Ordinal))key=key[..^9];
                return includePractice && key=="Practice" || key.Length==24 && key.All(Uri.IsHexDigit);
            }).Select(file=>file.FullName),commit);
        }
        catch(Exception error){Mod.Log("Clear campaign data: "+error.Message);return false;}
    }

    internal static bool DeleteFiles(IEnumerable<string> paths,Func<bool>? commit=null)
    {
        // Same-volume renames keep each original available until all operations
        // (including the atomic replacement of global settings) have succeeded.
        var staged=new List<(string Original,string Backup)>();
        bool committed=false;
        try
        {
            foreach(string path in paths.Distinct().ToArray())
            {
                FileAttributes flags;
                try { flags=File.GetAttributes(path); }
                catch(FileNotFoundException){continue;}
                catch(DirectoryNotFoundException){continue;}
                if((flags & (FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.ReadOnly))!=0)
                    throw new IOException("Cannot reset "+path);
                string backup=path+".reset-"+Guid.NewGuid().ToString("N");
                File.Move(path,backup);
                staged.Add((path,backup));
            }
            committed=commit?.Invoke()??true;
            return committed;
        }
        catch(Exception error){Mod.Log("Clear stored data: "+error.Message);return false;}
        finally
        {
            for(int i=staged.Count-1;i>=0;i--)
            {
                var (original,backup)=staged[i];
                try
                {
                    if(committed)File.Delete(backup);
                    else File.Move(backup,original);
                }
                catch(Exception error)
                {
                    Mod.Log((committed?"Cleanup":"Rollback")+" failed; preserved "+backup+": "+error.Message);
                }
            }
        }
    }
}
