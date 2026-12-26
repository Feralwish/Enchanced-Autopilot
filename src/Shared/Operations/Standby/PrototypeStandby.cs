using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using System.Runtime.InteropServices;
using NVector=System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class StationController
{
    internal sealed class MissionStandby
    {
        private readonly List<(DestructibleLevelWall Wall,StandbyGeometry.BlockedLeg Legs)> obstructions=new();
        private NVector from,target,inward;
        private NVector? closerBerth;
        private NVector[] hull=[];
        private double nextCheck,nextSurvey;
        private MissionStopSource source;
        private bool closedEntrance,paused,deferredForIce,surfaceDeposit;
        internal bool Watching=>!paused && (closedEntrance || obstructions.Count>0);
        internal bool IceInWay=>!paused && obstructions.Count>0;
        internal bool BlocksWork(DestructibleLevelWall wall)
        {
            if(!Watching)return false;
            foreach(var entry in obstructions)
                if(ReferenceEquals(entry.Wall,wall) && (entry.Legs & BlockedBy(wall))!=0)return true;
            return false;
        }
        internal void Reset()
        {
            obstructions.Clear();hull=[];closedEntrance=paused=deferredForIce=surfaceDeposit=false;
            source=default;closerBerth=null;nextCheck=nextSurvey=0;
        }
        internal bool SurveyDue()
        {
            if(Timing.TotalTime<nextSurvey)return false;
            nextSurvey=Timing.TotalTime+1;return true;
        }

        internal void VerifyRim(Context c,IceController.IceGeometry geometry,List<ObstacleEdge> edges)
        {
            if(paused || !surfaceDeposit || geometry.Overflow || closedEntrance)return;
            var open=ApproachController.WithoutFixedIce(geometry,edges);
            if(open.Count==edges.Count)return;
            // Only a verified swim can end the wait for a better berth.
            // Ice alongside that swim is still observed by WorkSiteIce.
            if(!StandbyGeometry.OpeningUseful(hull,from,target,CollectionsMarshal.AsSpan(edges),
                CollectionsMarshal.AsSpan(open),c.EnvironmentPenalty,
                p=>WorldSurvey.OutsideCaves(Level.Loaded!,hull,p),out var better))
            {
                // A moving obstruction may still uncover a different approach.
                if(!obstructions.Any(entry=>WorldSurvey.IsMovingIce(entry.Wall)))Reset();
                return;
            }
            // The straight line to the signal can miss an entire side
            // entrance. Observe the actual corridor to the projected berth.
            // Never hand the ice-free endpoint to movement or to the crew.
            closerBerth=better;
            obstructions.RemoveAll(entry=>!WorldSurvey.IsMovingIce(entry.Wall));
            foreach(var wall in geometry.Walls)
            {
                if(WorldSurvey.IsMovingIce(wall))continue;
                var legs=BlockedBy(wall);
                if(legs!=StandbyGeometry.BlockedLeg.None)obstructions.Add((wall,legs));
            }
            deferredForIce=IceInWay && !Mod.Settings.Options.ClearMissionIce;
        }

        // A route reset must not replace the original obstructions with a new
        // sample: a wall could already have disappeared while power was off.
        internal bool Restore(MissionNavigation missions)
        {
            if(!missions.OwnsAccessWatch(source)){Reset();return false;}
            paused=source!=missions.ActiveStop;
            return Watching;
        }

        private StandbyGeometry.BlockedLeg BlockedBy(DestructibleLevelWall wall)
        {
            var legs=StandbyGeometry.BlockedLeg.None;
            if(!WorldSurvey.IsRouteIce(wall))return legs;
            var stand=closerBerth.HasValue && !WorldSurvey.IsMovingIce(wall)?closerBerth:null;
            // Use the same parent transform as the ice survey. Cell centres
            // and body origins need not lie inside the corridor.
            foreach(var cell in wall.Cells)
            foreach(var edge in cell.Edges)
            {
                if(!edge.IsSolid || !WorldSurvey.IsRouteIceCell(wall,cell))continue;
                var a=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)));
                var b=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)));
                legs|=StandbyGeometry.Blocked(hull,from,target,inward,new(a,b,NVector.Zero),stand);
            }
            return legs;
        }

        internal void Watch(MissionStopSource mission,NVector position,NVector access,NVector[] hull,bool entrance,NVector inward)
        {
            Reset();
            if(!mission.Present || Level.Loaded is not {} level || hull.Length<3)return;
            source=mission;
            from=position;target=access;this.inward=inward;this.hull=hull;
            surfaceDeposit=!entrance && mission.Mission is MineralMission;
            closedEntrance=entrance && !MissionAccess.FreeWater(access);
            foreach(var wall in level.ExtraWalls.OfType<DestructibleLevelWall>())
            {
                var legs=BlockedBy(wall);
                if(legs!=StandbyGeometry.BlockedLeg.None)obstructions.Add((wall,legs));
            }
            deferredForIce=IceInWay && !Mod.Settings.Options.ClearMissionIce;
        }

        internal bool Reopened(Context c,Submarine vessel,PhysicsSnapshot snapshot)
        {
            if(!Watching || source!=c.Missions.ActiveStop)return false;
            c.Missions.ObserveBerth(vessel);
            if(c.Missions.CrewBerth.HasValue && !c.Missions.OwnsAccessWatch(source))
            {
                Reset();return false;
            }
            if(Timing.TotalTime<nextCheck)return false;
            nextCheck=Timing.TotalTime+.75;
            // A temporary stand selected under silent running can be
            // reconsidered once when the stored preference takes effect.
            // The crew latch below also applies to this policy change.
            bool opening=deferredForIce && Mod.Settings.Options.ClearMissionIce ||
                closedEntrance && MissionAccess.FreeWater(target);
            if(!opening)
                foreach(var (wall,legs) in obstructions)
                    if(Level.Loaded?.ExtraWalls.Contains(wall)!=true || (legs & ~BlockedBy(wall))!=0)
                    {opening=true;break;}
            if(!opening)return false;
            if(surfaceDeposit)
            {
                if(c.Combat.Diverted || !snapshot.Model.CanPredict ||
                    !WorldSurvey.CollectObstacles(c,vessel,snapshot.State,snapshot.Model))return false;
                var edges=ApproachController.MissionApproachEdges(c.Edges,WorldSurvey.CaptureIceGeometry(c,snapshot));
                var span=CollectionsMarshal.AsSpan(edges);
                var scene=GeometryIndex.Get(span);
                bool unsettled=false;
                bool BetterBerth(NVector candidate)
                {
                    if(!StandbyGeometry.Improves(from,candidate,target) ||
                        !WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,candidate))return false;
                    if(MissionApproach.CanSettle(snapshot,c.Hull,candidate,edges,scene))return true;
                    unsettled=true;
                    return false;
                }
                if(!StandbyGeometry.TryFind(c.Hull,snapshot.State.Position,target,span,c.EnvironmentPenalty,out _,BetterBerth))
                {
                    // A transient inability to brake or start the sweep while
                    // recovering from drift must not consume the opening.
                    if(unsettled || StandbyGeometry.RetryFromBerth(c.Hull,snapshot.State.Position,
                        from,target,span,c.EnvironmentPenalty,
                        p=>WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,p)))return false;
                    deferredForIce=false;
                    // This edge no longer matters. Keep all other obstructions,
                    // including coincident solids, under observation.
                    for(int i=obstructions.Count-1;i>=0;i--)
                    {
                        var (wall,legs)=obstructions[i];
                        var remaining=Level.Loaded?.ExtraWalls.Contains(wall)==true
                            ?legs & BlockedBy(wall):StandbyGeometry.BlockedLeg.None;
                        if(remaining==StandbyGeometry.BlockedLeg.None)obstructions.RemoveAt(i);
                        else obstructions[i]=(wall,remaining);
                    }
                    // A cleared route for the diver can leave the hull's
                    // closest legal berth exactly where it already was.
                    if(c.Missions.HeldAccess==null && c.Missions.CrewBerth is {} berth)
                        c.Missions.RequestAccessReview(berth,ApproachPlacement.SurveyRadius(
                            NVector.Distance(berth,target),c.Hull.Max(p=>p.Length())));
                    if(!Watching && !DockingController.WatchingMissionDock(c))c.Missions.ConfirmBerthAccess();
                    return false;
                }
            }
            bool resume=c.Missions.TryResumeAccess(c.Missions.CrewOutside(vessel)>0,opening:true);
            Reset();return resume;
        }
    }

    // A verified parking place does not imply a clear exit for a diver.
    // Keep the work-site obstruction separate from the route to that place.
    internal static DestructibleLevelWall? CollectWorkSiteIce(Context c,IceController.IceGeometry geometry)
    {
        if(!Mod.Settings.Options.ClearMissionIce || c.MissionMode!=true || c.Wreck.Host!=null ||
            c.Route.HoldAnchor!=null || c.Docking.Alignment!=null || c.Missions.Current is not
            {IsCombat:false,IsDelivery:false,ConditionsMet:false,AwaitingConfirmation:false,
                Unsupported:false,PositionWorld:not null} objective || objective.Id!=c.ObjectiveId)return null;
        if(c.Owner?.ControlledSub is not {} vessel || c.Missions.CrewOutside(vessel)>0)return null;
        DestructibleLevelWall? first=null;
        void Submit(DestructibleLevelWall wall,IceClaim claim)
        {
            first??=wall;
            if(!c.IceTraffic.Silent)c.IceTraffic.Requests.Request(wall,claim);
        }
        var dock=DockingController.MissionDockIce(c);
        if(dock!=null && geometry.Walls.Contains(dock))Submit(dock,IceClaim.Docking);
        if(Mod.Settings.Options.Approach==TargetApproach.Minimum &&
            c.MissionIce?.Blocker is {} surveyed && geometry.Walls.Contains(surveyed))Submit(surveyed,IceClaim.Mission);
        var held=c.Missions.HeldAccess;
        if(c.MissionAnchor==null || !objective.RequiresLeavingVessel ||
            held==null && !c.Standby.IceInWay && !c.ApproachSearch.Applied)return first;
        for(int i=0;i<geometry.Walls.Length;i++)
        {
            var wall=geometry.Walls[i];
            // These are actual, currently present obstacles. Only the
            // hypothetical search before arrival is restricted to fixed ice.
            if(!WorldSurvey.ClearableIce(wall))continue;
            var edges=geometry.CorridorBodies[i].Edges;
            if(c.Standby.BlocksWork(wall) || (held!=null
                ? StandingGeometry.AccessBlockedBy(held.Hatch,held.Path.Span,held.Inward,edges,2)
                : c.ApproachSearch.Applied && c.ApproachSearch.AccessBlockedBy(edges,clearance:2)))Submit(wall,IceClaim.Mission);
        }
        return first;
    }

    internal static void ResetMissionLeg(Steering terminal,Context c)
    {
        c.Route.ResetGeometry();c.Route.Progress.Available();
        c.Navigation.Reset();c.Planner.Reset();c.ApproachSearch.Reset();
        c.MissionApproachAttempted=c.MissionApproachUnavailable=false;
        c.MissionNodes=null;c.MissionAnchor=null;c.MissionPathGoal=null;
        c.HoldingSettled=c.QuietHold=c.MissionSettled=false;c.UntilPlan=0;
        terminal.steeringPath=null;
    }

    // An uncommitted distance stop can be moved before the crew leaves.
    // Never transfer a confirmed diver route, a dock or an occupied berth.
    internal static bool TryShelterStop(Context c,PhysicsSnapshot snapshot,NVector target,NVector last,out NVector stop)
    {
        stop=last;
        if(!snapshot.Model.CanPredict || c.Missions.CrewBerth.HasValue || c.MissionAnchor.HasValue ||
            c.Docking.MissionDock!=null || c.Docking.Alignment!=null || c.Standby.Watching ||
            c.ApproachSearch.Applied || c.Combat.Diverted || !c.ObstaclesComplete)return false;
        var geometry=WorldSurvey.CaptureIceGeometry(c,snapshot);
        if(geometry.Overflow || geometry.Bodies.Length==0)return false;
        var strokes=new List<ObstacleEdge>();
        foreach(var body in geometry.Bodies)
            if(body.AngularSpeed!=0)
                StandbyGeometry.AddStroke(strokes,body.Edges,body.Position,body.Origin,body.Amplitude);
        var from=snapshot.State.Position;
        List<ObstacleEdge>? edges=null;
        GeometryIndex? scene=null;
        bool CanWait(NVector point)
        {
            edges??=ApproachController.MissionApproachEdges(c.Edges,geometry);
            scene??=GeometryIndex.Get(CollectionsMarshal.AsSpan(edges));
            return (c.EnvironmentPenalty?.Invoke(from,point)??0)<=0 &&
                MissionStaging.Clear(c.Hull,from,point,scene.Query(c.Hull,from,point,clearance:2),2) &&
                CanWaitAt(c,snapshot,point,edges,scene);
        }
        return StandbyGeometry.TrySheltered(c.Hull,from,target,last,CollectionsMarshal.AsSpan(strokes),CanWait,out stop);
    }

    internal static bool CanWaitAt(Context c,PhysicsSnapshot snapshot,NVector point,List<ObstacleEdge> edges,
        GeometryIndex scene)=>WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,point) &&
            MissionApproach.CanSettle(snapshot,c.Hull,point,edges,scene);

    // The local search may still find a closer berth. In the meantime
    // approach the reachable rim instead of braking at the survey boundary.
    internal static void StageSurvey(Steering terminal,Context c,PhysicsSnapshot snapshot,NVector goal,List<ObstacleEdge> edges)
    {
        var search=c.ApproachSearch;
        if(search.SurveyStop.HasValue || c.MissionNodes is not {Length:>0} nodes ||
            search.Accesses.Length==0 || search.Accesses.Any(a=>a.Entrance) ||
            !snapshot.Model.CanPredict || c.Combat.Diverted || !c.Standby.SurveyDue())return;
        var span=CollectionsMarshal.AsSpan(edges);
        if(!StandbyGeometry.NeedsRim(c.Hull,nodes[^1],goal,span,out bool embedded))return;
        var scene=GeometryIndex.Get(span);
        var from=snapshot.State.Position;
        if(!StandbyGeometry.TryFind(c.Hull,from,goal,span,c.EnvironmentPenalty,out var stop,
            p=>(embedded || StandbyGeometry.Improves(nodes[^1],p,goal)) &&
                CanWaitAt(c,snapshot,p,edges,scene)))return;
        search.SurveyStop=stop;
        c.MissionNodes=[stop];
        c.Navigation.Reset();c.Planner.Reset();c.Route.Progress.Restart();
        terminal.steeringPath=null;
    }

    internal static void ReviewStandby(Context c,Submarine vessel,MissionObjective objective,PhysicsSnapshot snapshot)
    {
        var shore=c.ApproachSearch;
        var geometry=WorldSurvey.CaptureIceGeometry(c,snapshot);
        var edges=ApproachController.MissionApproachEdges(c.Edges,geometry);
        if(!snapshot.Model.CanPredict || c.Combat.Diverted ||
            !MissionStaging.Clear(c.Hull,snapshot.State.Position,shore.Anchor,CollectionsMarshal.AsSpan(edges),1))
        {shore.Reset();return;}
        shore.CheckShore(vessel,objective,c.Hull,edges);
        // A sliced diver search may finish after the ship has moved or
        // braking authority has changed. Recheck before publishing access.
        if(!shore.Applied)return;
        if(!CanWaitAt(c,snapshot,shore.Anchor,edges,GeometryIndex.Get(CollectionsMarshal.AsSpan(edges))))shore.Reset();
        else c.Standby.VerifyRim(c,geometry,edges);
    }

    private static void ReviewHeldAccess(Context c,Submarine vessel,MissionObjective objective,
        PhysicsSnapshot snapshot,NVector berth)
    {
        var shore=c.ApproachSearch;
        var radius=c.Missions.PendingAccessRadius;
        if(radius<=0 || objective.ConditionsMet || objective.AwaitingConfirmation ||
            c.Missions.SelectedMission is not MineralMission || Mod.Settings.Options.Approach!=TargetApproach.Minimum)
        {
            if(shore.ReviewingShore)shore.Reset();
            return;
        }
        if(!shore.ReviewingShore || shore.Anchor!=berth)
        {
            shore.Reset();
            shore.ReviewShore(berth,radius);
            // Obstacle capture may already have run for a shorter survey.
            // Let the next frame collect the entire path before testing it.
            return;
        }
        if(c.Combat.Diverted || !snapshot.Model.CanPredict ||
            NVector.DistanceSquared(snapshot.State.Position,berth)>4 ||
            !WorldSurvey.CollectObstacles(c,vessel,snapshot.State,snapshot.Model))return;
        ReviewStandby(c,vessel,objective,snapshot);
        if(shore.ReviewingShore)return;
        c.Missions.FinishAccessReview(berth,shore.CaptureAccess(berth));
        if(!shore.Applied)return;
        if(!c.Standby.Watching && !DockingController.WatchingMissionDock(c))c.Missions.ConfirmBerthAccess();
        c.MissionApproachDetail=shore.Detail;
    }

    internal static void BeginStandby(Steering terminal,Context c,PhysicsSnapshot snapshot,
        MissionObjective objective,NVector destination,List<ObstacleEdge> edges)
    {
        var from=snapshot.State.Position;
        var access=c.ApproachSearch.Accesses.FirstOrDefault(a=>a.Entrance);
        var point=access.Entrance?access.Position:destination;
        // A successful voyage route says nothing about the path from the
        // hatch into a recess that has no native cave marker.
        bool surfaceDeposit=!access.Entrance && c.Missions.SelectedMission is MineralMission;
        var planned=c.ApproachSearch.SurveyStop;
        c.Standby.Watch(c.Missions.ActiveStop,from,point,c.Hull,access.Entrance,access.Inward);
        ResetMissionLeg(terminal,c);
        c.MissionKeepDistance=true;
        // When the preferred stand cannot be reached through ice, keep
        // the ice in the collision scene and take the closest safe shelf.
        // A fallback waypoint alone need not be reachable by the full hull.
        if(!(access.Entrance || surfaceDeposit || c.Standby.IceInWay) ||
            !snapshot.Model.CanPredict || c.Combat.Diverted)return;
        var scene=GeometryIndex.Get(CollectionsMarshal.AsSpan(edges));
        bool CanWait(NVector point)=>CanWaitAt(c,snapshot,point,edges,scene);
        NVector stop;
        if(planned is {} prior && !MissionStaging.Overtaken(from,prior,point) &&
            MissionStaging.Clear(c.Hull,from,prior,CollectionsMarshal.AsSpan(edges),1) && CanWait(prior))
        {
            // The first survey may have started on the far side of a bend.
            // Refine from the actual position once, before committing the crew.
            stop=StandbyGeometry.TryFind(c.Hull,from,point,CollectionsMarshal.AsSpan(edges),
                c.EnvironmentPenalty,out var better,p=>StandbyGeometry.Improves(prior,p,point) && CanWait(p))
                ?better:prior;
        }
        else if(!StandbyGeometry.TryFind(c.Hull,from,point,CollectionsMarshal.AsSpan(edges),
                c.EnvironmentPenalty,out stop,CanWait))
        {
            // A boat already in a recess may have less than the two metres
            // needed to advance. Do not send it through a native waypoint
            // inside rock when a stationary hold is physically clear.
            if(snapshot.State.Velocity.LengthSquared()>.25f || !WorldSurvey.ClearSweep(c,from,from) || !CanWait(from))return;
            stop=from;
        }
        if(stop!=from)c.Standby.Watch(c.Missions.ActiveStop,stop,point,c.Hull,access.Entrance,access.Inward);
        c.MissionPathGoal=objective.PositionWorld;
        c.MissionNodes=[stop];
        if(surfaceDeposit)
            c.ApproachSearch.ReviewShore(stop,ApproachPlacement.SurveyRadius(
                Math.Max(NVector.Distance(from,point),NVector.Distance(stop,point)),c.Hull.Max(p=>p.Length())));
        c.MissionApproachDetail=access.Entrance?"Waiting outside mission entrance; diver passage not confirmed":
            "Waiting on the reachable side of the deposit; diver passage not confirmed";
    }
}
