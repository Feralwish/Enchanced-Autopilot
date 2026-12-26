using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class DockingController
{
    private static readonly ConditionalWeakTable<DockingAlignment,ArrivalReview> arrivalReviews=new();

    // A speculative selection is never published until both the cruise
    // corridor and the actual station fixtures allow the same approach.
    internal static bool TryForwardArrival(Steering helm, Context c, PhysicsSnapshot snapshot, NVector waypoint)
    {
        if (c.Return!=null || c.MissionMode==true || c.Director.Order!=NavigationOrder.Passage ||
            c.Director.Phase!=NavigationPhase.Transit || c.Docking.DockingInProgress ||
            c.Combat.Mode!=EncounterMode.Route || c.Threats.Count!=0 || c.Ice.Count!=0 ||
            !string.IsNullOrEmpty(c.IceMotion) || c.IntentionalWait || !snapshot.State.IsFinite ||
            helm.ControlledSub is not {} vessel || Level.Loaded?.EndOutpost is not {} host ||
            host.Velocity.LengthSquared()!=0 || !snapshot.Model.CanControlDepth()) return false;
        var start=snapshot.State.Position;
        if (!c.Docking.BeginSearch(Timing.TotalTime)) return false;
        var pair=DockingAlignment.Select(helm,vessel);
        if (pair==null || !pair.CaptureBounds() || !DockingAccess.Controlled(helm,pair.Own,pair.Target)) return false;
        var geometry=pair.Geometry;
        if (!DockingTransit.AtGate(c.Hull,pair.StationMin,pair.StationMax,geometry,start,snapshot.State.Velocity))
            return false;
        var stage=geometry.Staging;
        // The long-range route preview ends at handoff. Both legs must still
        // fit the shorter docking survey, including the vessel footprint.
        float radius=c.Hull.Max(p=>p.Length());
        float reach=GeometrySweep.SurveyRadius(snapshot.State.Velocity.Length(),radius)-radius-1;
        if (NVector.Distance(start,stage)>reach || NVector.Distance(start,geometry.Final)>reach) return false;
        if (!OutpostHandoff.ContinuesForward(start,snapshot.State.Velocity,waypoint,stage,c.Hull,
            CollectionsMarshal.AsSpan(c.Edges),geometry.Final)) return false;
        NVector[][]? own=null;
        if (!DockCorridorClear(c,pair,ref own,start,stage,false,false) ||
            !geometry.TryClosingPose(end=>DockCorridorClear(c,pair,ref own,stage,end,true,false),out _)) return false;
        c.Docking.SelectArrival(pair,Timing.TotalTime);
        return true;
    }

    private static void ReviewOutpostBypass(Steering helm,Context c,PhysicsSnapshot snapshot,
        DockingAlignment pair,bool priorBlocked)
    {
        if(c.Return!=null || c.Director.Order!=NavigationOrder.Passage || c.Director.Phase!=NavigationPhase.Transit ||
            c.Hull.Length<3 || !c.ObstaclesComplete ||
            c.MissionMode==true || c.Docking.MissionDock!=null ||
            c.Docking.MissionAttachment!=null || helm.ControlledSub is not {} vessel ||
            !Submarine.MainSubs.Contains(vessel) || Level.Loaded?.EndOutpost is not {} host ||
            pair.Target.Item.Submarine!=host || !ReferenceEquals(c.Docking.Alignment,pair))return;
        var now=Timing.TotalTime;
        var review=arrivalReviews.GetValue(pair,static _=>new());
        var start=snapshot.State.Position;
        bool eligible=!pair.Committed && !pair.Closing && pair.WaitingPose==null && pair.ClosingPose==null &&
            !pair.Geometry.ShouldCommit(start,false) && snapshot.State.IsFinite &&
            !c.IntentionalWait && !c.Missions.CrewBerth.HasValue &&
            c.Combat.Mode==EncounterMode.Route && c.Threats.Count==0 && c.Ice.Count==0 &&
            string.IsNullOrEmpty(c.IceMotion) && host.Velocity.LengthSquared()==0;
        if(!review.Due(now,priorBlocked,eligible) || !snapshot.Model.CanControlDepth())return;

        var edges=CollectionsMarshal.AsSpan(c.Edges);
        var min=pair.StationMin;
        var max=pair.StationMax;
        if(!review.ObserveScene(edges,start,min,max,c.HullGeometry.Revision))return;
        var gate=DockingTransit.Envelope(c.Hull,min,max,pair.Geometry).Gate;
        if(!GeometrySweep.Finite(gate))return;
        var other=review.Next(DockingAlignment.Candidates(helm,vessel,host),pair);
        // The cruise speed limit may be stale at arrival. Check the actual
        // return queue. Braking also clears the last ice decision, and a
        // floating wall can be stationary at a turn in its trajectory.
        if(other==null || CarrierCoordination.First(vessel,now)!=null || c.Missions.CrewOutside(vessel)>0)return;
        var ice=WorldSurvey.CaptureIceGeometry(c,snapshot);
        if(ice.Overflow || ice.Bodies.Length!=0)return;
        review.Record(other,now);
        if(!FixedGateObstruction(c,gate))return;
        NVector[][]? own=null;
        bool Clear(NVector a,NVector b,bool closing,bool joint)=>
            DockCorridorClear(c,other,ref own,a,b,closing,joint);
        float gap=ConvertUnits.ToSimUnits(other.Own.DockedDistance*other.Own.Item.Scale);
        if(!ArrivalReview.Opening(other.Transit,c.Hull,min,max,other.Geometry,start,edges,gap,Clear) ||
            !DockingAccess.Controlled(helm,other.Own,other.Target))return;
        // Only one change per approach. Losing the new pair to another
        // vessel invokes the normal fresh selection and occupancy checks.
        arrivalReviews.GetValue(other,static _=>new()).Replaced=true;
        c.Docking.SelectArrival(other,now);
        c.IceRoute=default;
        c.Detail=$"Dock transit: fixed terrain at gate; ports {pair.Own.Item.ID}/{pair.Target.Item.ID} -> {other.Own.Item.ID}/{other.Target.Item.ID}";
    }

    private static bool FixedGateObstruction(Context c,NVector gate)
    {
        // Zero velocity alone also matches ice or a parked submarine. Only
        // world terrain observed in this very survey can disqualify a gate.
        foreach(var cell in c.CapturedCells)
        {
            if(cell.CellType==Voronoi2.CellType.Removed || cell.IsDestructible ||
                cell.Body is not { Enabled:true,BodyType:BodyType.Static } body ||
                body.CollisionCategories==FarseerPhysics.Dynamics.Category.None)continue;
            foreach(var edge in NativeTerrainCache.Capture(cell))
                if(edge.Velocity==NVector.Zero && GeometrySweep.Intersects(c.Hull,gate,gate,edge,0,0,0) &&
                    c.Edges.Contains(edge))return true;
        }
        return false;
    }
}
