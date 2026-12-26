using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using System.Diagnostics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// One immutable, authoritative world survey per request. Native objects are read only
// on the game thread; both capture and search yield between bounded pieces of work.
internal sealed class GeometryNavigationJob
{
    private readonly Level level;
    private readonly Submarine vessel;
    private readonly Submarine[] connected;
    private readonly NVector[] hull;
    private readonly PhysicsSnapshot snapshot;
    private readonly MissionObjective? objective;
    private readonly float radius;
    private readonly bool minimum;
    private readonly float preferredClearance;
    private readonly bool silent;
    private readonly HashSet<NVector[]> shipOnly=new();
    private readonly HashSet<NVector[]> stationaryIce=new();
    private readonly List<(DestructibleLevelWall Owner,Voronoi2.VoronoiCell Cell,NVector[] Contour)> omittedIce=new();
    private float guideClearance;
    private bool surveyingClearance;
    private bool physicalOnly;
    internal NVector[]? ClearanceGuide { get; private set; }
    private IEnumerator<int>? survey;
    private readonly List<NVector[]> solids=new();
    private readonly List<ObstacleEdge> edges=new();
    private readonly List<ObstacleEdge> barriers=new();
    private readonly List<NVector> goals=new();
    private readonly List<float> goalCosts=new();
    private readonly HashSet<NVector> verifiedApproaches=new();
    private GlobalRouteSearch? search;
    private bool captured, captureLimited;
    private string captureStage="RouteCapture";
    internal NVector Destination {get;}
    internal bool MinimumApproach=>minimum;
    internal int PhysicalSolidCount {get;private set;}
    internal NVector Start=>snapshot.State.Position;
    internal bool Finished {get;private set;}
    internal bool Success=>Finished && Route.Length>0;
    internal bool BudgetLimited=>Finished && captureLimited;
    internal bool JointApproach { get; private set; }
    internal NVector[] Route { get; private set; }=Array.Empty<NVector>();
    internal int Progress=>Finished?100:!captured?captureProgress:surveyingClearance?99:20+(search?.Progress??0)*79/100;
    internal string Stage=>Finished?Success?"RouteReady":ClearanceGuide!=null?"RouteClearance":"RouteFailed":
        !captured?captureStage:surveyingClearance?"RouteClearance":search?.Stage??"RouteSearch";
    internal string Notice {get;private set;}="";
    private int captureProgress;
    private static readonly NVector[] Diver={new(-.5f,-1),new(.5f,-1),new(.5f,1),new(-.5f,1)};
    private static NVector Sim(XVector p){var s=ConvertUnits.ToSimUnits(p);return new(s.X,s.Y);}
    internal GeometryNavigationJob(Submarine vessel,NVector[] hull,Submarine[] connected,PhysicsSnapshot snapshot,
        NVector destination,float radius,MissionObjective? objective=null,bool minimum=false)
        :this(vessel,hull,connected,snapshot,destination,radius,objective,minimum,0) {}
    internal GeometryNavigationJob(Submarine vessel,NVector[] hull,Submarine[] connected,PhysicsSnapshot snapshot,
        NVector destination,float radius,MissionObjective? objective,bool minimum,float preferredClearance)
    {
        level=Level.Loaded!;this.vessel=vessel;this.hull=hull.ToArray();this.connected=connected.ToArray();
        this.snapshot=snapshot;Destination=destination;this.radius=radius;this.objective=objective;this.minimum=minimum;
        this.preferredClearance=preferredClearance;
        silent=Mod.Settings.Options.Profile==FlightProfile.Silent;
        survey=Capture();
    }
    internal bool ShapeMatches(NVector[] shape)=>hull.AsSpan().SequenceEqual(shape);
    // A local wait in front of a passing floe or an unrelated wall does
    // not invalidate this route. Only inspect the remaining guide once.
    internal GeometryNavigationJob? CheckDetour(DestructibleLevelWall wall,int index,PhysicsSnapshot current)
    {
        if(ClearanceGuide is not {} guide || WorldSurvey.IsMovingIce(wall))return null;
        foreach(var (owner,cell,contour) in omittedIce)
        {
            if(!ReferenceEquals(owner,wall) || !WorldSurvey.IsRouteIceCell(owner,cell) ||
                !RouteState.CrossesGuide(guide.AsSpan(Math.Max(0,index-1)),hull,contour,guideClearance))continue;
            return new(vessel,hull,connected,current,Destination,radius,objective,minimum,preferredClearance)
                {physicalOnly=true};
        }
        return null;
    }
    // Called only while following a conditional leg. Damage does not open a
    // route. Test the old outline only on disappearance of its solid surface.
    internal bool ClearanceChanged(out bool sideOpening)
    {
        sideOpening=false;
        if(ClearanceGuide is not {} guide)return false;
        for(int i=omittedIce.Count-1;i>=0;i--)
        {
            var (owner,cell,contour)=omittedIce[i];
            // A composite can lose one cell while its other cells stay solid.
            // Invalidate only the hypothetical path and survey the scene again.
            if(WorldSurvey.IsRouteIceCell(owner,cell) && !owner.Destroyed &&
                owner.Body is {Enabled:true} body && body.CollisionCategories!=Category.None &&
                owner.Cells.Contains(cell))continue;
            omittedIce.RemoveAt(i);
            if(RouteState.CrossesGuide(guide,hull,contour,guideClearance))return true;
            sideOpening=true;
        }
        return false;
    }
    private void Complete()
    {
        if(search is {Success:true})
        {
            if(surveyingClearance){ClearanceGuide=search.Route;guideClearance=search.Clearance;}
            else Route=search.Route;
        }
        captureLimited|=search?.BudgetLimited==true;
        JointApproach=Route.Length>0 && verifiedApproaches.Contains(Route[^1]);
        Finished=true;
        search=null;
        survey?.Dispose();
        survey=null;
        // A live route needs its path and status, not the global search's obstacle index.
        solids.Clear();edges.Clear();barriers.Clear();shipOnly.Clear();
        stationaryIce.Clear();stationaryIce.TrimExcess();
        if(ClearanceGuide==null)omittedIce.Clear();
        omittedIce.TrimExcess();
        verifiedApproaches.Clear();goals.Clear();goalCosts.Clear();
        solids.TrimExcess();edges.TrimExcess();shipOnly.TrimExcess();
    }
    internal void Step(double milliseconds=1.5)
    {
        if(Finished)return;
        if(Level.Loaded!=level || vessel.Removed){Complete();return;}
        if(captured)
        {
            search!.Step(milliseconds);
            if(!search.Finished)return;
            // Only a failed transit can request a conditional route. A free detour
            // always wins. The local safety sweep keeps every real collider.
            if(!physicalOnly && !minimum && !surveyingClearance && search.TryPlanAfterRemoval(stationaryIce) is {} next)
            {
                search=next;surveyingClearance=true;return;
            }
            Complete();return;
        }
        long until=Stopwatch.GetTimestamp()+(long)(Stopwatch.Frequency*Math.Clamp(milliseconds,.05,4)/1000);
        do
        {
            if(survey!.MoveNext())continue;
            survey.Dispose();survey=null;captured=true;
            if(goals.Count==0 || solids.Count>50000){captureLimited|=solids.Count>50000;Complete();return;}
            var size=level.Size;
            var min=new NVector(Math.Min(0,Math.Min(Start.X,Destination.X)-50),Math.Min(level.BottomPos/100f,Math.Min(Start.Y,Destination.Y)-100));
            var max=new NVector(Math.Max(size.X/100f,Math.Max(Start.X,Destination.X)+50),Math.Max(size.Y/100f,Math.Max(Start.Y,Destination.Y)+50));
            var travel=RouteLookahead.Metric(snapshot.Model);
            var environment=EnvironmentCapture.Capture(hull,snapshot,minimum,finalGoal:minimum?Destination:null);
            search=new(Start,goals.Take(128).ToArray(),hull,barriers.ToArray(),solids,min,max,travel.Forward,travel.Rise,goalCosts,
                preferredClearance,environment.Count>0?environment.Penalty:null)
                {MaximumRoutePenalty=environment.MaximumPenalty, Travel=travel, InitialVelocity=snapshot.State.Velocity};
            return;
        }while(Stopwatch.GetTimestamp()<until);
    }
    private IEnumerator<int> Capture()
    {
        var ignored=new HashSet<Voronoi2.VoronoiCell>();
        var plugs=new Dictionary<Voronoi2.VoronoiCell,DestructibleLevelWall>();
        bool crewSite=objective is {RequiresLeavingVessel:true,IsCombat:false,Unsupported:false};
        bool distanceStop=crewSite && !minimum && Mod.Settings.Options.Approach==TargetApproach.KeepDistance;
        const float stopMargin=IceForecast.MaxClearance+1;
        var strokes=new List<ObstacleEdge>();
        float reach=distanceStop ? radius+30+hull.Max(v=>v.Length())+stopMargin : 0;
        foreach(var wall in level.ExtraWalls.OfType<DestructibleLevelWall>())
        {
            if(!WorldSurvey.IsRouteIce(wall)){yield return 0;continue;}
            if(WorldSurvey.IsMovingIce(wall))
            {
                foreach(var cell in wall.Cells)if(WorldSurvey.IsRouteIceCell(wall,cell))ignored.Add(cell);
                // Only rank future work sites here. Ice stays mobile for the
                // whole transit and its live forecast still owns the final veto.
                if(distanceStop && wall.originalPos is {} centre)
                {
                    var origin=Sim(centre);
                    var amplitude=Sim(wall.MoveAmount);
                    foreach(var cell in wall.Cells)
                    foreach(var edge in cell.Edges)
                    {
                        if(!edge.IsSolid)continue;
                        var position=GameVector.Num(wall.Body.Position);
                        var a=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)));
                        var b=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)));
                        float extent=reach+amplitude.Length()+Math.Max((a-position).Length(),(b-position).Length());
                        if(NVector.DistanceSquared(origin,Destination)<=extent*extent)
                            StandbyGeometry.AddStroke(strokes,[new(a,b,NVector.Zero)],position,origin,amplitude);
                        yield return 0;
                    }
                }
            }
            else foreach(var cell in wall.Cells)
                if(WorldSurvey.IsRouteIceCell(wall,cell))plugs.TryAdd(cell,wall);
            yield return 0;
        }
        int count=0;
        var seen=new HashSet<Voronoi2.VoronoiCell>();
        var extra=level.ExtraWalls.SelectMany(w=>w.Cells).Concat(level.AbyssIslands.SelectMany(i=>i.Cells));
        foreach(var cell in level.GetAllCells().Concat(extra))
        {
            // Destroy removes the body from the world, but its cells can
            // remain in ExtraWalls with the old enabled/category values.
            if(!seen.Add(cell) || cell.CellType==Voronoi2.CellType.Removed || ignored.Contains(cell) || cell.Body is not {} body || !body.Enabled ||
                body.CollisionCategories==Category.None || body.BodyType!=BodyType.Static ||
                body.LinearVelocity.LengthSquared()>.000001f || Math.Abs(body.AngularVelocity)>.001f){yield return 0;continue;}
            var points=new List<NVector>();
            foreach(var edge in cell.Edges)
            {
                points.Add(new(body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)).X,body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)).Y));
                points.Add(new(body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)).X,body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)).Y));
                yield return 0;
            }
            var polygon=GeometryHull.BuildColliderHull(points.ToArray());
            if(polygon.Length>=3)
            {
                solids.Add(polygon);
                if(plugs.TryGetValue(cell,out var owner))
                {
                    stationaryIce.Add(polygon);
                    omittedIce.Add((owner,cell,polygon));
                }
            }
            if(++count>50000){captureLimited=true;goals.Clear();yield break;}
            captureProgress=Math.Min(12,1+count/500);yield return 0;
        }
        foreach(var other in Submarine.Loaded.Concat(level.Ruins.Select(r=>r.Submarine).OfType<Submarine>()).Distinct())
        {
            if(other==vessel || connected.Contains(other) || other.Removed || !VesselHullGeometry.HasHull(other))continue;
            var vertices=other.HullVertices;
            // Moving boats remain live obstacles. Outposts, ruins, wrecks and stationary
            // vessels constrain this request; final local checks observe their changes.
            if(other.Velocity.LengthSquared()>.04f)continue;
            NVector origin=Sim(other.WorldPosition);
            solids.Add(vertices.Select(v=>VesselHullGeometry.WorldVertex(other,origin,v)).ToArray());
            yield return 0;
        }
        foreach(var polygon in EnvironmentGeometry.Capture(vessel,Start))
        {solids.Add(polygon);yield return 0;}
        if(silent)
            foreach(var polygon in EnvironmentCapture.Capture(hull,snapshot,minimum,finalGoal:minimum?Destination:null).RequiredGeometry())
            {solids.Add(polygon);shipOnly.Add(polygon);yield return 0;}
        barriers.AddRange(LevelBarrierGeometry.Capture(level));
        edges.AddRange(barriers);
        // Polygon boundaries are passed only once; the search indexes them itself.
        foreach(var polygon in solids)
        {for(int i=0;i<polygon.Length;i++)edges.Add(new(polygon[i],polygon[(i+1)%polygon.Length],NVector.Zero){ShipOnly=shipOnly.Contains(polygon)});yield return 0;}
        foreach(var ruin in level.Ruins)
        {
            var area=ruin.Area;
            var lo=new NVector(area.Left/100f,(area.Top-area.Height)/100f);
            var hi=new NVector(area.Right/100f,area.Top/100f);
            if(SegmentBox(Start,Destination,lo,hi))Notice="RouteRuin";
            yield return 0;
        }
        captureProgress=16;captureStage="RouteValidate";
        PhysicalSolidCount=solids.Count;
        // No cave interior is a submarine destination. A cave is an access site for divers.
        var caveAreas=level.Caves.Select(c=>
        {
            var a=c.Area;
            return CaveBounds.FromDisplay(a.Left,a.Top,a.Right,a.Bottom).Polygon();
        }).ToArray();
        if(minimum && objective!=null)
        {
            float clearance=ConvertUnits.ToSimUnits(5/Physics.DisplayToRealWorldRatio);
            var accesses=MissionAccess.Capture(objective,vessel).Take(12).ToArray();
            // Connected craft are already included in hull. Their real exterior hatches
            // are also valid exits; a blocked main-sub hatch must not force a bad stand.
            var doors=Door.DoorList.Where(d=>!d.Item.Removed && (d.Item.Submarine==vessel || connected.Contains(d.Item.Submarine!)) &&
                d.LinkedGap is {} g && !g.IsRoomToRoom && g.linkedTo.OfType<Hull>().Count()==1 && g.Size>=50).Take(12).ToArray();
            var ranked=new List<(NVector Point,float Score)>();
            // Entrance metadata is only an orientation point. In particular, cave.StartPos
            // may lie on a wall; no exact diver endpoint or NPC path is demanded here.
            foreach(var access in accesses)
            {
                var standing=new StandOffGeometry();
                foreach(int tick in standing.Scan(hull,access.Position,Start,solids,caveAreas,clearance))yield return tick;
                foreach(var p in standing.Candidates)
                {
                    bool freeExit=false;
                    foreach(var door in doors)
                    {
                        var gap=door.LinkedGap!;var room=gap.linkedTo.OfType<Hull>().First();
                        var inside=Sim(room.WorldPosition-door.Item.WorldPosition);
                        NVector normal=gap.IsHorizontal?new(-Math.Sign(inside.X),0):new(0,-Math.Sign(inside.Y));
                        if(normal.LengthSquared()<.5f)continue;
                        var doorPoint=p+Sim(door.Item.WorldPosition-vessel.WorldPosition);
                        // A 3.5 m lead plus the diver envelope fits the five-metre
                        // hull gap, including a vertical hatch facing a flat rock.
                        var lead=doorPoint+normal*.5f;var exit=doorPoint+normal*2;var outside=exit+normal*1.5f;
                        if(GeometrySweep.Intersects(hull,p,p,new(lead,exit,NVector.Zero),0,0,0) ||
                            GeometrySweep.Intersects(hull,p,p,new(exit,outside,NVector.Zero),0,0,.75f))continue;
                        bool safe=true;
                        foreach(var e in edges)
                        {
                            if(e.ShipOnly)continue;
                            if(GeometrySweep.Intersects(Diver,lead,outside,e,0,0,.25f))safe=false;
                            yield return 0;if(!safe)break;
                        }
                        if(safe){freeExit=true;break;}
                        yield return 0;
                    }
                    if(freeExit)
                        ranked.Add((p,StandOffGeometry.HullDistance(hull,p,access.Position)*100));
                    yield return 0;
                }
            }
            // Keep a spread of directions. The route search chooses among reachable
            // stands, with proximity to the mission ahead of driving time.
            foreach(var item in ranked.OrderBy(p=>p.Score))
            {
                if(goals.Count>=96)break;
                if(goals.Any(g=>NVector.DistanceSquared(g,item.Point)<.25f))continue;
                goals.Add(item.Point);goalCosts.Add(item.Score);verifiedApproaches.Add(item.Point);
            }
        }
        if(goals.Count==0 && !minimum)
        {
            bool levelExit=objective==null && level.EndOutpost==null && NVector.DistanceSquared(Destination,Sim(level.EndExitPosition))<1;
            if(NVector.Distance(Start,Destination)<=ArrivalRoute.ApproachRadius(radius,levelExit,0) && WorldSurvey.OutsideCaves(level,hull,Start))
            {goals.Add(Start);goalCosts.Add(0);}
            // Initial stand-off candidates also serve combat, keep-distance and stations.
            // Their complete hull and their entire incoming path are validated by search.
            // A narrow passage may fall between two radial samples. Keep all
            // original goals and interleave extra bearings on the approach rings
            // for crew sites. Including Start, this uses at most 121 goals.
            var sweeps=strokes.ToArray();
            for(int ring=0;ring<3;ring++)for(int i=0;i<(crewSite && ring>0?48:24);i++)
            {
                float angle=MathF.Tau*(i%24+(i>=24?.5f:0))/24;
                float r=ArrivalRoute.ApproachRadius(radius,levelExit,ring);
                if(r==0 && i!=0)continue;
                var p=Destination+new NVector(MathF.Cos(angle),MathF.Sin(angle))*r;
                if(WorldSurvey.OutsideCaves(level,hull,p))
                {
                    goals.Add(p);
                    goalCosts.Add(crewSite?StandbyGeometry.DistanceStopCost(hull,p,ring,sweeps,stopMargin):ring*1500);
                }
                yield return 0;
            }
        }
        foreach(var area in caveAreas){solids.Add(area);yield return 0;}
        captureProgress=20;
    }
    private static bool SegmentBox(NVector a,NVector b,NVector lo,NVector hi)
        =>Math.Max(a.X,b.X)>=lo.X && Math.Min(a.X,b.X)<=hi.X && Math.Max(a.Y,b.Y)>=lo.Y && Math.Min(a.Y,b.Y)<=hi.Y;
}
