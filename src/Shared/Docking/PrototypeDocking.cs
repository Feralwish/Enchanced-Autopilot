using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;
internal static partial class DockingController
{
    internal static void SetCarrierAlignment(Context c,DockingAlignment? pair)
    {
        c.Docking.RevokeClearance();
        c.Docking.SelectPair(pair);
        c.ObstaclesCaptured=false;
    }

    internal static int? TacticalDockPair(Steering helm)
    {
        if (!TacticalBridge.IsTactical(helm) || !AutopilotScope.Allows(helm) || helm.ControlledSub is not {} vessel)
            return null;
#if CLIENT
        if (helm.DisableControls) return null;
        if (GameMain.Client != null) return PrototypeNetwork.ReadTactical(helm)?.DockPair;
#endif
        if (!TacticalBridge.Powered(helm.Item)) return null;
        var approach = PrototypeRuntime.Selected(helm) && PrototypeRuntime.TryContext(vessel, out var context) && context.Owner == helm
            ? context.Docking.Alignment : null;
        int? pair = null;
        float best = float.PositiveInfinity;
        foreach (var own in DockingAccess.Sources(helm))
        {
            if (own.Item.Submarine != vessel || !DockingAccess.Free(own) || (approach != null && own != approach.Own))
                continue;
            if (DockingAccess.ManualTarget(helm,own) is not {} target || (approach != null && target != approach.Target))
                continue;
            float distance = Microsoft.Xna.Framework.Vector2.DistanceSquared(own.Item.WorldPosition, target.Item.WorldPosition);
            if (distance >= best) continue;
            pair = ((int)own.Item.ID << 16) | target.Item.ID;
            best = distance;
        }
        return pair;

    }

    internal static void RequestTacticalDock(Steering helm, int pair)
    {
#if CLIENT
        if (GameMain.Client != null) { PrototypeNetwork.RequestTacticalDock(helm, pair); return; }
#endif
        ApplyTacticalDock(helm, pair);
    }

    internal static void ApplyTacticalDock(Steering helm, int pair)
    {
        if (!PrototypeRuntime.IsAuthority || !TacticalBridge.IsTactical(helm) || !AutopilotScope.Recheck(helm)) return;
        TacticalSonarModes.RefreshDockingSources(helm, force: true);
        // Recheck the intended pair at execution. If the automatic timer, a second
        // operator, or rewiring took effect first, this request has no side effects.
        if (TacticalDockPair(helm) != pair) return;
        var own = (Entity.FindEntityByID((ushort)((uint)pair >> 16)) as Item)?.GetComponent<DockingPort>();
        var target = (Entity.FindEntityByID((ushort)pair) as Item)?.GetComponent<DockingPort>();
        if (own != null && target != null && DockingAccess.ManualTarget(helm,own)==target) own.Dock(target);
    }

    internal static DockingMode EffectiveMode(Context? c)
        =>c!=null && !Api.V1.Available(c,"auto-docking")?DockingMode.Manual:Mod.Settings.Options.Docking;

    internal static void UpdateAutomaticDocking(Barotrauma.Items.Components.Steering helm,Context c,PhysicsSnapshot snapshot,float dt)
    {
        var alignment=c.Docking.Alignment;var options=Mod.Settings.Options;
        long pair=alignment==null?0:((long)alignment.Own.Item.ID<<16)|alignment.Target.Item.ID;
        // Vertical drift is handled by port alignment and collision forecasts;
        // only horizontal drift is a separate docking speed gate.
        if(c.Docking.DockReady && (alignment==null || !DockingAlignment.HasPhysics(alignment.Target.Item.Submarine) ||
            c.Docking.MissionDock?.Pair==alignment && !CurrentMissionPair(helm,c,alignment) ||
            (c.Return is {} home && (home.Carrier!=AutopilotScope.Carrier(helm) ||
            alignment.Target.Item.Submarine!=home.Carrier || home.Pair!=alignment ||
            CarrierApproachPolicy.MustWait(snapshot.Model,GameVector.Num(home.Carrier.Velocity),false))) ||
            !DockingAccess.Ready(helm,alignment.Own,alignment.Target,refresh:true)))
            c.Docking.SetReadiness(false);
        if(c.Docking.DockReady && c.Return!=null)alignment!.TrackPort();
        bool ready=PrototypeRuntime.IsAuthority && PrototypeRuntime.Selected(helm) && helm.HasPower && c.Docking.DockReady && c.SonarProblem==SonarNavigationProblem.None &&
            !c.EmergencyStopped && c.ControlProblem.Length==0 && string.IsNullOrEmpty(c.IceMotion) &&
            c.Combat.Mode==EncounterMode.Route && alignment is {Transiting:false} &&
            (alignment.ClosingPose??alignment.Geometry).InRange(snapshot.State.Position) && Math.Abs(snapshot.State.Velocity.X-alignment.Geometry.PortVelocity.X)<.05f;
        if(!c.Docking.AdvanceTimer(EffectiveMode(c),options.DockingDelay,pair,ready,dt,
            clearToCouple:alignment?.HoldForClearance!=true))return;
        // Couple only this verified pair through the native server-authoritative API.
        // A toggle signal could accidentally undock another connected port.
        alignment!.Own.Dock(alignment.Target);
        RememberMissionAttachment(c);
        c.Docking.SetReadiness(false);
        c.Detail+="; automatic docking requested for verified port pair";
    }
    internal static void AlignPorts(Barotrauma.Items.Components.Steering helm,Context c,PhysicsSnapshot snapshot,DockingAlignment alignment,float dt)
    {
        c.Docking.SetReadiness(false);
        alignment.HoldForClearance=false;
        alignment.StagingAlternative=null;
        if(alignment.Attached)
        {
            if(PrototypeRuntime.MissionSelected(helm))
            {c.Demand.Offer(DemandSource.Safety,default);c.Detail="Docked: waiting for mission acknowledgement";return;}
            PrototypeRuntime.StopAtCurrent(helm,c,helm.ControlledSub!,"Docking completed: native holding",emergency:false);return;
        }
        if(alignment.Target.Item.Submarine!=(c.Docking.MissionDock?.Pair?.Target.Item.Submarine ?? c.Return?.Carrier ?? Level.Loaded?.EndOutpost) ||
            !DockingAccess.Controlled(helm,alignment.Own,alignment.Target))
        {
            c.Docking.LoseAlignment();
            c.Route.SetArrivalPoint(snapshot.State.Position);
            MotionController.KeepPosition(helm,c,snapshot,snapshot.State.Position);
            return;
        }
        var geometry=alignment.WaitingPose??alignment.ClosingPose??alignment.Geometry;
        NVector[][]? ownParts=null;
        if(!alignment.CaptureBounds())
        {
            c.ObstaclesComplete=false;c.Docking.RevokeClearance();
            alignment.TransitBlocked=true;c.Demand.Offer(DemandSource.Safety,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
            c.Detail="Dock transit unavailable: invalid station physics bounds";return;
        }
        bool priorBlocked=alignment.TransitBlocked;
        bool complete=WorldSurvey.CollectObstacles(c,helm.ControlledSub!,snapshot.State,snapshot.Model);
        string collectionReason=c.Detail;
        c.IceRoute=(alignment.Closing?geometry.Final:geometry.Staging)-snapshot.State.Position;
        alignment.TransitBlocked=false;
        if(alignment.WaitingPose!=null && (!complete ||
            !DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,geometry.Final,true)))
        {
            alignment.WaitingPose=null;alignment.WaitingTrim=0;
            geometry=alignment.ClosingPose??alignment.Geometry;
        }
        // A blocked final corridor returns to transit instead of braking forever
        // against the roof with Closing still latched.
        if(!alignment.Transiting && (!complete ||
            !DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,geometry.Goal(alignment.Closing),alignment.Closing)))
        {
            alignment.Transiting=true;alignment.Closing=false;alignment.ClosingTrim=0;alignment.ClosingPose=null;alignment.Transit.Reset();
            geometry=alignment.Geometry;
        }
        if(c.Return!=null && alignment.Transiting && complete)
        {
            if(geometry.InRange(snapshot.State.Position) && DockingAccess.Ready(helm,alignment.Own,alignment.Target) &&
                DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,snapshot.State.Position,true))
            {
                alignment.Transiting=false;
                alignment.Closing=true;
                alignment.WaitingPose=geometry=geometry.WaitingAt(snapshot.State.Position);
                alignment.Transit.Reset();
            }
            else if(!alignment.EntryChecked)
            {
                // Check the whole final leg against actual fixtures before sending
                // the craft around the carrier's bounding rectangle.
                var coupledGap=ConvertUnits.ToSimUnits(alignment.Own.DockedDistance*alignment.Own.Item.Scale);
                if(Timing.TotalTime<alignment.RetryEntryAt ||
                    !geometry.TryCarrierEntry(snapshot.State.Position,coupledGap,
                        (a,b)=>DockCorridorClear(c,alignment,ref ownParts,a,b,true),out var approach))
                {
                    if(Timing.TotalTime>=alignment.RetryEntryAt)alignment.RetryEntryAt=Timing.TotalTime+1;
                    alignment.TransitBlocked=true;
                    c.Demand.Offer(DemandSource.Safety,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
                    c.Detail="Carrier docking: no verified opening";
                    return;
                }
                alignment.EntryChecked=true;
                alignment.Geometry=geometry=approach;
                if(DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,approach.Staging,false))
                {
                    alignment.ClosingPose=approach;
                    alignment.Transiting=false;
                    alignment.Transit.Reset();
                }
            }
        }
        bool atGate=alignment.Transiting && DockingTransit.AtGate(c.Hull,alignment.StationMin,
            alignment.StationMax,geometry,snapshot.State.Position,snapshot.State.Velocity);
        if(atGate)
        {
            var stage=geometry.Staging;
            DockingGeometry pose=default;
            // Do not fly back to a nominal waypoint when the live approach
            // already fits. Validate the entire segment from the actual hull.
            bool direct=complete && geometry.CanClose(snapshot.State.Position,snapshot.State.Velocity) &&
                geometry.TryClosingPose(end=>DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,end,true),out pose);
            bool stagingClear=!direct && complete && DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,stage,false);
            if(direct || stagingClear && geometry.TryClosingPose(end=>DockCorridorClear(c,alignment,ref ownParts,stage,end,true),out pose))
            {
                alignment.Closing=direct;
                alignment.Transiting=false;alignment.Transit.Reset();
                alignment.ClosingPose=geometry=pose;
            }
            else if(DockingTransit.ReachedGate(c.Hull,alignment.StationMin,alignment.StationMax,geometry,snapshot.State.Position))
            {
                alignment.TransitAim=null;
                if(c.Return!=null)alignment.EntryChecked=false;
                alignment.TransitBlocked=true;
                c.Demand.Offer(DemandSource.Safety,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
                c.Detail=!complete?$"Dock transit: gate reached, geometry unavailable; {collectionReason}":
                    stagingClear?"Dock transit: gate reached, closing corridor blocked":"Dock transit: gate reached, staging corridor blocked";
                return;
            }
        }
        // Check the actual entrance first, including on the very first approach
        // frame. A port-facing side alone is no proof of a clear corridor.
        bool priority=alignment.Priority.Update(snapshot,geometry,alignment.Closing,alignment.Transiting,
            c.Hull,alignment.StationMin,alignment.StationMax,priorBlocked || !complete,dt);
        if(priority!=alignment.Committed)
        {
            alignment.Committed=priority;
            if(priority)
            {
                c.Combat.Reset();c.Planner.Reset();c.Weapons.Clear();
            }
            else
            {
                // Restore the wider motion bounds before allowing a diversion.
                complete=WorldSurvey.CollectObstacles(c,helm.ControlledSub!,snapshot.State,snapshot.Model);
                collectionReason=c.Detail;
            }
        }
        if(!alignment.Committed && (c.Threats.Count>0 || c.Combat.Mode!=EncounterMode.Route))
        {
            WeaponCapture.Capture(helm.ControlledSub!,c.Connected,c.Weapons);
            var intent=c.Combat.Update(snapshot.Model,snapshot.State,c.Hull,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Threats),
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Weapons),geometry.Staging-snapshot.State.Position,dt,budgetMilliseconds:1,
                authorizeBattle:c.Profiles.State.CanEngage);
            if(intent.Mode!=EncounterMode.Route)
            {
                alignment.Closing=false;alignment.ClosingTrim=0;alignment.WaitingPose=null;alignment.WaitingTrim=0;
                c.IceRoute=intent.Offset;
                var decision=complete?c.Planner.Plan(snapshot.Model,snapshot.State,c.Hull,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges),intent.Offset,dt,budgetMilliseconds:3,
                    threats:ContactSurvey.ForMotion(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Threats),
                        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.AllContacts)),
                    currents:System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Currents)):default;
                c.MotionBudgetLimited |= decision.BudgetLimited;
                c.Demand.Offer(DemandSource.Maneuver,complete?decision.Command:PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
                c.Detail=$"Dock approach combat={intent.Mode}; enemy={intent.TargetId}; gun={intent.GunId}; motion={intent.Offset}; contact={c.Combat.ContactRisk}; geometry={complete}; reason={collectionReason}";
                return;
            }
            c.Planner.Reset();
        }
        NVector aim;
        if(alignment.Transiting)
        {
            // The four artificial query boundaries remain mandatory for actual
            // motion forecasts, but are not physical walls in the station graph.
            // Distant bypass legs are provisional and rechecked as the ship moves.
            var knownEdges=System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges);
            if(complete && knownEdges.Length>=4)knownEdges=knownEdges[..^4];
            if(!complete || !alignment.Transit.TryAim(c.Hull,alignment.StationMin,alignment.StationMax,geometry,snapshot.State.Position,
                knownEdges,out aim))
            {
                alignment.TransitAim=null;alignment.Transit.Reset();c.ObstaclesCaptured=false;
                if(c.Return!=null && complete)
                {
                    // A moving berth can carry the previously verified gate into the seabed.
                    alignment.EntryChecked=false;
                    alignment.RetryEntryAt=Timing.TotalTime+.5;
                }
                alignment.TransitBlocked=true;c.Demand.Offer(DemandSource.Safety,PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State));
                c.Detail="Dock transit: no verified station bypass";
                if(complete)ReviewOutpostBypass(helm,c,snapshot,alignment,priorBlocked);
                return;
            }
            var leg=aim-snapshot.State.Position;
            if(leg.LengthSquared()>400)aim=snapshot.State.Position+NVector.Normalize(leg)*20;
        }
        else
        {
            if(!atGate && !alignment.Closing && complete && geometry.CanBeginClosing(snapshot) &&
                DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,geometry.Final,true))alignment.Closing=true;
            if(alignment.Closing && alignment.WaitingPose==null && complete && geometry.InRange(snapshot.State.Position) &&
                Math.Abs(snapshot.State.Velocity.X-geometry.PortVelocity.X)<.05f && Math.Abs(snapshot.State.Velocity.Y-geometry.PortVelocity.Y)<.08f)
            {
                var waiting=geometry.WaitingAt(snapshot.State.Position);
                if(DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,waiting.Final,true))
                {
                    alignment.WaitingTrim=geometry.Command(snapshot.Model,snapshot.State,true,alignment.ClosingTrim).Y-
                        geometry.Command(snapshot.Model,snapshot.State,true).Y;
                    alignment.WaitingPose=geometry=waiting;
                }
            }
            aim=geometry.Goal(alignment.Closing);
        }
        alignment.TransitAim=aim;c.IceRoute=aim-snapshot.State.Position;
        alignment.StagingLimitX=alignment.Transiting || alignment.Closing || !complete ?
            float.PositiveInfinity : DockingGeometry.StageLimit(snapshot.Model,aim.X-snapshot.State.Position.X,
                alignment.StagingLimitX,dt);
        geometry=geometry with {StagingLimitX=alignment.StagingLimitX};
        // The bypass command differs from the former straight staging command.
        // Refresh the fixture broad phase before forecasting that actual leg.
        c.ObstaclesCaptured=false;complete=WorldSurvey.CollectObstacles(c,helm.ControlledSub!,snapshot.State,snapshot.Model);
        if(!complete){alignment.TransitAim=null;alignment.Transit.Reset();c.ObstaclesCaptured=false;}
        bool closing=!alignment.Transiting && alignment.Closing;
        bool holding=closing && alignment.WaitingPose!=null;
        float trim=complete && snapshot.Model.CanPredict && closing?
            holding?geometry.UpdateWaitingTrim(snapshot.State,alignment.WaitingTrim,dt):
                geometry.UpdateClosingTrim(snapshot.State,alignment.ClosingTrim,dt):0;
        NVector Command(PhysicsState state,float correction,float seconds=0)
        {
            var pose=geometry.After(seconds);
            if(alignment.Transiting)return DockingGeometry.CommandTo(snapshot.Model,state,aim,geometry.PortVelocity);
            return holding?pose.WaitingCommand(snapshot.Model,state,correction):
                pose.Command(snapshot.Model,state,closing,correction);
        }
        var index=GeometryIndex.Get(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges));
        bool movingConflict=false;
        bool Clear(NVector from,NVector to,float start,float duration)
        {
            foreach(var edge in index.Query(c.Hull,from,to,start,duration,.01f))
            {
                // Moving contacts have their own live forecasts. Lateral stopping room
                // beyond the immediate manoeuvre is checked against fixed geometry.
                if(start>=3 && edge.Velocity.LengthSquared()>.000001f)continue;
                if(DockMotionSafe(c,alignment,ref ownParts,from,to,edge,start,duration,closing))continue;
                movingConflict|=!edge.DockingFixture && edge.Velocity.LengthSquared()>=.000001f;
                return false;
            }
            return true;
        }
        bool brakeAcross=false,brakeNormal=false;
        if(closing || !complete || !snapshot.Model.CanPredict)alignment.Passage=default;
        string? Forecast(float correction)
        {
            if(!closing)
            {
                var conflict=alignment.Passage.Select(geometry,snapshot,aim,Clear,Timing.TotalTime,
                    !alignment.Transiting,out brakeAcross,out brakeNormal,()=>movingConflict);
                if(alignment.Transiting && movingConflict)alignment.Transit.TrafficConflict(Timing.TotalTime);
                return conflict is {} time?$"Collision forecast at {time:0.00}s":null;
            }
            var predicted=snapshot.State;
            for(int i=0;i<12;i++)
            {
                var next=PhysicsPredictor.Step(snapshot.Model,predicted,Command(predicted,correction,i*.25f),.25f);
                if(!next.IsFinite)return "Invalid forecast";
                if(!Clear(predicted.Position,next.Position,i*.25f,.25f))return $"Collision forecast at {i*.25f:0.00}s";
                predicted=next;
            }
            return null;
        }
        string? reason=!complete?collectionReason:!snapshot.Model.CanPredict?"Equipment unavailable":Forecast(trim);
        if(reason!=null && trim!=0)
        {
            trim=0;
            reason=Forecast(trim);
        }
        if(holding)alignment.WaitingTrim=trim;
        else alignment.ClosingTrim=trim;
        if(reason==null && c.Docking.MissionDock?.Pair==alignment && geometry.InRange(snapshot.State.Position))
        {
            float gap=ConvertUnits.ToSimUnits(alignment.Own.DockedDistance*alignment.Own.Item.Scale);
            if(!DockCorridorClear(c,alignment,ref ownParts,snapshot.State.Position,geometry.LockedPosition(gap),true,joint:true))
                reason="Mission berth obstructed at lock";
        }
        bool blocked=reason!=null;
        var command=blocked?(complete?DockingGeometry.BlockedBrake(snapshot.Model,snapshot.State,aim):
            PhysicsPredictor.BrakeCommand(snapshot.Model,snapshot.State)):
            brakeAcross||brakeNormal?geometry.ApproachCommand(snapshot.Model,snapshot.State,aim,brakeAcross,brakeNormal):Command(snapshot.State,trim);
        c.Demand.Offer(DemandSource.Alignment,command);
        if(!blocked&&!closing&&!alignment.Transiting &&
            geometry.TangentialApproach(aim-snapshot.State.Position,out var tangentFirst))
        {
            alignment.StagingAlternative=(index,deadline)=>
            {
                bool normal=index==0?tangentFirst:!tangentFirst;
                var alternate=geometry.ApproachCommand(snapshot.Model,snapshot.State,aim,!normal,normal);
                if(NVector.DistanceSquared(alternate,command)<.01f)return null;
                bool ClearWithinBudget(NVector a,NVector b,float t,float dt)=>
                    System.Diagnostics.Stopwatch.GetTimestamp()<deadline&&Clear(a,b,t,dt);
                return geometry.ApproachConflict(snapshot,aim,!normal,ClearWithinBudget,normal)==null?alternate:null;
            };
        }
        bool ready=!alignment.Transiting && geometry.InRange(snapshot.State.Position) && Math.Abs(snapshot.State.Velocity.X-alignment.Geometry.PortVelocity.X)<.05f;
        // Validate the actual pair again in UpdateAutomaticDocking. A
        // short-lived forecast conflict vetoes propulsion and coupling but
        // need not erase time already spent in the same capture window.
        alignment.HoldForClearance=ready && blocked && complete && closing && snapshot.Model.CanPredict &&
            EffectiveMode(c)==DockingMode.Delayed && c.Docking.Remaining>=0;
        c.Docking.SetReadiness(ready && (!blocked || alignment.HoldForClearance));
        if(!blocked && closing && alignment.Committed && c.Return is {} returning && returning.Pair==alignment &&
            c.Demand.Available && c.Demand.Source==DemandSource.Alignment)
            returning.Request.ConfirmClosing(geometry.PortVelocity,snapshot.State.Velocity);
        c.Detail=$"Dock alignment {(alignment.Transiting?"station bypass":ready?"ports aligned":alignment.Closing?"closing":"staging")}; aim={aim}; ports={alignment.Own.Item.ID}/{alignment.Target.Item.ID}; error={geometry.Final-snapshot.State.Position}; priority={alignment.Committed}; blocked={blocked}; reason={reason??"none"}; dockHold={holding}; alongPort={brakeNormal&&!blocked}; closingTrim={trim:0.00}";
    }
    private static bool DockCorridorClear(Context c,DockingAlignment alignment,ref NVector[][]? ownParts,NVector from,NVector to,bool closing,bool joint=false)
        =>CheckDockCorridor(c,alignment,ref ownParts,from,to,closing,joint,c.Edges);

    // Alternate scene only for a hypothetical mission survey. Actual steering,
    // coupling and fixture checks always see the full collision scene.
    private static bool CheckDockCorridor(Context c,DockingAlignment alignment,ref NVector[][]? ownParts,
        NVector from,NVector to,bool closing,bool joint,List<ObstacleEdge> scene)
    {
        if(DockingAlignment.Fixtures(alignment.Target.Item.Submarine) is not {} fixtures)return false;
        NVector lo=new(float.PositiveInfinity),hi=new(float.NegativeInfinity);
        foreach(var p in c.Hull){lo=NVector.Min(lo,p);hi=NVector.Max(hi,p);}
        var min=NVector.Min(from,to)+lo-new NVector(.02f);
        var max=NVector.Max(from,to)+hi+new NVector(.02f);
        foreach(var edge in GeometryIndex.Get(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(scene)).Query(c.Hull,from,to,clearance:.01f))
            if(edge.Velocity.LengthSquared()<.000001f && !DockMotionSafe(c,alignment,ref ownParts,from,to,edge,0,0,closing,joint))return false;
        foreach(var fixture in fixtures)
        {
            if(!DockingAlignment.Solid(fixture))continue;
            if(!DockingAlignment.TryFixtureBounds(fixture,out var fixtureMin,out var fixtureMax))return false;
            if(fixtureMax.X<min.X || fixtureMin.X>max.X || fixtureMax.Y<min.Y || fixtureMin.Y>max.Y)continue;
            if(!DockFixturePoints(fixture,out var points))return false;
            for(int i=0;i<points.Length;i++)
                if(!DockMotionSafe(c,alignment,ref ownParts,from,to,
                    new(points[i],points[(i+1)%points.Length],NVector.Zero){DockingFixture=true},0,0,closing,joint))return false;
        }
        return true;
    }
    internal static bool DockMotionSafe(Context c,DockingAlignment alignment,ref NVector[][]? ownParts,
        NVector from,NVector to,ObstacleEdge edge,float start,float duration,bool closing,bool joint=false)
    {
        // The native joint fixes the hatch spacing. At that pose on either
        // side the station still has to fit, but the game adds no extra gap.
        float clearance=alignment.Geometry.CollisionClearance(edge,closing,joint);
        if(GeometrySweep.SafeMotion(c.Hull,from,to,edge,start,duration,clearance))return true;
        if(!edge.DockingFixture)
        {
            if(c.Docking.MissionDock is {Pair:{} active, Candidates:not null} survey && active==alignment)
                survey.Contact??=$" (terrain {edge.A}..{edge.B} at {to})";
            return false;
        }
        // The sonar envelope can bridge hollows next to a real port. Refine
        // only station contacts against the vessel's actual solid fixtures.
        ownParts??=CaptureDockingHull(c,alignment);
        foreach(var part in ownParts)
        {
            if(GeometrySweep.SafeMotion(part,from,to,edge,start,duration,clearance))continue;
            if(!joint || !closing || c.Docking.MissionDock?.Pair!=alignment || !MissionDockSeal.Fits(alignment.Geometry,
                ConvertUnits.ToSimUnits(alignment.Own.DockedDistance*alignment.Own.Item.Scale),
                HalfSize(alignment.Own),HalfSize(alignment.Target),from,to,part,edge))
            {
                if(c.Docking.MissionDock is {Pair:{} active, Candidates:not null} survey && active==alignment)
                    survey.Contact??=$" (station {edge.A}..{edge.B}, hull {part[0]} at {to}, joint={joint})";
                return false;
            }
        }
        return ownParts.Length>0;

        static NVector HalfSize(DockingPort port)=>
            new(ConvertUnits.ToSimUnits(port.Item.Rect.Width*.5f),ConvertUnits.ToSimUnits(port.Item.Rect.Height*.5f));
    }

    private static NVector[][] CaptureDockingHull(Context c,DockingAlignment alignment)
        =>CapturePhysicalHull(c,alignment.Own.Item.Submarine);
    internal static NVector[][] CapturePhysicalHull(Context c,Submarine vessel)
    {
        var origin=GameVector.Num(ConvertUnits.ToSimUnits(vessel.WorldPosition));
        var pieces=new List<NVector[]>();
        foreach(var submarine in c.Connected.Append(vessel).Distinct())
        {
            if(DockingAlignment.Fixtures(submarine) is not {} fixtures || fixtures.Count>4096)return [];
            foreach(var fixture in fixtures)
            {
                if(!DockingAlignment.Solid(fixture))continue;
                if(!DockFixturePoints(fixture,out var vertices))return [];
                for(int i=0;i<vertices.Length;i++)vertices[i]-=origin;
                pieces.Add(vertices);
            }
        }
        return pieces.ToArray();
    }
    private static bool DockFixturePoints(FarseerPhysics.Dynamics.Fixture fixture,out NVector[] points)
    {
        if(fixture.Body==null){points=[];return false;}
        if(fixture.Shape is PolygonShape polygon)
            points=polygon.Vertices.Select(v=>GameVector.Num(fixture.Body.GetWorldPoint(v))).ToArray();
        else if(fixture.Shape is CircleShape circle)
        {
            var center=GameVector.Num(fixture.Body.GetWorldPoint(circle.Position));
            float outer=circle.Radius/MathF.Cos(MathF.PI/16);
            points=Enumerable.Range(0,16).Select(i=>center+new NVector(MathF.Cos(i*MathF.Tau/16),MathF.Sin(i*MathF.Tau/16))*outer).ToArray();
        }
        else {points=[];return false;}
        return points.Length>=3;
    }
    internal static bool AddDockingFixtures(Context c,Submarine other,PhysicsState state,PhysicsModel model)
    {
        if(DockingAlignment.Fixtures(other) is not {} fixtures)
        {c.Detail="Docking target physics unavailable";return false;}
        var alignment=c.Docking.Alignment!;
        var geometry=alignment.WaitingPose??alignment.ClosingPose??alignment.Geometry;
        float closingTrim=alignment.Closing && alignment.WaitingPose==null?
            Math.Max(alignment.ClosingTrim,geometry.UpdateClosingTrim(state,alignment.ClosingTrim,.5f)):0;
        float? waitingTrim=alignment.WaitingPose==null?null:geometry.UpdateWaitingTrim(state,alignment.WaitingTrim,.5f);
        var bounds=DockingBounds.Build(model,state,c.Hull,geometry with {StagingLimitX=alignment.StagingLimitX},
            !alignment.Committed && (c.Threats.Count>0 || c.Combat.Mode!=EncounterMode.Route),alignment.TransitAim,closingTrim,waitingTrim);
        if(!bounds.IsFinite){c.Detail="Invalid dock geometry forecast";return false;}
        foreach(var fixture in fixtures)
        {
            if(!DockingAlignment.Solid(fixture))continue;
            if(!DockingAlignment.TryFixtureBounds(fixture,out var fixtureMin,out var fixtureMax)){c.Detail="Unsupported outpost collider";return false;}
            if(!bounds.Intersects(fixtureMin,fixtureMax))continue;
            if(!DockFixturePoints(fixture,out var points)){c.Detail="Unsupported outpost collider";return false;}
            if(points.Length<3)continue;
            for(int i=0;i<points.Length;i++)
            {
                c.Edges.Add(new(points[i],points[(i+1)%points.Length],GameVector.Num(other.Velocity)){DockingFixture=true});
            }
        }
        return true;
    }

    internal static bool TryAlignAtArrival(Steering terminal, Context context, Submarine vessel,
        PhysicsSnapshot snapshot, float elapsed)
    {
        if(context.Docking.Alignment==null && (!context.Docking.AlignmentAttempted || Timing.TotalTime>=context.Docking.NextDockSearch))
        {
            context.Docking.SelectArrival(DockingAlignment.Select(terminal,vessel), Timing.TotalTime);
        }
        if (context.Docking.Alignment is not {} alignment) return false;
        AlignPorts(terminal, context, snapshot, alignment, elapsed);
        return true;
    }
}
