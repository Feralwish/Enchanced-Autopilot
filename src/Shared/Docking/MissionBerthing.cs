using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class DockingController
{
    // Keep the native identity and the precise swept path which failed. Damage
    // alone does not reopen a corridor. A moved or removed edge can do so.
    internal sealed record MissionDockBlockage(DestructibleLevelWall Wall,NVector From,NVector[] Route)
    {
        internal bool Blocks(NVector[] hull)
        {
            if(Wall.Destroyed || Level.Loaded?.ExtraWalls.Contains(Wall)!=true || !WorldSurvey.ClearableIce(Wall))return false;
            foreach(var cell in Wall.Cells)
            foreach(var edge in cell.Edges)
            {
                if(!edge.IsSolid)continue;
                var a=GameVector.Num(Wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)));
                var b=GameVector.Num(Wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)));
                var from=From;
                foreach(var to in Route)
                {
                    if(!GeometrySweep.SafeMotion(hull,from,to,new(a,b,NVector.Zero),0,0,.01f))return true;
                    from=to;
                }
            }
            return false;
        }
    }

    internal static bool WatchingMissionDock(Context c)=>
        c.Docking.MissionDock is {Exhausted:true,Source:{Present:true} source} attempt && source==c.Missions.ActiveStop &&
        (attempt.Ice!=null || attempt.BlockedFrom.HasValue || attempt.Ports!=null);

    internal static DestructibleLevelWall? MissionDockIce(Context c)=>
        WatchingMissionDock(c) && c.Docking.MissionDock?.Ice is {} ice &&
        (!c.Missions.CrewBerth.HasValue || c.Missions.OwnsAccessWatch(c.Docking.MissionDock!.Source)) &&
        ice.Blocks(c.Hull)?ice.Wall:null;

    internal static bool TryReopenMissionDock(Steering helm,Context c,PhysicsSnapshot snapshot,MissionObjective objective,float elapsed)
    {
        // A power interruption clears the navigation plan. Only the original
        // temporary berth, still owned and watched, may recreate a lost survey.
        // A newly freed port must not be evaluated just once from a position
        // the vessel drifted to during an outage. Recover the work stop first.
        if(c.Missions.CrewBerth is not {} berth || NVector.DistanceSquared(snapshot.State.Position,berth)>4 ||
            !c.Missions.OwnsAccessWatch(c.Missions.ActiveStop) ||
            c.Docking.MissionDock is {} attempt && attempt.Source!=c.Missions.ActiveStop ||
            c.Missions.HeldWreck!=null || c.Wreck.Host!=null ||
            objective.PositionWorld is not {} target || objective.ConditionsMet || objective.AwaitingConfirmation ||
            c.Combat.Diverted || c.UncontrolledDescent || !snapshot.Model.CanControlDepth())return false;
        return TryMissionDock(helm,c,snapshot,objective,GameVector.Num(ConvertUnits.ToSimUnits(target)),ApproachController.WorkSiteSeparation(c,false),elapsed);
    }

    internal static void ResetMissionDock(Context c)
    {
        if(c.Docking.MissionDock?.Pair is {} pair && c.Docking.Alignment==pair)
        {
            c.Docking.SelectPair(null);
            c.ObstaclesCaptured=false;c.Smoother.Reset();
            c.Route.SetArrivalPoint(null);
        }
        c.Docking.SetSurvey(null);
    }

    private static bool StationarySite(Submarine host,Submarine vessel)=>
        !host.Removed && host!=vessel && host.Info.Type!=SubmarineType.Wreck && !AutopilotScope.Allows(host) &&
        (host.TeamID is CharacterTeamType.None or CharacterTeamType.FriendlyNPC || host.TeamID==vessel.TeamID) &&
        host.Velocity.LengthSquared()<=.05f*.05f && DockingAlignment.HasPhysics(host);

    private static bool SiteReady(Context c,Submarine vessel,Submarine host)=>
        StationarySite(host,vessel) && !c.Connected.Contains(host) && !host.IsAboveLevel;

    private static bool CurrentMissionPair(Steering helm,Context c,DockingAlignment pair)=>
        PrototypeRuntime.MissionSelected(helm) && Mod.Settings.Options.MissionDocking==MissionDockingMode.WhenPossible &&
        c.Docking.MissionDock is {Source:{Present:true} source,Pair:{} current} && current==pair &&
        source==c.Missions.ActiveStop && c.Missions.Current is {} objective && objective.Id==c.ObjectiveId &&
        helm.ControlledSub is {} vessel && pair.Target.Item.Submarine is {} host &&
        MissionPortWatch.Restriction(helm,SiteReady(c,vessel,host))==null &&
        MissionAccess.DockingHost(objective,vessel)==host && MissionPortWatch.UniqueCommand(helm,pair.Own);

    internal static bool TryMissionDock(Steering helm,Context c,PhysicsSnapshot snapshot,MissionObjective objective,
        NVector destination,float radius,float dt)
    {
        if(c.Missions.DockReleased || Mod.Settings.Options.MissionDocking!=MissionDockingMode.WhenPossible ||
            objective.IsCombat || objective.Unsupported || objective.IsDelivery)return false;
        var vessel=helm.ControlledSub!;
        var position=snapshot.State.Position;
        if(c.Docking.MissionDock is {Exhausted:true} previous)
        {
            if(!WatchingMissionDock(c) || c.Combat.Diverted || !c.ObstaclesComplete ||
                NVector.Distance(position,destination)>radius+35)return false;
            bool closer=previous.RetryWithin>0 && NVector.Distance(position,destination)<=previous.RetryWithin;
            bool atBerth=c.Missions.CrewBerth.HasValue && previous.BlockedFrom is {} origin &&
                NVector.DistanceSquared(position,origin)>4;
            if(!closer && !atBerth && previous.Ice?.Blocks(c.Hull)!=false &&
                (previous.Ports is not {} watch || !watch.PortOpened(helm,SiteReady(c,vessel,watch.Site))))return false;
            c.Docking.SetSurvey(null);
        }
        if(c.Docking.MissionDock==null)
        {
            if(c.Combat.Diverted || !c.ObstaclesComplete ||
                NVector.Distance(position,destination)>radius+35)return false;
            c.Docking.SetSurvey(new(){Source=c.Missions.ActiveStop});
            if(MissionAccess.DockingHost(objective,vessel) is {} site)
            {
                var survey=c.Docking.MissionDock!;
                bool ready=SiteReady(c,vessel,site);
                survey.Rejection=MissionPortWatch.Restriction(helm,ready);
                if(survey.Rejection==null)
                {
                    survey.Candidates=DockingAlignment.Candidates(helm,vessel,site);
                    if(survey.Candidates.Count==0)survey.Rejection="no compatible free port";
                }
                if(survey.Rejection!=null)survey.ReviewPorts(helm,site,ready);
            }
        }
        var attempt=c.Docking.MissionDock!;
        if(attempt.Pair==null)
        {
            if(attempt.Candidates==null || !attempt.Candidates.TryDequeue(out var pair))
            {
                attempt.NoOpening(NVector.Distance(position,destination),radius);
                return false;
            }
            // Test one opening per update while continuing the ordinary approach.
            // There is no station bypass or second global search for an optional berth.
            attempt.Pair=pair;
            c.Docking.SelectPair(pair);
            if(pair.Valid)pair.TrackPort();
            bool controlled=CurrentMissionPair(helm,c,pair) && DockingAccess.Controlled(helm,pair.Own,pair.Target);
            if(controlled)attempt.Ports?.Surveyed(pair);
            else attempt.Rejection="port control unavailable or ambiguous";
            if(!controlled || !OpenMissionCorridor(helm,c,snapshot,pair,attempt) ||
                c.Missions.CrewBerth.HasValue && !c.Missions.TryResumeAccess(c.Missions.CrewOutside(vessel)>0,opening:true))
            {
                attempt.Pair=null;
                c.Docking.SelectPair(null);
                if(attempt.Candidates.Count==0)
                {
                    if(pair.Target.Item.Submarine is {Removed:false} host)
                        attempt.ReviewPorts(helm,host,SiteReady(c,vessel,host));
                    attempt.NoOpening(NVector.Distance(position,destination),radius);
                }
                c.ObstaclesCaptured=false;
                return false;
            }
            attempt.BeginAlignment();
            StationController.BeginBerthing(c);
            c.LastPlannerMode=null;c.Navigation.Reset();c.Planner.Reset();c.Smoother.Reset();
        }
        var active=attempt.Pair;
        if(CurrentMissionPair(helm,c,active) && DockingAccess.Controlled(helm,active.Own,active.Target))
        {
            active.TrackPort();
            AlignPorts(helm,c,snapshot,active,dt);
            var pose=active.WaitingPose??active.ClosingPose??active.Geometry;
            bool waiting=c.Docking.DockReady && !active.HoldForClearance && DockingAccess.Ready(helm,active.Own,active.Target);
            if(c.Docking.Alignment==active && !active.Transiting && !attempt.Progress.Abandon(
                NVector.Distance(position,pose.Goal(active.Closing)),active.Closing,waiting,
                active.TransitBlocked || active.HoldForClearance,dt))
            {
                c.MissionMotion="СОВМЕЩЕНИЕ СТЫКОВОЧНЫХ ПОРТОВ";
                return true;
            }
        }
        // A new obstruction or loss of the port may interrupt a valid approach.
        // Never repeat an abandoned alignment just because its timer expired.
        var fallback=attempt.Interrupted();
        if(active.Target.Item.Submarine is {Removed:false} hostSite)
            fallback.ReviewPorts(helm,hostSite,SiteReady(c,vessel,hostSite));
        if(c.Docking.Alignment==active && CurrentMissionPair(helm,c,active) &&
            DockingAccess.Controlled(helm,active.Own,active.Target))
        {
            OpenMissionCorridor(helm,c,snapshot,active,fallback);
            fallback.BlockedFrom=null;
        }
        ResetMissionDock(c);
        c.Docking.SetSurvey(fallback);
        c.Route.ResetGeometry();
        StationController.ResumeApproach(c);
        c.Planner.Reset();c.Navigation.Reset();
        c.Demand.WithdrawAlignment();
        MotionController.KeepPosition(helm,c,snapshot,position);
        c.IceRoute=NVector.Zero;c.UntilPlan=0;
        c.Detail="Mission berth released; resuming local approach";
        return true;
    }

    private static bool OpenMissionCorridor(Steering helm,Context c,PhysicsSnapshot snapshot,DockingAlignment pair,MissionBerthing attempt)
    {
        var p=snapshot.State.Position;
        var g=pair.Geometry;
        if(!WorldSurvey.CollectObstacles(c,helm.ControlledSub!,snapshot.State,snapshot.Model))
        {attempt.Rejection="incomplete corridor survey";return false;}
        NVector[][]? own=null;
        // The staging leg is also the exit. Static swept-hull clearance is
        // reciprocal. Dynamic threats are checked again by AlignPorts each tick.
        bool near=g.InRange(p) && DockingAccess.Ready(helm,pair.Own,pair.Target);
        float gap=ConvertUnits.ToSimUnits(pair.Own.DockedDistance*pair.Own.Item.Scale);
        var locked=g.LockedPosition(gap);
        var ice=WorldSurvey.CaptureIceGeometry(c,snapshot);
        bool Survey(List<ObstacleEdge> scene,out DockingGeometry result,out bool blockedApproach)
        {
            attempt.Contact=null;
            bool ToPort(NVector a,NVector b)=>CheckDockCorridor(c,pair,ref own,a,b,true,b==locked,scene);
            blockedApproach=false;
            if(!g.TryMissionPose(gap,ToPort,out result))return false;
            blockedApproach=!CheckDockCorridor(c,pair,ref own,p,g.Staging,near,false,scene) || near && !ToPort(p,locked);
            return !blockedApproach;
        }
        if(!Survey(ApproachController.MissionApproachEdges(c.Edges,ice),out var pose,out bool approach))
        {
            // Prove the whole path including the centred lock against real
            // fixtures and all permanent obstacles before reporting any ice.
            if(!ice.Overflow && ice.IceEdges.Count>0 && attempt.Ice==null)
            {
                var terrain=c.Edges.Where(e=>e.DockingFixture || e.ShipOnly || e.QueryBoundary ||
                    !ice.IceEdges.Contains((e.A,e.B)) && !ice.IceEdges.Contains((e.B,e.A))).ToList();
                if(Survey(terrain,out var open,out approach))
                {
                    NVector[] route=near?[g.Staging,open.Final,locked,p]:[g.Staging,open.Final,locked];
                    for(int i=0;i<ice.CorridorBodies.Length;i++)
                    {
                        if(!ApproachController.CutsApproachRoute(c.Hull,p,route,ice.CorridorBodies[i].Edges,.01f))continue;
                        attempt.Ice=new(ice.Walls[i],p,route);
                        approach=true;
                        break;
                    }
                }
            }
            bool outsideIceSurvey=Math.Max(NVector.Distance(p,g.Staging),NVector.Distance(p,locked))+
                c.Hull.Max(v=>v.Length())>ice.Radius;
            if((approach || outsideIceSurvey) && !c.Missions.CrewBerth.HasValue)attempt.BlockedFrom=p;
            attempt.Rejection=attempt.Ice!=null?"ice in corridor":
                (approach?"staging leg obstructed":"closing or lock obstructed")+attempt.Contact;
            return false;
        }
        pair.Transiting=false;
        pair.ClosingPose=pose;
        if(near){pair.WaitingPose=pose.WaitingAt(p);pair.Closing=true;}
        return true;
    }

    // Only the native, reciprocal port link is evidence of arrival. Remain in
    // mission mode so completion and the operator's next choice stay available.
    // Never toggle the player's other ports or cast off a working crew.
    internal static void RememberMissionAttachment(Context c)
    {
        if(c.Docking.MissionAttachment==null && c.Docking.MissionDock?.Pair is {Own.Docked:true} pair &&
            pair.Own.DockingTarget==pair.Target && pair.Target.DockingTarget==pair.Own)
        {
            c.Docking.Attach(pair,c.Docking.MissionDock!.Source);
            ResetMissionDock(c);
            PrototypeRuntime.InvalidateMotion(c);
            c.ControlProblem="";c.SonarProblem=SonarNavigationProblem.None;
            StationController.InvalidateStand(c);
            c.MissionMotion="СОВМЕЩЕНИЕ СТЫКОВОЧНЫХ ПОРТОВ";
            c.UntilPlan=0;
        }
    }

    private static bool Disconnected(DockingAlignment link) =>
        !link.Own.Docked || link.Own.Item.Removed || link.Target.Item.Removed ||
        link.Own.DockingTarget!=link.Target || link.Target.DockingTarget!=link.Own;

    // A native undock during manual steering may only become visible when the
    // operator gives the next order. The older break must not veto that order.
    internal static void OnExplicitOrder(Context c)
    {
        if(!c.Missions.HasQueuedChoice && c.Docking.MissionAttachment is {} link && Disconnected(link))
        {
            c.Docking.Detach();
            c.Missions.ReleaseDockedBerth();
        }
    }

    internal static bool HoldMissionAttachment(Steering helm,Context c,Submarine vessel,bool missionMode,float dt)
    {
        RememberMissionAttachment(c);
        if(c.Docking.MissionAttachment is not {} link)return false;
        if(Disconnected(link))
        {
            bool sameSite=c.AtSelectedSite;
            // This is a decision about the attached mission, not a failed
            // approach. A route reset or a background task must not undo it.
            if(c.Docking.AttachedMission is {} source)c.Missions.RememberUndock(source);
            c.Docking.Detach();
            c.Missions.ReleaseDockedBerth();
            PrototypeRuntime.ResetNavigation(c);
            if(missionMode && sameSite && c.Missions.Current is {} previous)
                MissionOperations.RestoreSite(c,previous);
            return false;
        }
        if(!link.Own.IsLocked && !link.Target.IsLocked)return true;
        if(!c.Docking.MissionSecured || c.MissionAnchor==null)
        {
            c.Docking.MarkSecured();
            StationController.SecuredAt(c,GameVector.Num(ConvertUnits.ToSimUnits(vessel.WorldPosition)));
        }
        c.UntilPlan-=dt;
        if(c.UntilPlan<=0)
        {
            c.UntilPlan=.2f;
            if(missionMode)
            {
                var objective=c.Missions.Update(helm,vessel);
                if(MissionOperations.TryFinalPassage(helm,c))return true;
                if(objective?.ConditionsMet==true)MissionOperations.UpdateMissionDeparture(helm,c,vessel);
                else
                {
                    c.Missions.Departure.Reset();
                    c.MissionMotion="Удержание у сигнала задания";
                }
            }
            if(PrototypeDiagnostics.Due(helm))
                PrototypeDiagnostics.Sample(helm,"Autopilot+",0,0,$"Mission dock confirmed; ports={link.Own.Item.ID}/{link.Target.Item.ID}",c.Threats);
        }
        return true;
    }
}
