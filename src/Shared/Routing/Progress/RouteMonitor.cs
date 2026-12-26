using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static class RouteMonitor
{
    internal static void ScheduleRouteRetry(RouteProgressState progress) =>
        progress.ScheduleRetry(Timing.TotalTime, RouteRetryScene);
    internal static bool RouteRetryDue(RouteProgressState progress) =>
        progress.RetryDue(Timing.TotalTime, RouteRetryScene);

    // Health changes alone do not trigger replans; removal/destruction/collider
    // enablement does. One scan per second occurs only while waiting for a path.
    private static ulong RouteRetryScene()
    {
        ulong hash=14695981039346656037UL;
        if(Level.Loaded is not {} current)return hash;
        unchecked
        {
            foreach(var wall in current.ExtraWalls.OfType<DestructibleLevelWall>())
            {
                hash=(hash^(uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wall))*1099511628211UL;
                hash=(hash^(wall.Destroyed?1UL:0UL))*1099511628211UL;
                hash=(hash^(wall.Body.Enabled?1UL:0UL))*1099511628211UL;
            }
        }
        return hash;
    }
    internal static int RouteProgressIndex(Steering terminal,Context c,NVector[] nodes,NVector position)
    {
        // Native fallback uses exactly the same physical cursor as the geometric
        // route. A distant preview is not a waypoint reached by the boat.
        // Evasion changes steering, never the hull's actual place on the route.
        bool suspended=!c.ObstaclesComplete;
        int index=c.Route.Progress.Advance(nodes,position,c.Hull,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),suspended:suspended,
            rejoining:c.Combat.RecentDiversion);
        if(!suspended && c.Route.TravelNodes==null && terminal.SteeringPath is {} native &&
            index>native.CurrentIndex && index<native.Nodes.Count)
            native.SkipToNode(index);
        return index;
    }
    internal static bool CanFinishRoute(Context c,NVector position,NVector target,float tolerance)=>
        RouteProgressCursor.CanFinish(position,target,tolerance,c.Hull,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),c.ObstaclesComplete,
            c.Combat.Diverted);

    // Sample the final wait decision on a fresh navigation frame only.
    // A cached command, a crew berth and a silent hold are not evidence.
    internal static void ObservePassage(Context c, PhysicsSnapshot snapshot, float elapsed)
    {
        var route=c.Route;
        if(route.ClearanceGuide is not {} guide || route.GeometryJob is not {} survey)return;
        var review=route.Passage;
        if(c.Director.Phase is not (NavigationPhase.Transit or NavigationPhase.Mission) ||
            c.Demand.Source is not (DemandSource.Travel or DemandSource.Safety) ||
            !c.IntentionalWait || !c.ObstaclesComplete || c.UncontrolledDescent || c.Combat.Diverted ||
            c.Profiles.State.Profile==FlightProfile.Silent || c.SonarProblem!=SonarNavigationProblem.None ||
            c.MissionAnchor!=null || c.MissionSettled || route.HoldAnchor!=null ||
            !c.IceTraffic.WasBlocking || c.IceTraffic.Wall is not {} wall ||
            c.IceTraffic.CorridorDecision.HasPassage || c.IceTraffic.Geometry is { Overflow:true })
        {
            review.Reset();
            return;
        }
        int index=route.Progress.GeometryIndex;
        if(review.Observe(wall,guide,index,snapshot.State.Position,snapshot.State.Velocity,elapsed,
            c.IceTraffic.Execution.Failed(wall)) &&
            survey.CheckDetour(wall,index,snapshot) is {} alternative)
            review.Start(alternative);
        if(review.Search is not {} search)return;
        if(!search.Finished)search.Step(1);
        c.Detail+="; passageReview="+(search.Finished ?
            search.Success?"detour":search.BudgetLimited?"incomplete":"blocked" : "searching");
    }

    internal static bool ObserveProgress(Context c,NVector[] nodes,int index,PhysicsSnapshot snapshot,float elapsed)
    {
        // A provisional path to the edge of the local grid can move the boat
        // without reconnecting it to the requested point.
        bool? reconnected=c.Navigation.BudgetLimited ? null : c.Navigation.Blocked ? false :
            c.Navigation.CanAdvance ? true : null;
        return c.Route.Progress.Observe(nodes,index,snapshot.State.Position,elapsed,
            travelling:c.ObstaclesComplete && !c.IntentionalWait,diverted:c.Combat.Diverted,
            reconnected:reconnected);
    }
}
