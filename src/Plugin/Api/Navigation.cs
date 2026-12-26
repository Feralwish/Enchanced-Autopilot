using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using XVector = Microsoft.Xna.Framework.Vector2;
using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;

namespace EnhancedAutopilot.Api;

public static partial class V1
{
    // Called on the authority before the cached-command gate. No plugin code
    // runs in the motion planner. Expiry and disposal invalidate even a frame
    // which would otherwise repeat the previous command.
    internal static void Refresh(Context c,Steering helm,Submarine vessel,NavigationOrder order)
    {
        if(!requests.TryGetValue(c,out var slot))return;
        if(slot.Current is {} job)
        {
            double now=Timing.TotalTime;
            if(order!=NavigationOrder.Passage || !Authority || !InRound ||
                job.Owner!=helm || Unavailable(c,helm)!=null || !Available(c,job.Behavior) ||
                !Live(job,now,out var author) || !author.Modes.TryGetValue(job.Name,out var mode))
                slot.Current=null;
            else if(now>=job.CheckAt)
            {
                job.CheckAt=now+NavigationDirector.PlanPeriod;
                if(Condition(author,mode,vessel.ID)!=null)slot.Current=null;
            }
        }
        if(slot.Current is {Applied:false} pending)
        {
            PrototypeRuntime.RetireExtensionLeg(c);
            pending.Applied=true;
            slot.OwnsLeg=true;
        }
        else if(slot.Current==null && slot.OwnsLeg)
        {
            PrototypeRuntime.RetireExtensionLeg(c);
            slot.OwnsLeg=false;
        }
        if(slot.Current==null && slot.Blocks.Count==0)requests.Remove(c);
    }

    // A real operator selection, transfer or power interruption revokes the
    // task, never another plugin's independent feature veto on the same hull.
    internal static void Release(Context c)
    {
        if(!requests.TryGetValue(c,out var slot))return;
        slot.Current=null;
        if(slot.OwnsLeg)PrototypeRuntime.RetireExtensionLeg(c);
        slot.OwnsLeg=false;
        if(slot.Blocks.Count==0)requests.Remove(c);
    }

    internal static (string Plugin,string Name,string Behavior,XVector Destination)? TaskFor(Context c)=>
        requests.TryGetValue(c,out var slot) && slot.Current is {Applied:true} job &&
        Live(job,Timing.TotalTime,out var author) && Unavailable(c,job.Owner)==null
            ?(author.Id,job.Name,job.Behavior,job.Destination):null;
}
