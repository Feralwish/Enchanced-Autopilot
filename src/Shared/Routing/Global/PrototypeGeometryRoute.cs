using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class RoutePlanner
{
    internal static void SelectProfile(Context c, bool invalidateFirst = false)
    {
        if (!c.Route.SelectProfile(Mod.Settings.Options.Profile, invalidateFirst)) return;
        c.Navigation.Reset();
        StationController.ProfileChanged(c);
    }

    // Commit at the next route selection, never halfway through a motion
    // decision. The original survey still owns opening detection until then.
    internal static bool TryDetour(Context c,PhysicsSnapshot snapshot,NVector destination)
    {
        var route=c.Route;
        if(route.Passage.Search is not { Finished:true,Success:true } job)return false;
        if(!c.ObstaclesComplete || route.GeometryProfile!=Mod.Settings.Options.Profile ||
            !job.ShapeMatches(c.Hull) || NVector.DistanceSquared(snapshot.State.Position,job.Start)>4 ||
            NVector.DistanceSquared(destination,job.Destination)>100 || !route.AcceptAlternative(job))
        {
            route.Passage.Reset();
            return false;
        }
        c.Navigation.Reset();
        c.Planner.Reset();
        return true;
    }

    internal static bool PrepareGeometryRoute(Steering terminal,Context c,PhysicsSnapshot snapshot,
        NVector destination,float radius,MissionObjective? objective=null,bool minimum=false)
    {
        var vessel=terminal.ControlledSub!;
        SelectProfile(c, invalidateFirst:true);
        if(c.Route.GeometryJob is {} previous && (previous.MinimumApproach!=minimum || !previous.ShapeMatches(c.Hull) ||
            NVector.DistanceSquared(previous.Destination,destination)>100))c.Route.ResetGeometry();
        if(c.Route.GeometryPath!=null || c.Route.GeometryFallback)return false;
        if(c.Route.GeometryJob==null)
        {
            c.Route.Begin(new(vessel,c.Hull,c.Connected,snapshot,destination,radius,objective,minimum,
                WorldSurvey.PreferredClearance(c,snapshot)),snapshot.State.Position);
            c.LastPlannerMode=null;
        }
        var job=c.Route.GeometryJob!;
        job.Step();
        if(job.Finished)
        {
            if((job.Success || job.ClearanceGuide!=null) && NVector.Distance(snapshot.State.Position,job.Start)>10)
            {c.Route.ResetGeometry();return PrepareGeometryRoute(terminal,c,snapshot,destination,radius,objective,minimum);}
            c.Route.Complete(job);
            if(!c.Route.GeometryFallback)
            {
                // A recalculation (including a newly attached shuttle) invalidates the
                // old mission stand. Completed-mission holds never enter this method.
                if(objective!=null)StationController.InvalidateStand(c);
            }
            return false;
        }
        MotionController.KeepPosition(terminal,c,snapshot,c.Route.PlanningAnchor ?? snapshot.State.Position);
        // Holding during computation never suppresses immediate defence or live ice safety.
        if(c.Threats.Count>0)
        {
            var defence=ManeuverController.PlanRouteMotion(c,vessel,snapshot,NVector.Zero,.2f,c.ObstaclesComplete);
            if(defence.Intent.Mode!=EncounterMode.Route)c.Demand.Course(defence.Decision.Command,true,!defence.Decision.Safe);
        }
        c.IceRoute=NVector.Zero;
        c.Detail=$"Geometry route calculation: stage={job.Stage}; progress={job.Progress}";
        c.MissionMotion="РАСЧЁТ МАРШРУТА";
        return true;
    }

    internal static bool RouteNeedsRecalculation(Context c,NVector[] nodes,int index,PhysicsSnapshot snapshot,float elapsed)
    {
        if(!RouteMonitor.ObserveProgress(c,nodes,index,snapshot,elapsed))return false;
        c.Route.ResetGeometry();c.Navigation.Reset();c.Planner.Reset();
        c.Route.InvalidateTransitPath();c.UntilPlan=0;
        c.IceRoute=NVector.Zero;
        return true;
    }
}
