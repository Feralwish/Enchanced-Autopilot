namespace EnhancedAutopilot.Prototype;

// Each context owns one book. A route may keep several accepted obstructions
// across replans; the other producers renew a specific observation every sweep.
[Flags]
internal enum IceClaim : byte { None=0, Route=1, Mission=2, Docking=4, Maneuver=8, Berth=16 }

internal sealed class ClearanceRequests<T> where T:class
{
    private readonly Dictionary<T,IceClaim> claims=new(ReferenceEqualityComparer.Instance);
    internal Dictionary<T,IceClaim>.KeyCollection Targets=>claims.Keys;
    internal IceClaim Claims(T wall)=>claims.GetValueOrDefault(wall);

    internal void Request(T wall,IceClaim source)
    {
        if(source!=IceClaim.None)claims[wall]=Claims(wall)|source;
    }

    internal void Release(T wall,IceClaim source)
    {
        IceClaim remaining=Claims(wall)&~source;
        if(remaining==IceClaim.None)claims.Remove(wall);
        else claims[wall]=remaining;
    }

    internal void Cancel(IceClaim source)
    {
        // Updating an existing value and removing entries are safe during
        // enumeration of a .NET 8 Dictionary. No per-frame temporary lists.
        foreach(var entry in claims)
            if((entry.Value&source)!=0)Release(entry.Key,source);
    }

    internal void Clear()=>claims.Clear();
    internal void Complete(T wall)=>claims.Remove(wall);

    internal const IceClaim Work=IceClaim.Mission|IceClaim.Docking|IceClaim.Berth;
    internal static bool NeedsCrewCheck(IceClaim owners)=>(owners&Work)!=0;
    internal static IceClaim Effective(IceClaim owners,bool workAllowed) =>
        workAllowed ? owners : owners & ~Work;

    internal static int Priority(IceClaim owners) =>
        (owners&IceClaim.Berth)!=0?5:(owners&IceClaim.Maneuver)!=0?4:
        (owners&IceClaim.Docking)!=0?3:(owners&IceClaim.Mission)!=0?2:(owners&IceClaim.Route)!=0?1:0;
}
