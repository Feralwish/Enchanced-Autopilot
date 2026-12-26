using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Vector2=System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal readonly record struct MissionAccessPoint(Vector2 Position,Vector2 Signal,Submarine? Host,bool Entrance,string Source)
{
    internal Vector2 HostOrigin {get;init;}
    internal Vector2 Inward {get;init;}
}

/// <summary>Native mission state is read only. Access points are hypotheses until water/corridor checks pass.</summary>
internal static class MissionAccess
{
    private readonly record struct Site(Microsoft.Xna.Framework.Vector2 Position,Submarine? Host,bool Surface,string Source);
    private static Vector2 Sim(Microsoft.Xna.Framework.Vector2 v){var p=ConvertUnits.ToSimUnits(v);return new(p.X,p.Y);}

    // A sonar marker can lie inside an unrelated nearby hull or be deliberately
    // displaced. Only a native mission-to-owner relationship can authorize docking.
    internal static Submarine? DockingHost(MissionObjective objective,Submarine vessel)
    {
        if(objective.IsCombat || objective.IsDelivery || objective.Unsupported ||
            objective.AwaitingConfirmation || objective.ConditionsMet || objective.PositionWorld==null ||
            objective.Catalogue!=MissionCatalogue.Revision())return null;
        if(objective.Id<0)return MissionNavigation.BeaconHost(objective,vessel);
        var mission=GameMain.GameSession?.Missions.ElementAtOrDefault(objective.Id);
        return MissionNavigation.ResolveSite(mission,objective.PositionWorld.Value,vessel);
    }

    internal static MissionAccessPoint[] Capture(MissionObjective objective,Submarine vessel)
    {
        if(objective.Catalogue!=0 && objective.Catalogue!=MissionCatalogue.Revision())return [];
        var mission=objective.Id>=0?GameMain.GameSession?.Missions.ElementAtOrDefault(objective.Id):null;
        // Navigation already resolved this objective to a particular cave.
        // Interior resources and displaced sonar labels are not competing
        // submarine destinations, even when they are closer in a straight line.
        if(mission is MineralMission or NestMission && objective.PositionWorld is {} selectedPoint && Level.Loaded is {} map)
        {
            foreach(var cave in map.Caves)
            {
                if(!cave.MissionsToDisplayOnSonar.Contains(mission))continue;
                var mouth=new Microsoft.Xna.Framework.Vector2(cave.StartPos.X,cave.StartPos.Y);
                if(mouth!=selectedPoint && !cave.Area.Contains(selectedPoint))continue;
                Vector2 entrance=Sim(mouth);
                var area=cave.Area;
                var inward=mouth.X==area.Left ? Vector2.UnitX : mouth.X==area.Right ? -Vector2.UnitX :
                    mouth.Y==area.Top ? Vector2.UnitY : mouth.Y==area.Bottom ? -Vector2.UnitY : Vector2.Zero;
                return [new(entrance,entrance,null,true,"native mission cave entrance"){Inward=inward}];
            }
        }
        var sites=new List<Site>(16);
        void Add(Entity? entity,string source,bool surface=false)
        {
            if(entity==null || entity.Removed || entity.Submarine==vessel)return;
            sites.Add(new(entity.WorldPosition,entity.Submarine,surface,source));
        }
        switch(mission)
        {
            case null when objective.Id==MissionNavigation.BeaconId:
                if(MissionNavigation.BeaconHost(objective,vessel) is not {} station)return [];
                sites.Add(new(station.WorldPosition,station,false,"additional beacon station"));
                break;
            case MineralMission mineral:
                foreach(var item in mineral.SpawnedResources.SelectMany(x=>x).Where(i=>i!=null && !i.Removed && !mineral.HasBeenCollected(i)).Take(16))Add(item,"native mineral resource",true);
                break;
            case SalvageMission salvage:
                foreach(var marker in MissionNavigation.SalvageMarkers(salvage,vessel))
                    if(marker.Position==objective.PositionWorld)Add(marker.Item,"native salvage item");
                break;
            case ScanMission scan:
                foreach(var target in scan.scanTargets.Where(p=>!p.Value).Take(8))Add(target.Key,"native scan waypoint");
                break;
            case EliminateTargetsMission eliminate:
                if(eliminate.TargetSub is {} targetSub)sites.Add(new(targetSub.WorldPosition,targetSub,false,"native elimination vessel"));
                foreach(var target in eliminate.allTargets.Where(t=>t is Item i && !EliminateTargetsMission.IsItemDestroyed(i) ||
                    t is Character c && !EliminateTargetsMission.IsEnemyDefeated(c)).Take(8))Add(target,"native elimination target");
                break;
            case AbandonedOutpostMission abandoned:
                foreach(var target in abandoned.Targets.Take(8))Add(target,"native abandoned outpost target");
                break;
            case BeaconMission:
                if(Level.Loaded?.BeaconStation is {} beacon)sites.Add(new(beacon.WorldPosition,beacon,false,"native beacon station"));
                break;
            case SubmarineEncounterMission {subCurrentlyHidden:false,MissionSub:{Removed:false} target}:
                sites.Add(new(target.WorldPosition,target,false,"native encounter vessel"));
                break;
        }
        foreach(var marker in objective.VisibleMarkers.Span)
            sites.Add(new(marker,Hull.FindHull(marker)?.Submarine,mission is MineralMission or NestMission,"native sonar site"));
        if(sites.Count==0 && objective.PositionWorld is {} point)sites.Add(new(point,Hull.FindHull(point)?.Submarine,false,"native mission position"));
        var result=new List<MissionAccessPoint>(32);
        void Access(Vector2 point,Vector2 signal,Submarine? host,bool entrance,string source)
        {
            if(result.Count>=48 || !GeometrySweep.Finite(point) || result.Any(a=>Vector2.DistanceSquared(a.Position,point)<.25f))return;
            result.Add(new(point,signal,host,entrance,source){HostOrigin=host==null?Vector2.Zero:Sim(host.WorldPosition)});
        }
        foreach(var site in sites.OrderBy(s=>Microsoft.Xna.Framework.Vector2.DistanceSquared(s.Position,vessel.WorldPosition)).Take(4))
        {
            // Wrecks have a stand-off policy. A second visible objective
            // must never offer their doors as alternate close berths.
            if(site.Host?.Info.Type==SubmarineType.Wreck)continue;
            var signal=Sim(site.Position);
            if(site.Host is {} host)
            {
                Hull? targetHull=Hull.FindHull(site.Position);
                foreach(var door in Door.DoorList.Where(d=>!d.Item.Removed && d.Item.Submarine==host))
                {
                    if(door.LinkedGap is not {} gap || gap.IsRoomToRoom || gap.Size<50 ||
                        door.IsStuck && !door.IsOpen && gap.Open*gap.Size<50 ||
                        gap.linkedTo.OfType<Hull>().ToArray() is not {Length:1} rooms)continue;
                    if(targetHull?.Submarine==host && !ConnectedInterior(host,gap,targetHull))continue;
                    var inside=Sim(rooms[0].WorldPosition-door.Item.WorldPosition);
                    Vector2 normal=gap.IsHorizontal?new(-Math.Sign(inside.X),0):new(0,-Math.Sign(inside.Y));
                    if(normal.LengthSquared()<.5f)continue;
                    Access(Sim(door.Item.WorldPosition)+normal*2,signal,host,true,site.Source+" exterior door "+door.Item.ID);
                }
                // Native damage gaps are real alternative entrances even when the wreck's doors are inaccessible.
                foreach(var gap in Gap.GapList.Where(g=>!g.Removed && g.Submarine==host && g.ConnectedDoor==null &&
                    !g.IsRoomToRoom && g.Open*g.Size>=50).Take(8))
                {
                    if(gap.linkedTo.OfType<Hull>().ToArray() is not {Length:1} rooms)continue;
                    if(targetHull?.Submarine==host && !ConnectedInterior(host,gap,targetHull))continue;
                    var inside=Sim(rooms[0].WorldPosition-gap.WorldPosition);
                    Vector2 normal=gap.IsHorizontal?new(-Math.Sign(inside.X),0):new(0,-Math.Sign(inside.Y));
                    if(normal.LengthSquared()<.5f)continue;
                    Access(Sim(gap.WorldPosition)+normal*2,signal,host,true,site.Source+" open exterior gap "+gap.ID);
                }
                // An interior marker by itself is not an access point through a solid submarine envelope.
                continue;
            }
            Access(signal,signal,null,false,site.Source);
            if(site.Surface)
                for(int i=0;i<8;i++)
                {
                    float angle=MathF.Tau*i/8;
                    Access(signal+new Vector2(MathF.Cos(angle),MathF.Sin(angle))*1.5f,signal,null,false,site.Source+" surface water");
                }
        }
        if(mission!=null && Level.Loaded is {} level)
            foreach(var cave in level.Caves.Where(c=>c.MissionsToDisplayOnSonar.Contains(mission)).Take(4))
            {
                var entrance=Sim(new(cave.StartPos.X,cave.StartPos.Y));
                Access(entrance,entrance,null,true,"native mission cave entrance");
            }
        return result.OrderByDescending(a=>a.Entrance).ThenBy(a=>Vector2.DistanceSquared(a.Position,Sim(vessel.WorldPosition))).Take(24).ToArray();
    }
    internal static bool ProbeIce(DestructibleLevelWall wall)=>
        !wall.Destroyed && float.IsFinite(wall.Health) && wall.Health>0 &&
        wall.Body is {Enabled:true,BodyType:BodyType.Static} body && body.CollisionCategories!=Category.None &&
        wall.Cells.Count>0 && wall.Cells.All(cell=>cell.IsDestructible);

    // Scope the exception to one hypothetical search. The native world,
    // including collision flags, stays unchanged for every other query.
    internal sealed class IceProbe(IEnumerable<DestructibleLevelWall> walls)
    {
        private readonly HashSet<Body> bodies=walls.Where(ProbeIce).Select(wall=>wall.Body).ToHashSet();
        internal bool FreeWater(Vector2 position)=>NativeWater(position,bodies);
    }

    internal static bool FreeWater(Vector2 position)=>NativeWater(position,null);
    private static bool NativeWater(Vector2 position,HashSet<Body>? ignored)
    {
        if(Level.Loaded is not {} level || !GeometrySweep.Finite(position))return false;
        var display=ConvertUnits.ToDisplayUnits(new Microsoft.Xna.Framework.Vector2(position.X,position.Y));
        // IsPositionInsideWall tests only GetClosestCell. If that cell is
        // probe ice, still test neighbouring cells and fixtures for overlap.
        if(level.IsPositionInsideWall(display) &&
            (ignored==null || level.GetClosestCell(display)?.Body is not {} closest || !ignored.Contains(closest)))return false;
        if(Hull.FindHull(display)!=null)return false;
        var center=new Microsoft.Xna.Framework.Vector2(position.X,position.Y);
        var categories=FarseerPhysics.Dynamics.Category.Cat1|FarseerPhysics.Dynamics.Category.Cat4|FarseerPhysics.Dynamics.Category.Cat8;
        if(Submarine.PickBody(center-new Microsoft.Xna.Framework.Vector2(.4f,0),center+new Microsoft.Xna.Framework.Vector2(.4f,0),ignored,categories)!=null ||
            Submarine.PickBody(center-new Microsoft.Xna.Framework.Vector2(0,.8f),center+new Microsoft.Xna.Framework.Vector2(0,.8f),ignored,categories)!=null)return false;
        var localEdges=new List<ObstacleEdge>(32);
        foreach(var cell in level.GetCells(display,1))
        {
            if(cell.Body is not {Enabled:true} body || body.CollisionCategories==Category.None || ignored?.Contains(body)==true)continue;
            var local=ConvertUnits.ToDisplayUnits(body.GetLocalPoint(new(position.X,position.Y)));
            if(cell.IsPointInside(local))return false;
            foreach(var edge in cell.Edges)
            {
                if(!edge.IsSolid)continue;
                var a=body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1));
                var b=body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2));
                localEdges.Add(new(new(a.X,a.Y),new(b.X,b.Y),Vector2.Zero));
            }
        }
        return StandingGeometry.HasWaterAccess(position,localEdges);
    }
    private static bool ConnectedInterior(Submarine host,Gap entrance,Hull target)
    {
        if(entrance.linkedTo.Contains(target))return true;
        var nodes=host.GetWaypoints(alsoFromConnectedSubs:false);
        var seen=nodes.Where(w=>w.ConnectedGap==entrance || w.CurrentHull!=null && entrance.linkedTo.Contains(w.CurrentHull)).ToHashSet();
        var queue=new Queue<WayPoint>(seen);
        while(queue.Count>0)
        {
            var node=queue.Dequeue();
            if(node.CurrentHull==target)return true;
            foreach(var next in node.linkedTo.OfType<WayPoint>())if(next.Submarine==host && seen.Add(next))queue.Enqueue(next);
        }
        return false;
    }
}
