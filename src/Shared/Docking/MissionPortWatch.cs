using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// A rejected corridor is reconsidered only on a real change in port availability.
internal sealed class MissionPortWatch(Submarine site)
{
    internal Submarine Site { get; }=site;
    private readonly HashSet<(DockingPort Own,DockingPort Target)> unavailable=new();

    // Consume a restored pair as soon as its live controls pass, even if its
    // corridor then fails. Only another real loss can make it reopen a survey.
    internal void Surveyed(DockingAlignment pair)=>unavailable.Remove((pair.Own,pair.Target));

    // A native lock, loss of a powered helm's docking function or a site
    // temporarily in motion must block both starting and resuming an approach.
    internal static string? Restriction(Steering helm,bool siteReady)
    {
        if(!siteReady)return "site unavailable";
        if(!helm.UseAutoDocking && !TacticalBridge.IsTactical(helm))return "helm unavailable";
        return GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)==true ? "undocking forbidden" : null;
    }

    internal static MissionPortWatch? Capture(Steering helm,Submarine host,bool siteReady,MissionPortWatch? previous=null)
    {
        var vessel=helm.ControlledSub;
        if(vessel==null || vessel==host || host.Removed)return null;
        // A disabled relay removes the sending port from Sources. Use physical
        // peers only to identify potential openings, never to permit coupling.
        // Scan the level once per survey, retaining just the unavailable pairs.
        List<DockingPort>? ownPorts=null, targets=null;
        foreach(var port in DockingPort.List)
        {
            if(port.Item.Removed)continue;
            if(port.Item.Submarine==vessel)(ownPorts??=new()).Add(port);
            else if(port.Item.Submarine==host)(targets??=new()).Add(port);
        }
        if(ownPorts==null || targets==null)return null;
        bool available=Restriction(helm,siteReady)==null;
        // Merge outages within the same survey. A may have recovered while
        // B was aligning, so the latest snapshot alone can miss both changes.
        var watch=previous?.Site==host?previous:null;
        foreach(var own in ownPorts)
        {
            int dir=own.GetDir();
            if(dir==0)continue;
            foreach(var target in targets)
            {
                if(own.IsHorizontal!=target.IsHorizontal || dir!=-target.GetDir())continue;
                if(available && DockingAccess.Controlled(helm,own,target) && UniqueCommand(helm,own))continue;
                (watch??=new(host)).unavailable.Add((own,target));
            }
        }
        return watch?.unavailable.Count>0?watch:null;
    }

    internal bool PortOpened(Steering helm,bool siteReady)
    {
        if(Site.Removed || Restriction(helm,siteReady)!=null)return false;
        foreach(var (own,target) in unavailable)
            if(target.Item.Submarine==Site && DockingAccess.Controlled(helm,own,target) && UniqueCommand(helm,own))return true;
        return false;
    }

    // A direct pin supports an addressed departure even if the native
    // broadcast would also toggle an occupied hatch.
    internal static bool UniqueCommand(Steering helm,DockingPort own)
    {
        if(TacticalBridge.IsTactical(helm))return true;
        foreach(var source in DockingAccess.Sources(helm))
        {
            if(source==own || source.Item.Removed || source.Item.Condition<=0)continue;
            if(source.Item.Submarine!=helm.ControlledSub)return false;
            if(source.Docked || source.FindAdjacentPort()!=null)return DockingAccess.DirectToggle(helm,own);
        }
        return true;
    }
}
