using Barotrauma;

namespace EnhancedAutopilot.Prototype;

// The navigation receiver owns authoritative movement and must start before
// any auxiliary service. Retry only failed registrations, never commands.
internal static class NetworkChannels
{
    private sealed class Channel(string name, Action register)
    {
        internal readonly string Name=name;
        internal readonly Action Register=register;
        internal bool Failed;
    }

    private static readonly Channel navigation=new("navigation",PrototypeNetwork.Initialize);
    private static readonly Channel[] auxiliary =
    [
        new("operator",OperatorNetwork.Initialize),
        new("settings",ModSettingsNetwork.Initialize),
        new("analysis",ControlAnalysisNetwork.Initialize),
        new("journal",VoyageJournalNetwork.Initialize)
    ];
    private static double lastAttempt;
    private static int retryDelay;

    internal static void Start()
    {
        Stop();
        if(RegisterPending(initial:true))retryDelay=1;
        lastAttempt=Timing.TotalTime;
    }

    private static bool RegisterPending(bool initial=false)
    {
        // Failure of the primary subscription must not unwind Mod.Initialize.
        // Other handlers cannot accept actions until navigation is registered.
        if(initial || navigation.Failed)
        {
            Register(navigation);
            if(navigation.Failed)return true;
            initial=true;
        }
        bool pending=false;
        foreach(var channel in auxiliary)
        {
            if(!initial && !channel.Failed)continue;
            Register(channel);
            pending|=channel.Failed;
        }
        return pending;
    }

    private static void Register(Channel channel)
    {
        bool recovery=channel.Failed;
        try { channel.Register(); }
        catch(Exception error)
        {
            channel.Failed=true;
            if(!recovery)PrototypeDiagnostics.Error("network-register-"+channel.Name,error);
            return;
        }
        channel.Failed=false;
        if(recovery)Mod.Log("Network channel restored: "+channel.Name);
    }

    // One deadline across helms. All pending channels failed on the same
    // attempt; successful registrations never run again on a timer.
    internal static void Retry()
    {
        if(retryDelay==0)return;
        double now=Timing.TotalTime;
        if(!double.IsFinite(now))return;
        if(now<lastAttempt)lastAttempt=now;
        if(now-lastAttempt<retryDelay)return;
        lastAttempt=now;
        retryDelay=RegisterPending()?Math.Min(retryDelay*2,30):0;
    }

    internal static string Describe()=>navigation.Failed ? $" unavailable=navigation retry={retryDelay}s" : retryDelay>0
        ?" unavailable="+string.Join(",",auxiliary.Where(c=>c.Failed).Select(c=>c.Name)):"";

    internal static void Stop()
    {
        retryDelay=0;
        navigation.Failed=false;
        foreach(var channel in auxiliary)channel.Failed=false;
    }
}
