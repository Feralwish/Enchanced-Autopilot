using System.Runtime.CompilerServices;
using Barotrauma;
using EnhancedAutopilot.Prototype;

namespace EnhancedAutopilot.Api;

// The public surface crosses collectible plugin contexts. Expose BCL types only.
// Consumers discover this type by name and keep their own registration alive.
public static partial class V1
{
    private static readonly List<WeakReference<Lease>> listeners=new();
    // A disconnected consumer may keep the handle. Its method and target
    // belong to the BCL, so that handle cannot pin this plugin after unload.
    private static readonly ConditionalWeakTable<Action,Lease> live=new();
    private static int thread;
    private static WeakReference<Level>? observedLevel;
    private static bool inRound;
    public static bool Ready => thread!=0 && thread==Environment.CurrentManagedThreadId && Mod.Active;
    public static string Version => Mod.Version;
    public static bool Authority => Ready && PrototypeRuntime.IsAuthority;
    public static bool InRound => Ready && inRound && observedLevel!=null && observedLevel.TryGetTarget(out var level) && ReferenceEquals(level,Level.Loaded);

    public static Action? Connect(int major,string id,Action<string> onEvent)
    {
        if(!Ready || major!=1 || !ValidId(id) || onEvent==null || inCondition)return null;
        for(int i=listeners.Count-1;i>=0;i--)
        {
            if(!listeners[i].TryGetTarget(out var existing) || existing.Closed)
                listeners.RemoveAt(i);
            else if(string.Equals(id,existing.Id,StringComparison.OrdinalIgnoreCase))return null;
        }
        var lifetime=new CancellationTokenSource();
        Action disconnect=lifetime.Cancel;
        var lease=new Lease(id,onEvent,lifetime);
        live.Add(disconnect,lease);
        listeners.Add(new(lease));
        return disconnect;
    }

    // No context creation, no control, survey, network traffic or history writes.
    public static (ushort Helm,string Order,string Phase,bool Driving,bool DockReady,bool Waiting)? ReadVessel(ushort id)
    {
        if(!Authority || !InRound || !PrototypeRuntime.IsCurrentLevel ||
            Entity.FindEntityByID(id) is not Submarine {Removed:false} vessel ||
            !PrototypeRuntime.TryContext(vessel,out var c) || c.Owner is not {} post ||
            post.Item.Removed || !ReferenceEquals(post.ControlledSub,vessel))return null;
        double age=Timing.TotalTime-c.LastUpdate;
        bool current=age is >=0 and <=NavigationDirector.PlanPeriod &&
            post.Item.Condition>0 && post.HasPower;
#if CLIENT
        current &= !post.DisableControls;
#endif
        return (post.Item.ID,c.Director.Order.ToString(),c.Director.Phase.ToString(),
            current && c.Director.Drives && !c.Suspended,current && c.Docking.DockReady,c.IntentionalWait);
    }

    private sealed class Lease(string id,Action<string> callback,CancellationTokenSource lifetime)
    {
        internal readonly string Id=id;
        internal readonly Dictionary<string,Mode> Modes=new(StringComparer.OrdinalIgnoreCase);
        internal bool Closed=>lifetime.IsCancellationRequested;
        internal Action<string> Callback=>callback;
        internal void Disconnect()=>lifetime.Cancel();
    }

    internal static void Update()
    {
        thread=Environment.CurrentManagedThreadId;
        var level=GameMain.GameSession==null?null:Level.Loaded;
        if(level==null)
        {
            if(inRound)EndRound();
            observedLevel=null;
            return;
        }
        if(observedLevel!=null && observedLevel.TryGetTarget(out var old) && ReferenceEquals(level,old))return;
        if(inRound)EndRound();
        observedLevel=new(level);
        inRound=true;
        Notify("round-started");
    }

    internal static void EndRound()
    {
        bool wasRunning=inRound;
        inRound=false;
        requests.Clear();
        if(wasRunning)Notify("round-ended");
        // Keep only a weak identity during teardown. Level.Loaded may still
        // point at the old map on the first update after GameSession.EndRound.
    }

    internal static void Stop()
    {
        thread=0;
        observedLevel=null;
        inRound=false;
        requests.Clear();
        Notify("offline");
        listeners.Clear();
        live.Clear();
    }

    private static void Notify(string name)
    {
        if(listeners.Count==0)return;
        // Listeners can detach themselves or each other while processing a signal.
        foreach(var reference in listeners.ToArray())
        {
            if(!reference.TryGetTarget(out var lease) || lease.Closed)continue;
            try { lease.Callback(name); }
            catch(Exception e)
            {
                lease.Disconnect();
                try { Mod.Log($"Extension {lease.Id} disconnected on {name} ({e.GetType().Name})."); }
                catch { /* The game logger can already be disposed. */ }
            }
        }
        listeners.RemoveAll(x=>!x.TryGetTarget(out var lease) || lease.Closed);
    }
}
