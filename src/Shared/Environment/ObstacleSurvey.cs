using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class WorldSurvey
{
    internal static bool ClearSweep(Context c, NVector from, NVector to)
    {
        var scene=GeometryIndex.Get(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges));
        foreach (var edge in scene.Query(c.Hull,from,to,clearance:.75f))
            if (GeometrySweep.Intersects(c.Hull, from, to, edge, 0, 0, .75f)) return false;
        return true;
    }
    internal static bool CollectObstacles(Context c, Submarine vessel, PhysicsState state, PhysicsModel model)
    {
        if(c.ObstaclesCaptured && ReferenceEquals(c.ObstacleAlignment,c.Docking.Alignment) && c.ObstacleCommitted==(c.Docking.Alignment?.Committed==true))return c.ObstaclesComplete;
        c.ObstacleAlignment=c.Docking.Alignment;
        c.ObstacleCommitted=c.Docking.Alignment?.Committed==true;
        c.ObstaclesComplete=CollectObstaclesCore(c,vessel,state,model);
        c.ObstaclesCaptured=true;
        return c.ObstaclesComplete;
    }
    private static bool CollectObstaclesCore(Context c, Submarine vessel, PhysicsState state, PhysicsModel model)
    {
        c.Edges.Clear(); c.Seabed.Clear(); c.Threats.Clear(); c.AllContacts?.Clear(); c.Detail = "";
        float hullRadius = c.Hull.Length > 0 ? c.Hull.Max(v => v.Length()) : 0;
        // Cover a braking forecast; an artificial boundary rejects predictions that leave
        // this known region rather than treating unqueried space as empty.
        float radius = GeometrySweep.SurveyRadius(state.Velocity.Length(),hullRadius);
        if(Mod.Settings.Options.Profile!=FlightProfile.Silent && c.Route.HoldAnchor==null && c.MissionAnchor==null && c.Docking.Alignment==null)
        {
            float stop=model.StoppingDistanceX(state.Velocity.X);
            // The far corridor must end inside captured space, including the
            // complete hull and its stopping tail. Query limits remain hard walls.
            var preview=new PhysicsSnapshot(model,state);
            radius=Math.Max(radius,Math.Min(440,RoutePreview.Distance(preview,c.Hull,advance:true)+hullRadius+stop+10));
        }
        radius=Math.Max(radius,c.SurveyRadius);
        // A failing boat needs a view below the keel even during a stationary hold.
        if(c.UncontrolledDescent)radius=Math.Max(radius,Math.Min(220,120+hullRadius));
        if(c.Docking.MissionDock?.Pair is {} pair)
        {
            var pose=pair.ClosingPose??pair.Geometry;
            float opening=Math.Max(NVector.Distance(state.Position,pose.Staging),NVector.Distance(state.Position,pose.Final));
            radius=Math.Max(radius,Math.Min(440,opening+hullRadius+4));
        }
        // A geometry refusal must not hide an attacking creature from silent gunner permissions.
        CollectCreatures(c,vessel,state.Position,radius);
        if(Mod.Settings.Options.Profile==FlightProfile.Silent)
            foreach(var polygon in CaptureEnvironment(c,new(model,state),radius).RequiredGeometry())
            {
                for(int i=0;i<polygon.Length;i++)c.Edges.Add(new(polygon[i],polygon[(i+1)%polygon.Length],NVector.Zero){ShipOnly=true});
            }
        int depth = (int)MathF.Ceiling(radius / 10) + 1;
        var cells = Level.Loaded.GetCells(vessel.WorldPosition, depth);
        var seen = c.CapturedCells;
        seen.Clear();
        // Native world limits are EdgeShape fixtures, not Voronoi cells. The
        // global route, local detours and final stopping proof must share them.
        c.Edges.AddRange(LevelBarrierGeometry.Capture(Level.Loaded));
        foreach (var cell in cells)
        {
            if (!seen.Add(cell) || cell.CellType==Voronoi2.CellType.Removed || cell.Body == null || !cell.Body.Enabled || cell.Body.CollisionCategories == Category.None) continue;
            var body = cell.Body;
            foreach (var edge in NativeTerrainCache.Capture(cell))
            {
                NVector a=edge.A,b=edge.B,velocity=edge.Velocity;
                float padding = velocity.Length() * 25;
                if (MathF.Max(a.X, b.X) < state.Position.X - radius - padding || MathF.Min(a.X, b.X) > state.Position.X + radius + padding ||
                    MathF.Max(a.Y, b.Y) < state.Position.Y - radius - padding || MathF.Min(a.Y, b.Y) > state.Position.Y + radius + padding) continue;
                if (Math.Abs(body.AngularVelocity) > .001f)
                {
                    // Rotating custom obstacles require a rotational forecast. Stop rather
                    // than accepting a misleading translated-edge approximation.
                    c.Detail = "Rotating nearby obstacle: conservative stop"; return false;
                }
                c.Edges.Add(edge);
                if(c.UncontrolledDescent && body.BodyType==FarseerPhysics.BodyType.Static && !cell.IsDestructible)
                    c.Seabed.Add(edge);
            }
        }
        foreach(var polygon in EnvironmentGeometry.Capture(vessel,state.Position,radius))
        {
            for(int i=0;i<polygon.Length;i++)c.Edges.Add(new(polygon[i],polygon[(i+1)%polygon.Length],NVector.Zero));
        }
        // A missing target body is an incomplete observation, never a free corridor.
        if((c.Docking.Alignment?.Target.Item.Submarine ?? c.Return?.Carrier) is {} station && !DockingAlignment.HasPhysics(station))
        {
            c.Docking.RevokeClearance();
            c.Detail="Docking target physics unavailable";return false;
        }
        // Other vessels are obstacles, while attached shuttles are part of our own shape.
        foreach (var other in Submarine.Loaded)
        {
            if (other == vessel || c.Connected.Contains(other) || other.Removed || !VesselHullGeometry.HasHull(other)) continue;
            var vertices=other.HullVertices;
            NVector origin = GameVector.Num(ConvertUnits.ToSimUnits(other.WorldPosition));
            float reach=radius+ConvertUnits.ToSimUnits(Math.Max(other.Borders.Width,other.Borders.Height));
            var body=other.PhysicsBody?.FarseerBody;
            var speed=body==null ? NVector.Zero : GameVector.Num(other.Velocity);
            if(!GeometryIndex.EntersSurvey(origin-state.Position,speed,reach))continue;
            if(body==null)
            {c.Detail="Nearby vessel physics unavailable";return false;}
            if(c.Docking.Alignment?.Target.Item.Submarine==other)
            {if(!DockingController.AddDockingFixtures(c,other,state,model))return false;continue;}
            if(c.Coordination.HasVerifiedApproach(c,vessel,other,state.Velocity,speed,Timing.TotalTime))continue;
            var first=VesselHullGeometry.WorldVertex(other,origin,vertices[0]);
            var a=first;
            for (int i = 1; i <= vertices.Count; i++)
            {
                var b=i==vertices.Count?first:VesselHullGeometry.WorldVertex(other,origin,vertices[i]);
                c.Edges.Add(new(a,b,speed));
                a=b;
            }
        }
        // The selected cave remains a diver-only site even if a native fallback is used.
        if(c.MissionMode==true && c.ObjectiveId>=0 && GameMain.GameSession?.Missions.ElementAtOrDefault(c.ObjectiveId) is {} mission)
            foreach(var cave in Level.Loaded.Caves.Where(cave=>cave.MissionsToDisplayOnSonar.Contains(mission)))
            {
                var a=cave.Area;
                NVector lo=new(a.Left/100f,a.Top/100f),hi=new(a.Right/100f,a.Bottom/100f);
                if(hi.X<state.Position.X-radius || lo.X>state.Position.X+radius || hi.Y<state.Position.Y-radius || lo.Y>state.Position.Y+radius)continue;
                c.Edges.Add(new(lo,new(hi.X,lo.Y),NVector.Zero){ShipOnly=true});c.Edges.Add(new(new(hi.X,lo.Y),hi,NVector.Zero){ShipOnly=true});
                c.Edges.Add(new(hi,new(lo.X,hi.Y),NVector.Zero){ShipOnly=true});c.Edges.Add(new(new(lo.X,hi.Y),lo,NVector.Zero){ShipOnly=true});
            }
        NVector min = state.Position - new NVector(radius), max = state.Position + new NVector(radius);
        c.Edges.Add(new(min, new(max.X, min.Y), NVector.Zero){QueryBoundary=true});
        c.Edges.Add(new(new(max.X, min.Y), max, NVector.Zero){QueryBoundary=true});
        c.Edges.Add(new(max, new(min.X, max.Y), NVector.Zero){QueryBoundary=true});
        c.Edges.Add(new(new(min.X, max.Y), min, NVector.Zero){QueryBoundary=true});
        return true;
    }
    private static void CollectCreatures(Context c, Submarine vessel, NVector position, float radius)
    {
        c.MissionTargets.Clear();
        // Only actual attackers and selected mission targets enter tactical prediction.
        foreach(var creature in Character.CharacterList)
        {
            if(creature.Removed || !creature.Enabled || creature.IsDead || creature.Submarine!=null ||
                Character.IsOnFriendlyTeam(vessel.TeamID,creature.TeamID))continue;
            bool attacking=CreatureIntentCapture.AttackingUs(creature,vessel,c.Connected);
            bool mission=c.MissionMode==true && c.Missions.IsCurrentTarget(creature);
            if(mission)c.MissionTargets.Add(creature.ID);
            if(!attacking && !mission)continue;
            NVector center=GameVector.Num(ConvertUnits.ToSimUnits(creature.WorldPosition));
            if(NVector.DistanceSquared(center,position)>(radius+20)*(radius+20))continue;
            var body=creature.AnimController?.Collider;
            if(body==null)continue;
            float extent=body.GetMaxExtent();
            foreach(var limb in creature.AnimController!.Limbs)
                if(!limb.IsSevered)extent=Math.Max(extent,NVector.Distance(center,GameVector.Num(ConvertUnits.ToSimUnits(limb.WorldPosition)))+limb.body.GetMaxExtent());
            var threat=new CreatureThreat(center,GameVector.Num(body.LinearVelocity),Math.Max(.5f,extent)+5,creature.ID,
                attacking,mission);
            ContactSurvey.Record(c.Threats,ref c.AllContacts,threat,position);
        }
        c.Detail=$"creatures={c.Threats.Count}";
    }
}
