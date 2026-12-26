using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;
internal static partial class ApproachController
{
    internal sealed class MissionApproachClearance(double now)
    {
        internal readonly MissionApproach.Search Survey=new();
        internal readonly MissionClearanceProgress Progress=new(now);
        internal NVector[]? Route;
        internal DestructibleLevelWall? Blocker;
        internal float Health;
        internal bool Surveying;
        internal NVector? Intermediate;
        internal double NextStageCheck;
    }

    private static NVector SurveyHold(Context c,PhysicsSnapshot snapshot,NVector destination,List<ObstacleEdge> edges)
    {
        var from=snapshot.State.Position;
        var span=System.Runtime.InteropServices.CollectionsMarshal.AsSpan(edges);
        var prior=MissionStaging.SurveyAnchor(from,destination,c.ApproachSearch.SurveyStop,c.MissionAnchor);
        if(prior is {} stop && MissionStaging.Clear(c.Hull,from,stop,span,1))return stop;
        if(!snapshot.Model.CanPredict || c.Combat.Diverted || snapshot.State.Velocity.LengthSquared()<.25f)return from;
        // Use the physical braking runout once, before a berth is committed.
        // An unsafe coast point must never become a new requested destination.
        var predicted=snapshot.State;
        for(int i=0;i<24 && predicted.Velocity.LengthSquared()>.01f;i++)
        {
            predicted=PhysicsPredictor.Step(snapshot.Model,predicted,PhysicsPredictor.BrakeCommand(snapshot.Model,predicted),.25f);
            if(!predicted.IsFinite)return from;
        }
        var coast=predicted.Position;
        if(NVector.DistanceSquared(coast,destination)>=NVector.DistanceSquared(from,destination) ||
            !MissionStaging.Clear(c.Hull,from,coast,span,1) || (c.EnvironmentPenalty?.Invoke(from,coast)??0)>0)return from;
        return StationController.CanWaitAt(c,snapshot,coast,edges,GeometryIndex.Get(span))?coast:from;
    }

    private static NVector? IntermediateStop(Context c,MissionApproachClearance ice,PhysicsSnapshot snapshot,
        NVector destination,List<ObstacleEdge> edges)
    {
        var from=snapshot.State.Position;
        if(!snapshot.Model.CanPredict || c.Combat.Diverted || !Mod.Settings.Options.ClearMissionIce ||
            ice.Route is not {Length:>0} route)return null;
        double now=Timing.TotalTime;
        if(ice.Intermediate==null && now<ice.NextStageCheck)return null;
        var scene=GeometryIndex.Get(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(edges));
        if(ice.Intermediate==null)
        {
            ice.NextStageCheck=now+2;
            var waypoint=route[0];
            if(!MissionStaging.TryAdvance(c.Hull,from,waypoint,destination,
                scene.Query(c.Hull,from,waypoint,clearance:2),c.EnvironmentPenalty,out var candidate) ||
                !WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,candidate) ||
                !MissionApproach.CanSettle(snapshot,c.Hull,candidate,edges,scene))return null;
            ice.Intermediate=candidate;
            c.HoldingSettled=c.QuietHold=false;
        }
        if(ice.Intermediate is not {} stop)return null;
        if(MissionStaging.Overtaken(from,stop,destination) ||
            !MissionStaging.Clear(c.Hull,from,stop,scene.Query(c.Hull,from,stop,clearance:1),1))
        {
            ice.Intermediate=null;ice.NextStageCheck=now+2;StationController.SetAnchor(c,from);
            return null;
        }
        ice.Progress.ObserveApproach(now,NVector.Distance(from,destination));
        if(ApproachPlacement.RefineAfterArrival(true,NVector.Distance(from,stop),snapshot.State.Velocity.LengthSquared()))
        {
            ice.Intermediate=null;ice.NextStageCheck=now+2;StationController.SetAnchor(c,from);
            c.ApproachSearch.RestartLeg(refine:true);
            return null;
        }
        return stop;
    }

    internal static void EndMissionIce(Context c)
    {
        if(c.MissionIce?.Blocker is {} wall)c.IceTraffic.Requests.Release(wall,IceClaim.Mission);
        c.MissionIce=null;
    }

    internal static List<ObstacleEdge> MissionApproachEdges(List<ObstacleEdge> edges,IceController.IceGeometry geometry)
    {
        if(geometry.CorridorBodies.Length==0)return edges;
        var known=edges.Select(edge=>(edge.A,edge.B)).ToHashSet();
        var extra=new List<ObstacleEdge>();
        foreach(var body in geometry.CorridorBodies)
            foreach(var edge in body.Edges)
                if(!known.Contains((edge.B,edge.A)) && known.Add((edge.A,edge.B)))
                    extra.Add(edge with{Velocity=body.Velocity});
        if(extra.Count==0)return edges;
        // The local survey expects the four artificial bounds at the end.
        return edges.Take(edges.Count-4).Concat(extra).Concat(edges.TakeLast(4)).ToList();
    }

    // Survey only. The physical scene is still used for every movement.
    internal static List<ObstacleEdge> WithoutFixedIce(IceController.IceGeometry geometry,List<ObstacleEdge> edges)
    {
        bool IsIce(ObstacleEdge edge)=>!edge.QueryBoundary && !edge.ShipOnly && !edge.DockingFixture &&
            (geometry.IceEdges.Contains((edge.A,edge.B)) || geometry.IceEdges.Contains((edge.B,edge.A))) &&
            !geometry.DynamicEdges.Contains((edge.A,edge.B)) && !geometry.DynamicEdges.Contains((edge.B,edge.A));
        return edges.Where(edge=>!IsIce(edge)).ToList();
    }

    private static bool TryClearMissionApproach(Steering terminal,Context c,PhysicsSnapshot snapshot,MissionObjective objective,
        IceController.IceGeometry geometry,List<ObstacleEdge> approachEdges)
    {
        if(geometry.Overflow){EndMissionIce(c);return false;}
        if(geometry.Walls.Length==0 && c.MissionIce==null)return false;
        double now=Timing.TotalTime;
        var clearance=c.MissionIce??=new(now);
        bool VerifyChangedScene()
        {
            bool moved=geometry.CorridorBodies.Any(body=>clearance.Progress.Moved(body.Id,body.Position));
            if(!clearance.Progress.Recheck(geometry.CorridorBodies.Length,moved,clearance.Blocker!=null,now))
            {EndMissionIce(c);return false;}
            if(clearance.Blocker is {} previous)c.IceTraffic.Requests.Release(previous,IceClaim.Mission);
            clearance.Blocker=null;clearance.Route=null;clearance.Surveying=false;
            clearance.Intermediate=null;clearance.NextStageCheck=0;
            clearance.Progress.BeginScene();
            c.ApproachSearch.RecheckOpening(clearance.Survey);
            clearance.Survey.Reset();
            return true;
        }
        if(geometry.Walls.Length==0)return VerifyChangedScene();
        var terrain=WithoutFixedIce(geometry,approachEdges);
        if(clearance.Route==null)
        {
            // This survey is a counterfactual only. Its route cannot be handed
            // to steering while the physical ice is still present.
            if(terrain.Count==approachEdges.Count || clearance.Progress.Expired(now))
            {EndMissionIce(c);return false;}
            if(!clearance.Surveying)
            {
                foreach(var ice in geometry.CorridorBodies)clearance.Progress.Remember(ice.Id,ice.Position);
                clearance.Survey.SetIceProbe(geometry.Walls);
                clearance.Surveying=true;
            }
            clearance.Survey.Snapshot=snapshot;
            var result=clearance.Survey.Step(terminal,terminal.ControlledSub!,objective,c.Hull,terrain,now);
            if(result==ApproachSearchResult.Searching)return true;
            if(result!=ApproachSearchResult.Found || clearance.Survey.NeedsRefinement)
            {EndMissionIce(c);return false;}
            clearance.Route=clearance.Survey.Route;
        }
        var route=clearance.Route;
        if(CutsApproachRoute(c.Hull,snapshot.State.Position,route,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(terrain),.75f))
        {EndMissionIce(c);return false;}
        // A boat already on station may have no leg left. The airlock,
        // diver route and cave entrance still need to be passable.
        DestructibleLevelWall? blocker=null;
        for(int i=0;i<geometry.Walls.Length;i++)
        {
            if(!MissionAccess.ProbeIce(geometry.Walls[i]))continue;
            var edges=geometry.CorridorBodies[i].Edges;
            if(!CutsApproachRoute(c.Hull,snapshot.State.Position,route,edges,.75f) &&
                !clearance.Survey.AccessBlockedBy(edges))continue;
            blocker=geometry.Walls[i];break;
        }
        if(blocker==null)return VerifyChangedScene();
        if(clearance.Blocker!=blocker || blocker.Health<clearance.Health)
        {
            if(clearance.Blocker is {} previous && previous!=blocker)c.IceTraffic.Requests.Release(previous,IceClaim.Mission);
            clearance.Progress.ObserveBlocker(now,blocker==clearance.Blocker && blocker.Health<clearance.Health);
            clearance.Blocker=blocker;clearance.Health=blocker.Health;
        }
        if(clearance.Progress.Expired(now)){EndMissionIce(c);return false;}
        c.IceRoute=(route.Length>0?route[^1]:clearance.Survey.Anchor)-snapshot.State.Position;
        return true;
    }

    internal static bool CutsApproachRoute(NVector[] hull,NVector from,NVector[] route,ReadOnlySpan<ObstacleEdge> edges,float clearance)
    {
        var index=edges.Length>32?GeometryIndex.Get(edges):null;
        foreach(var to in route)
        {
            var candidates=index==null?edges:index.Query(hull,from,to,clearance:clearance);
            foreach(var edge in candidates)
                if(!GeometrySweep.SafeMotion(hull,from,to,edge,0,0,clearance))return true;
            from=to;
        }
        return false;
    }
}
