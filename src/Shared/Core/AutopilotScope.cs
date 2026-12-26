using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// Ownership is a native main-vessel/linked-vessel relationship, never just docking or team.
internal static class AutopilotScope
{
    private static readonly Dictionary<Submarine,Submarine> owned = new();
    private static object? session, level;
    private static Submarine? first, second;
    private static double refreshed = double.NegativeInfinity;
    private static int loadedCount, entityCount;

    private static bool PlayerVessel(Submarine? vessel) =>
        vessel is { Removed: false } && vessel.Info.Type == SubmarineType.Player;

    internal static bool Allows(Steering terminal) => !terminal.Item.Removed &&
        (terminal.ControlledSub == null ? Allows(terminal.Item.Submarine) :
            SameFleet(terminal.Item.Submarine,terminal.ControlledSub));

    // A remote terminal can be installed on the carrier itself. Resolve the
    // controlled hull first, then its root in the native linked-vessel graph.
    internal static Submarine? Carrier(Steering helm)
    {
        if(helm.Item.Removed || helm.ControlledSub is not {} child || Owner(child) is not {} root ||
            ReferenceEquals(child,root) || !PlayerVessel(root) || Owner(helm.Item.Submarine)!=root)return null;
        return root;
    }

    internal static bool Allows(Submarine? vessel) => Owner(vessel)!=null;

    internal static bool Recheck(Steering terminal)
    {
        // An unlink and a replacement link can leave the entity count unchanged.
        // Re-read the owner graph on a click, never on every HUD frame.
        refreshed=double.NegativeInfinity;
        return Allows(terminal);
    }

    internal static bool SameFleet(Submarine? a,Submarine? b) =>
        Owner(a) is {} owner && (ReferenceEquals(a,b) || ReferenceEquals(owner,Owner(b)));

    // A mission can represent towable cargo as an independent shuttle. This
    // exception only covers a physical coupling, never ownership or helm access.
    internal static bool CanCouple(Submarine vessel,Submarine target)
    {
        if(SameFleet(vessel,target))return true;
        if(!Allows(vessel) || !PlayerVessel(target) || Allows(target) ||
            !target.Info.HasTag(SubmarineTag.Shuttle) ||
            target.PhysicsBody?.BodyType!=FarseerPhysics.BodyType.Dynamic ||
            target.TeamID!=CharacterTeamType.None && target.TeamID!=vessel.TeamID)return false;
        bool port=false;
        foreach(var item in Item.ItemList)
        {
            if(item.Removed || item.Submarine!=target || item.ParentInventory!=null)continue;
            if(item.GetComponent<Steering>()!=null || item.GetComponent<Engine>()!=null)return false;
            if(item.GetComponent<DockingPort>()!=null)port=true;
        }
        return port;
    }

    private static Submarine? Owner(Submarine? vessel)
    {
        if (!PlayerVessel(vessel) || GameMain.GameSession == null) return null;
        var roots = Submarine.MainSubs;
        var a = roots.Length > 0 ? roots[0] : null;
        var b = roots.Length > 1 ? roots[1] : null;
        if (ReferenceEquals(vessel, a) || ReferenceEquals(vessel, b)) return vessel;
        if (!ReferenceEquals(session, GameMain.GameSession) || !ReferenceEquals(level, Level.Loaded) ||
            !ReferenceEquals(first, a) || !ReferenceEquals(second, b) ||
            loadedCount != Submarine.Loaded.Count || entityCount != MapEntity.MapEntityList.Count || Timing.TotalTime < refreshed || Timing.TotalTime - refreshed >= .5)
        {
            session = GameMain.GameSession; level = Level.Loaded; first = a; second = b;
            refreshed = Timing.TotalTime; loadedCount = Submarine.Loaded.Count; entityCount = MapEntity.MapEntityList.Count;
            owned.Clear();
            if (PlayerVessel(a)) owned[a!]=a!;
            if (PlayerVessel(b)) owned[b!]=b!;
            var links = MapEntity.MapEntityList.OfType<LinkedSubmarine>().ToArray();
            bool changed;
            do
            {
                changed = false;
                foreach (var link in links)
                    if (!link.Removed && link.Submarine != null && owned.TryGetValue(link.Submarine,out var owner) && PlayerVessel(link.Sub))
                        changed |= owned.TryAdd(link.Sub,owner);
            } while (changed);
        }
        return owned.GetValueOrDefault(vessel!);
    }
}
