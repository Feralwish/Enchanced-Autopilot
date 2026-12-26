using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class ApproachController
{
    internal sealed class WreckApproach
    {
        internal Submarine? Host;
        internal NVector Signal;
        internal NVector[]? CheckedHull;
        internal float Radius;
        internal NVector? Anchor;
        internal float? DriftX;
        internal void Reset(){Host=null;CheckedHull=null;Radius=0;Anchor=null;DriftX=null;}
    }

    // Only the selected structure determines the policy. Never query occupants
    // or infection, and never treat an unrelated wreck along a route as a stop.
    private static Submarine? WreckForObjective(Context c,Submarine vessel,MissionObjective objective)
    {
        if(c.Missions.HeldWreck is {} held)return held.Host.Removed?null:held.Host;
        if(objective.IsCombat || objective.IsDelivery || objective.PositionWorld is not {} signal)return null;
        var host=MissionAccess.DockingHost(objective,vessel) ?? Hull.FindHull(signal)?.Submarine;
        return host is {Removed:false,Info.Type:SubmarineType.Wreck} ? host : null;
    }

    internal static bool ApplyWreckStandoff(Context c,Submarine vessel,MissionObjective objective,NVector destination,ref float radius)
    {
        var guard=c.Wreck;
        var host=WreckForObjective(c,vessel,objective);
        if(host!=null)
        {
            float extent;
            var origin=GameVector.Num(ConvertUnits.ToSimUnits(host.WorldPosition));
            if(VesselHullGeometry.HasHull(host))
            {
                float squared=0;
                foreach(var vertex in host.HullVertices)
                    squared=Math.Max(squared,NVector.DistanceSquared(destination,VesselHullGeometry.WorldVertex(host,origin,vertex)));
                extent=MathF.Sqrt(squared);
            }
            else
            {
                var box=host.Borders;
                extent=NVector.Distance(origin,destination)+ConvertUnits.ToSimUnits(new NVector(box.Width,box.Height).Length());
            }
            radius=WreckClearance.Radius(c.Hull,extent,radius);
        }
        if(host!=guard.Host || host!=null && Math.Abs(radius-guard.Radius)>2)
        {
            guard.Reset();
            guard.Host=host;guard.Radius=radius;
            EndMissionIce(c);c.Standby.Reset();DockingController.ResetMissionDock(c);
            c.Route.ResetGeometry();c.Route.Progress.Available();
            c.MissionNodes=null;c.MissionPathGoal=null;StationController.SetAnchor(c,null);
            c.MissionApproachAttempted=c.MissionApproachUnavailable=c.MissionKeepDistance=false;
            c.ApproachSearch.Reset();c.Navigation.Reset();c.Planner.Reset();
            StationController.Unsettle(c,resetMotion:true);
        }
        guard.CheckedHull=c.Hull;
        guard.Signal=destination;
        if(host!=null)guard.Radius=radius;
        return host!=null;
    }

    // The global route already stops outside the enlarged radius. Correct an
    // overrun, a detour across that radius, or a start inside it before arrival
    // can latch an unsafe working position.
    internal static bool TryHoldOffWreck(Steering terminal,Context c,PhysicsSnapshot snapshot,
        MissionObjective objective,NVector destination,bool complete)
    {
        var guard=c.Wreck;
        var position=snapshot.State.Position;
        var radial=position-destination;
        float distance=radial.Length();
        bool recovering=guard.DriftX.HasValue;
        var exit=WreckClearance.DriftExit(snapshot,destination,guard.Radius,guard.DriftX);
        bool evacuating=exit.HasValue && c.Missions.CrewOutside(terminal.ControlledSub!)==0;
        bool displaced=c.Missions.CrewBerth is {} saved &&
            !WreckClearance.CanReturn(position,saved,destination,guard.Radius);
        if(c.Missions.CrewBerth.HasValue && !evacuating && !displaced)return false;
        if(!displaced && !recovering && !exit.HasValue && guard.Anchor==null &&
            !WreckClearance.Closing(snapshot,destination,guard.Radius))return false;
        if(!complete)
        {
            MotionController.KeepPosition(terminal,c,snapshot,position);
            c.MissionMotion="Торможение перед препятствием";
            return true;
        }
        if(displaced && c.Missions.CrewOutside(terminal.ControlledSub!)!=0)
        {
            var wait=WreckClearance.DiverHold(position,guard.Anchor,destination,guard.Radius);
            if(WorldSurvey.ClearSweep(c,position,wait) && WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,wait))
                guard.Anchor=wait;
            else guard.Anchor=null;
            // The navigation record retains the original crew berth. Limit
            // corrections at this temporary stop to the holding speed.
            c.HoldingSettled=true;
            StationController.Unsettle(c,resetMotion:false);
            MotionController.KeepPosition(terminal,c,snapshot,guard.Anchor ?? position);
            c.MissionMotion=NavigationStatus.WreckHold;
            c.Detail="Wreck: holding on the safe side while crew outside";
            return true;
        }
        if(evacuating && exit is {} x)
        {
            var brake=PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State);
            bool CanMove(float end)
            {
                var goal=new NVector(end,position.Y);
                while(!WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,goal))
                {
                    if(Math.Abs(goal.X-position.X)<2)return false;
                    goal=NVector.Lerp(position,goal,.5f);
                }
                StationController.Unsettle(c,resetMotion:true);
                MotionController.KeepPosition(terminal,c,snapshot,goal);
                var cmd=c.Demand.Value;
                return cmd!=brake && WreckClearance.ClearDrift(snapshot,c.Hull,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),cmd,complete);
            }
            if(WreckClearance.SelectSide(position.X,destination.X,x,guard.DriftX,CanMove) is {} safeX)
            {
                guard.DriftX=safeX;
                // Commit only after the lateral move and braking tail passed.
                // A different mission may have a berth saved during interruption.
                c.Missions.ReleaseUnsafeBerth();
            }
            else c.Demand.Offer(DemandSource.Safety,brake);
            // Do not smooth the checked command or commit an evacuation point
            // as a berth. Reacquire from the new position after recovery.
            c.LastPlannerMode=PlannerMode.Brake;
            c.MissionMotion="ОБХОД ПРЕПЯТСТВИЯ";
            c.Detail="Wreck: arresting drift during loss of buoyancy";
            c.IceRoute=NVector.Zero;
            return true;
        }
        if(recovering)
        {
            guard.DriftX=null;guard.Anchor=null;StationController.SetAnchor(c,null);
            StationController.Unsettle(c,resetMotion:true);
        }
        if(guard.Anchor is {} old && (!WreckClearance.CanReturn(position,old,destination,guard.Radius) ||
            !WorldSurvey.ClearSweep(c,position,old)))guard.Anchor=null;
        if(guard.Anchor==null)
        {
            var outward=distance>.01f?radial/distance:NVector.UnitY;
            float delta=WreckClearance.StopRadius(guard.Radius)-distance;
            var stop=position+outward*delta;
            bool Safe(NVector p)=>RouteProgressCursor.CanFinish(position,p,NVector.Distance(position,p)+1,
                c.Hull,System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),complete,false) &&
                WorldSurvey.OutsideCaves(Level.Loaded!,c.Hull,p);
            if(Safe(stop))guard.Anchor=stop;
            else if(distance>=guard.Radius && Safe(position))guard.Anchor=position;
            else
            {
                // Back out in short checked legs when there is no clear radial
                // path. Re-evaluate the changing corridor on the next update.
                var next=position;
                for(float step=Math.Min(20,delta);step>=.5f && next==position;step*=.5f)
                    for(int i=0;i<=10;i++)
                    {
                        float angle=((i+1)/2)*(i%2==0?1:-1)*MathF.PI/12;
                        var p=position+NVector.Transform(outward,System.Numerics.Matrix3x2.CreateRotation(angle))*step;
                        if(Safe(p)){next=p;break;}
                    }
                MotionController.KeepPosition(terminal,c,snapshot,next);
                c.MissionMotion="ОБХОД ПРЕПЯТСТВИЯ";
                c.Detail="Wreck: recovering safe clearance";
                return true;
            }
        }
        var berth=guard.Anchor.Value;
        if(displaced)
        {
            // Replace only after finding a checked stop on this side. Never
            // leave a frame with no crew berth or begin a new global survey.
            c.Missions.ReleaseUnsafeBerth();
            c.Missions.HoldForCrew(berth,wreck:new(guard.Host!,destination));
            StationController.Unsettle(c,resetMotion:true);
        }
        StationController.SetAnchor(c,berth);
        c.MissionApproachDetail="Wreck: stand off from outer hull";
        StationController.HoldAtMission(terminal,c,snapshot,objective,berth);
        return true;
    }
}
