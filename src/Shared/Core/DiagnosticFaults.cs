namespace EnhancedAutopilot.Prototype;

// Process-local fallback events. Keep no exception objects, messages, file paths or player identifiers.
internal sealed class DiagnosticFaults
{
    internal readonly record struct Entry(DateTime Last,string Source,string Kind,int Count,string FirstSite);
    private static string Site(Exception error)
    {
        try
        {
            var sites=new List<string>(3);
            foreach(var frame in new System.Diagnostics.StackTrace(error,false).GetFrames())
            {
                var method=frame.GetMethod();
                if(method?.DeclaringType is not {} type || type.Assembly!=typeof(DiagnosticFaults).Assembly)continue;
                sites.Add($"{type.Name}.{method.Name}@{frame.GetILOffset()}");
                if(sites.Count==3)break;
            }
            if(sites.Count!=0)return string.Join(">",sites);
        }
        catch(Exception){ /* A missing symbol must not mask the original failure. */ }
        return "unknown";
    }
    private readonly Queue<Entry> previous=new();
    private Entry? latest;
    internal void Record(DateTime now,string source,Exception error)
    {
        string kind=error.GetType().Name;
        lock(previous)
        {
            if(latest is {} last)
            {
                if(last.Source==source && last.Kind==kind)
                {
                    latest=last with {Last=now,Count=last.Count==int.MaxValue?last.Count:last.Count+1};
                    return;
                }
                if(previous.Count>=9)previous.Dequeue();
                previous.Enqueue(last);
            }
            latest=new(now,source,kind,1,Site(error));
        }
    }

    internal Entry[] Snapshot()
    {
        lock(previous)return latest is {} current?[..previous,current]:[];
    }
}
