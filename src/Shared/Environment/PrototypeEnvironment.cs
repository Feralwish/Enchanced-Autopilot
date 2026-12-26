using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class WorldSurvey
{
    internal static bool OutsideCaves(Barotrauma.Level level, NVector[] hull, NVector position)
    {
        foreach (var cave in level.Caves)
        {
            var a = cave.Area;
            if (!CaveBounds.FromDisplay(a.Left, a.Top, a.Right, a.Bottom).Clear(hull, position)) return false;
        }
        return true;
    }

    internal static float PreferredClearance(Context c,PhysicsSnapshot snapshot)
    {
        // Silent retains its existing acoustic route preferences. The wider
        // cruising envelope is a cost, never an additional collision wall.
        if(Mod.Settings.Options.Profile==FlightProfile.Silent || c.Docking.Alignment!=null)return 0;
        float height=c.Hull.Length>0?c.Hull.Max(p=>p.Y)-c.Hull.Min(p=>p.Y):8;
        float margin=Math.Clamp(height*.65f+snapshot.State.Velocity.Length()*.6f,6,12);
        NVector? target=c.MissionAnchor ?? (c.ApproachSearch.Applied?c.ApproachSearch.Anchor:null);
        if(target is {} stand)margin*=Math.Clamp((NVector.Distance(snapshot.State.Position,stand)-8)/25,0,1);
        // Do not restart the incremental local search for centimetres/second
        // of ordinary acceleration. Profile changes still invalidate immediately.
        return c.Navigation.PreferredClearance(margin);
    }

    internal static void RefreshEnvironment(Context c,PhysicsSnapshot snapshot)
    {
        RoutePlanner.SelectProfile(c);
        var environment=CaptureEnvironment(c,snapshot,
            MathF.Ceiling(Math.Clamp(LocalRoute.Horizon(snapshot.Model,snapshot.State,c.Hull)+30,80,220)/20)*20);
        if(!ReferenceEquals(c.Environment,environment))
        {
            c.Environment=environment;
            c.EnvironmentPenalty=environment.Count>0?environment.Penalty:null;
        }
    }

    private static EnvironmentRoute CaptureEnvironment(Context c,PhysicsSnapshot snapshot,float range)
    {
        var objective=c.MissionMode==true?c.Missions.Current:null;
        bool minimum=objective is {IsCombat:false,Unsupported:false} && c.MissionApproachAttempted && !c.MissionKeepDistance &&
            Mod.Settings.Options.Approach==TargetApproach.Minimum;
        NVector? goal=minimum && objective!.PositionWorld is {} position?GameVector.Num(FarseerPhysics.ConvertUnits.ToSimUnits(position)):null;
        return EnvironmentCapture.Capture(c.Hull,snapshot,minimum && goal.HasValue,range,goal);
    }

    internal static NavigationFrame NavigationScene(Context c, PhysicsSnapshot snapshot, bool complete, bool berth)
    {
        RefreshEnvironment(c, snapshot);
        // Keep the hard hull sweep at a confirmed stand, but waive the comfort margin.
        float clearance = berth ? 0 : PreferredClearance(c, snapshot);
        var ice = complete ? RouteIceBodies(c, snapshot) : Array.Empty<MovingIceBody>();
        return new(snapshot, c.Hull, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),
            ice, complete, clearance, c.EnvironmentPenalty);
    }
}
