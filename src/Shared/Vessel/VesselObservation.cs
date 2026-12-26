using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;

namespace EnhancedAutopilot.Prototype;

internal static partial class VesselSystems
{
    internal static void UpdateHull(Context c, Submarine vessel)
    {
        var connected = vessel.GetConnectedSubs().Append(vessel).Distinct().Where(v => !v.Info.IsOutpost).OrderBy(v => v.ID).ToArray();
        var hull=c.HullGeometry.Capture(vessel,connected);
        if(ReferenceEquals(hull,c.Hull))return;
        if(c.Hull.Length>0)
        {
            c.Route.ResetGeometry();c.Route.InvalidateTransitPath();
            StationController.HullChanged(c);
        }
        c.Hull = hull;
        c.Connected = connected; c.Offsets = connected.Select(v => v.WorldPosition - vessel.WorldPosition).ToArray();
        c.Planner.Reset();c.Navigation.Reset();
    }
}
