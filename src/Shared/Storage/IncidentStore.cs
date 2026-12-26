#if CLIENT
using System.Text;
using System.Text.Json;

namespace EnhancedAutopilot.Prototype;

// Local, single-slot cache. Descriptions and network credentials never enter it.
internal sealed record SavedIncident(DateTime Utc,ushort Helm,string Text);

internal sealed class IncidentStore(string directory)
{
    private readonly object gate=new();
    private readonly string path=Path.Combine(directory,"LastIncident.json");
    private SavedIncident? latest,pending;
    private Task? writer;
    private bool failed;
    internal bool Failed {get{lock(gate)return failed;}}

    private static bool Valid(SavedIncident s)=>s.Utc.Kind==DateTimeKind.Utc && s.Helm!=0 &&
        s.Text is {Length:>0 and <=45500} && Encoding.UTF8.GetByteCount(s.Text)<=45500 &&
        s.Text.StartsWith($"Enhanced Autopilot diagnostics v1 UTC={s.Utc:O}"+Environment.NewLine+
            "ea_status EA=",StringComparison.Ordinal) && s.Text.Contains("\nea_saved cause=") &&
        s.Text.Contains("\nea_sync ") && s.Text.Contains("\nea_errors ") && s.Text.Contains("\nea_mods ") &&
        !s.Text.Contains("\nPlayer description:") && !s.Text.Contains('\0');

    internal SavedIncident? Read()
    {
        lock(gate)if(latest!=null)return latest;
        try
        {
            var file=new FileInfo(path);
            if(!file.Exists || file.Length is <=0 or >320000 ||
                (file.Attributes & FileAttributes.ReparsePoint)!=0 ||
                (file.Directory!.Attributes & FileAttributes.ReparsePoint)!=0)return null;
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if(stream.Length>320000)return null;
            var value=JsonSerializer.Deserialize(stream,NativeStorageJson.Default.SavedIncident);
            if(value==null || !Valid(value))return null;
            lock(gate)return latest??value;
        }
        catch(Exception){return null;}
    }

    internal void Remember(SavedIncident entry)
    {
        if(!Valid(entry))return;
        lock(gate)
        {
            latest=pending=entry;
            writer??=Task.Run(Write);
        }
    }

    // At most one immutable pending entry. Never read a live game object on the worker.
    private void Write()
    {
        while(true)
        {
            SavedIncident value;
            lock(gate)
            {
                if(pending==null){writer=null;return;}
                value=pending;
                pending=null;
            }
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            bool created=false;
            try
            {
                if((Directory.CreateDirectory(directory).Attributes & FileAttributes.ReparsePoint)!=0)
                    throw new IOException();
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    created=true;
                    JsonSerializer.Serialize(output,value,NativeStorageJson.Default.SavedIncident);
                    output.Flush(true);
                }
                File.Move(temp,path,true);
                lock(gate)failed=false;
            }
            catch(Exception)
            {
                lock(gate)failed=true;
                if(created)try{File.Delete(temp);}catch(Exception){ }
            }
        }
    }

    internal bool Flush(int milliseconds)
    {
        Task? task;
        lock(gate)task=writer;
        return (task==null || task.Wait(milliseconds)) && !Failed;
    }
}
#endif
