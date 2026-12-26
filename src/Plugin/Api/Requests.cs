using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Api;

// A caller must present the exact Action returned by Connect. Never retain the
// action, its target or a plugin callback in a vessel's runtime state.
public static partial class V1
{
    private sealed record Mode(string Name,string Behavior,Func<ushort,bool>? Condition);

    private sealed class Job(Lease lease,Mode mode,Steering owner,XVector destination)
    {
        internal readonly WeakReference<Lease> Client=new(lease);
        internal readonly string Name=mode.Name,Behavior=mode.Behavior;
        internal readonly Steering Owner=owner;
        internal readonly XVector Destination=destination;
        internal int Priority;
        internal double Deadline,CheckAt;
        internal bool Applied;
    }

    private sealed class Block(Lease lease,string feature,double deadline)
    {
        internal readonly WeakReference<Lease> Client=new(lease);
        internal readonly string Feature=feature;
        internal double Deadline=deadline;
    }

    private sealed class Slot
    {
        internal Job? Current;
        internal readonly List<Block> Blocks=new();
        internal bool OwnsLeg;
    }

    private static readonly ConditionalWeakTable<Context,Slot> requests=new();
    private static bool inCondition;

    private static bool ValidId(string id)
    {
        if(string.IsNullOrEmpty(id) || id.Length>80)return false;
        foreach(char c in id)
            if(!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))return false;
        return true;
    }
    private static bool ValidDuration(float seconds)=>seconds is >=.2f and <=30f;
    private static string? CheckClient(Action connection,out Lease client)
    {
        client=null!;
        if(!Ready)return "not-ready";
        if(inCondition)return "in-condition";
        if(!Authority)return "not-authority";
        if(connection==null || !live.TryGetValue(connection,out client!) || client.Closed)return "disconnected";
        return null;
    }
    private static bool Find(ushort vesselId,out Context c)
    {
        c=null!;
        return Authority && InRound && PrototypeRuntime.IsCurrentLevel &&
            Entity.FindEntityByID(vesselId) is Submarine {Removed:false} vessel &&
            PrototypeRuntime.TryContext(vessel,out c) && c.Owner is {Item.Removed:false} post &&
            ReferenceEquals(post.ControlledSub,vessel);
    }

    public static string RegisterMode(Action connection,string name,string behavior,Func<ushort,bool>? condition)
    {
        if(CheckClient(connection,out var client) is {} error)return error;
        if(!ValidId(name) || behavior is not ("hold" or "waypoint"))return "invalid-mode";
        if(client.Modes.Count>=32)return "mode-limit";
        return client.Modes.TryAdd(name,new(name,behavior,condition))?"accepted":"duplicate-mode";
    }

    public static string UnregisterMode(Action connection,string name)
    {
        if(CheckClient(connection,out var client) is {} error)return error;
        if(!ValidId(name) || !client.Modes.Remove(name))return "unknown-mode";
        // Registering the same name again must not resurrect the old request.
        foreach(var pair in requests)
            if(pair.Value.Current is {} job && job.Client.TryGetTarget(out var author) && author==client &&
                string.Equals(job.Name,name,StringComparison.OrdinalIgnoreCase))pair.Value.Current=null;
        return "accepted";
    }

    private static string? Condition(Lease client,Mode mode,ushort vesselId)
    {
        if(mode.Condition==null)return null;
        inCondition=true;
        try
        {
            bool valid=mode.Condition(vesselId);
            return client.Closed?"disconnected":valid?null:"condition-false";
        }
        catch(Exception)
        {
            client.Disconnect();
            return "condition-error";
        }
        finally { inCondition=false; }
    }

    private static string? Unavailable(Context c,Steering helm)
    {
        if(c.EmergencyStopped || c.Descent.Warning || c.Descent.Confirmed || c.UncontrolledDescent)return "emergency";
        if(c.Suspended || c.Owner!=helm || !PrototypeRuntime.Selected(helm))return "operator-control";
#if CLIENT
        if(helm.DisableControls)return "operator-control";
#endif
        if(!helm.HasPower || helm.Item.Condition<=0 || c.PowerHold || c.CheckingPower ||
            c.Output.CalibrationPaused || c.ControlProblem.Length>0)return "control-unavailable";
        if(c.MissionMode!=false || c.Return!=null || !helm.LevelEndSelected || helm.LevelStartSelected ||
            c.Director.Phase!=NavigationPhase.Transit || c.SonarProblem!=SonarNavigationProblem.None)return "not-transiting";
        if(c.Docking.DockingInProgress || c.Docking.DockReady)return "docking";
        if(c.Combat.Diverted)return "defending";
        return null;
    }

    private static bool Live(Job job,double now,out Lease client)
        =>job.Client.TryGetTarget(out client!) && !client.Closed && now<job.Deadline;

    public static string Request(Action connection,ushort vesselId,string name,int priority,float seconds,float x,float y)
    {
        if(CheckClient(connection,out var client) is {} error)return error;
        if(!ValidId(name) || !client.Modes.TryGetValue(name,out var mode))return "unknown-mode";
        if(priority is <0 or >100 || !ValidDuration(seconds) || !float.IsFinite(x) || !float.IsFinite(y))return "invalid-request";
        if(!Find(vesselId,out var c))return "no-vessel";
        var helm=c.Owner!;
        var now=Timing.TotalTime;
        if(NavigationDirector.ObservationInterrupted(now,c.LastUpdate))return "stale";
        if(Unavailable(c,helm) is {} reason)return reason;
        var level=Level.Loaded!;
        if(mode.Behavior=="waypoint" && (x<0 || x>level.Size.X || y<level.BottomPos || y>level.Size.Y))return "outside-level";
        if(!Available(c,mode.Behavior))return "disabled";
        var slot=requests.GetValue(c,static _=>new Slot());
        if(c.Route.HoldAnchor!=null && !slot.OwnsLeg)return "arrived";
        var previous=slot.Current;
        bool sameMode=false;
        if(previous!=null && Live(previous,now,out var author))
        {
            if(author!=client && previous.Priority>=priority)return "lower-priority";
            sameMode=author==client && previous.Name==mode.Name;
        }
        if(Condition(client,mode,vesselId) is {} condition)
        {
            if(sameMode)slot.Current=null;
            return condition;
        }
        // Refreshing a hold does not move its anchor. An unchanged waypoint
        // keeps the entire planning job, progress and current phase.
        bool renewal=sameMode && (mode.Behavior=="hold" || previous!.Destination==new XVector(x,y));
        var job=renewal?previous!:new Job(client,mode,helm,
            mode.Behavior=="hold"?helm.ControlledSub!.WorldPosition:new XVector(x,y));
        job.Priority=priority;
        job.Deadline=now+seconds;
        job.CheckAt=now+NavigationDirector.PlanPeriod;
        slot.Current=job;
        return "accepted";
    }

    public static string Cancel(Action connection,ushort vesselId)
    {
        if(CheckClient(connection,out var client) is {} error)return error;
        if(!Find(vesselId,out var c))return "no-vessel";
        if(!requests.TryGetValue(c,out var slot) || slot.Current is not {} job ||
            !Live(job,Timing.TotalTime,out var author))return "no-request";
        if(client!=author)return "not-owner";
        slot.Current=null;
        return "accepted";
    }

    public static (string Plugin,string Mode,string Behavior,int Priority,float Remaining,bool Applied)? ReadTask(ushort vesselId)
    {
        if(!Find(vesselId,out var c) || NavigationDirector.ObservationInterrupted(Timing.TotalTime,c.LastUpdate) ||
            !requests.TryGetValue(c,out var slot) || slot.Current is not {} job ||
            !Live(job,Timing.TotalTime,out var author) || Unavailable(c,job.Owner)!=null || !Available(c,job.Behavior))return null;
        return (author.Id,job.Name,job.Behavior,job.Priority,(float)(job.Deadline-Timing.TotalTime),job.Applied);
    }

    // Blocks compose as vetoes. A grant withdraws only the caller's own veto,
    // never changes operator settings or authorizes an action on its own.
    public static string SetAvailable(Action connection,ushort vesselId,string feature,bool available,float seconds)
    {
        if(CheckClient(connection,out var client) is {} error)return error;
        if(feature is not ("hold" or "waypoint" or "auto-docking"))return "unknown-feature";
        if(!available && !ValidDuration(seconds))return "invalid-request";
        if(!Find(vesselId,out var c))return "no-vessel";
        var slot=requests.GetValue(c,static _=>new Slot());
        Available(c,feature);
        var blocks=slot.Blocks;
        for(int i=blocks.Count-1;i>=0;i--)
        {
            var veto=blocks[i];
            if(veto.Feature!=feature || !veto.Client.TryGetTarget(out var author) || author!=client)continue;
            if(available)blocks.RemoveAt(i);
            else veto.Deadline=Timing.TotalTime+seconds;
            return "accepted";
        }
        if(!available)
        {
            if(blocks.Count>=96)return "feature-limit";
            blocks.Add(new(client,feature,Timing.TotalTime+seconds));
            if(feature=="auto-docking")c.Docking.InterruptAutomaticDocking();
            if(slot.Current?.Behavior==feature)slot.Current=null;
        }
        return "accepted";
    }

    internal static bool Available(Context c,string feature)
    {
        if(!requests.TryGetValue(c,out var slot))return true;
        bool allowed=true;
        var blocks=slot.Blocks;
        for(int i=blocks.Count-1;i>=0;i--)
        {
            var veto=blocks[i];
            if(veto.Deadline<=Timing.TotalTime || !veto.Client.TryGetTarget(out var owner) || owner.Closed)
                blocks.RemoveAt(i);
            else if(veto.Feature==feature)allowed=false;
        }
        return allowed;
    }

    public static (string Profile,string Sonar,string Maneuver,string Planner,bool ClearanceAllowed,
        bool DockingInProgress,bool AutoDockingEnabled)? ReadSystems(ushort vesselId)
    {
        if(!Find(vesselId,out var c) || NavigationDirector.ObservationInterrupted(Timing.TotalTime,c.LastUpdate) ||
            c.Suspended || c.Owner is not {HasPower:true} helm || !PrototypeRuntime.Selected(helm))return null;
        var settings=Mod.Settings.Options;
        return (settings.Profile.ToString(),c.SonarProblem.ToString(),c.Combat.Mode.ToString(),c.LastPlannerMode?.ToString()??"",
            IceClearanceController.HasApprovedIce(c),c.Docking.DockingInProgress,
            DockingController.EffectiveMode(c)!=DockingMode.Manual);
    }
}
