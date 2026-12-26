using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class WorldSurvey
{
    internal static bool FloatingIce(DestructibleLevelWall wall)=>IceGeometryCapture.FloatingIce(wall);
    // Navigation uses the actual colliding cells. A wall need not oscillate
    // or deal contact damage, and a composite can contain permanent rock.
    internal static bool IsRouteIceCell(DestructibleLevelWall wall,Voronoi2.VoronoiCell cell)
        =>cell.CellType!=Voronoi2.CellType.Removed && cell.IsDestructible && ReferenceEquals(cell.Body,wall.Body);
    internal static bool IsRouteIce(DestructibleLevelWall wall)
    {
        if(wall.Destroyed || !float.IsFinite(wall.Health) || wall.Health<=0 ||
            wall.Body is not {Enabled:true} body || body.CollisionCategories==Category.None)return false;
        foreach(var cell in wall.Cells)if(IsRouteIceCell(wall,cell))return true;
        return false;
    }
    internal static bool IsMovingIce(DestructibleLevelWall wall)=>wall.Body is {BodyType:not BodyType.Static};
    internal static bool ClearableIce(DestructibleLevelWall wall)=>IsRouteIce(wall);
    internal static bool NearIce(DestructibleLevelWall wall,NVector position,float radius)=>
        IceGeometryCapture.Near(wall,position,radius);
    internal static IceController.IceGeometry CaptureIceGeometry(Context c,PhysicsSnapshot snapshot)=>IceGeometryCapture.CaptureIceGeometry(c,snapshot);
    internal static MovingIceBody[] RouteIceBodies(Context c,PhysicsSnapshot snapshot)=>CaptureIceGeometry(c,snapshot).Bodies;

    // One cached native scene shared by route selection and final ice safety.
    private static class IceGeometryCapture
    {
        // Cache the local bounding box. Cells and GraphEdges can be changed by
        // mods, so compare every identity and endpoint without world transforms.
        // Only potentially relevant walls have their full edges transformed.
        private sealed class LocalBounds
        {
            internal readonly Voronoi2.VoronoiCell[] Cells;
            internal readonly int[] Counts;
            internal readonly Voronoi2.GraphEdge[] Edges;
            internal readonly XVector[] A,B;
            internal readonly NVector Low,High;
            internal LocalBounds(DestructibleLevelWall wall)
            {
                Cells=wall.Cells.ToArray();Counts=new int[Cells.Length];
                var low=new NVector(float.PositiveInfinity);var high=new NVector(float.NegativeInfinity);
                var edges=new List<Voronoi2.GraphEdge>();var first=new List<XVector>();var second=new List<XVector>();
                for(int i=0;i<Cells.Length;i++)
                {
                    Counts[i]=Cells[i].Edges.Count;
                    foreach(var edge in Cells[i].Edges)
                    {
                        edges.Add(edge);first.Add(edge.Point1);second.Add(edge.Point2);
                        // Include non-solid edges too: an edge may become solid later.
                        var a=GameVector.Num(ConvertUnits.ToSimUnits(edge.Point1));var b=GameVector.Num(ConvertUnits.ToSimUnits(edge.Point2));
                        low=NVector.Min(low,NVector.Min(a,b));high=NVector.Max(high,NVector.Max(a,b));
                    }
                }
                Edges=edges.ToArray();A=first.ToArray();B=second.ToArray();
                Low=low;High=high;
            }
            internal bool Matches(DestructibleLevelWall wall)
            {
                if(wall.Cells.Count!=Cells.Length)return false;
                int at=0;
                for(int i=0;i<Cells.Length;i++)
                {
                    if(!ReferenceEquals(Cells[i],wall.Cells[i])||Counts[i]!=wall.Cells[i].Edges.Count)return false;
                    foreach(var edge in wall.Cells[i].Edges)
                    {
                        if(!ReferenceEquals(Edges[at],edge)||A[at]!=edge.Point1||B[at]!=edge.Point2)return false;
                        at++;
                    }
                }
                return true;
            }
            internal bool World(DestructibleLevelWall wall,out NVector low,out NVector high)
            {
                low=new(float.PositiveInfinity);high=new(float.NegativeInfinity);
                if(!GeometrySweep.Finite(Low)||!GeometrySweep.Finite(High)||Low.X>High.X||Low.Y>High.Y)return false;
                for(int i=0;i<4;i++)
                {
                    var q=GameVector.Num(wall.Body.GetWorldPoint(new XVector((i&1)==0?Low.X:High.X,(i&2)==0?Low.Y:High.Y)));
                    if(!GeometrySweep.Finite(q))return false;
                    low=NVector.Min(low,q);high=NVector.Max(high,q);
                }
                return true;
            }
        }
        private static Level? boundsLevel;
        private static readonly Dictionary<DestructibleLevelWall,LocalBounds> bounds=new();
        internal static bool FloatingIce(DestructibleLevelWall wall)
            =>IceHazard.Eligible(wall.Cells.Count>0 && wall.Cells.All(c=>c.IsDestructible),wall.Destroyed,
                wall.Body.BodyType==BodyType.Dynamic,wall.Body.FixedRotation,
                wall.Body.Enabled && wall.Body.CollisionCategories!=Category.None,
                wall.Health,wall.MoveSpeed,wall.MoveAmount.LengthSquared());

        internal static bool Near(DestructibleLevelWall wall,NVector position,float radius)
        {
            // A stationary wall may have a local origin far from its surface.
            // Reapply the current transform even between geometry snapshots.
            if(!bounds.TryGetValue(wall,out var local) || !local.Matches(wall))local=new(wall);
            return local.World(wall,out var low,out var high) &&
                IceCaptureRegion.DistanceSquared(position,low,high)<radius*radius;
        }

        internal static IceController.IceGeometry CaptureIceGeometry(Context c,PhysicsSnapshot snapshot)
        {
            var traffic=c.IceTraffic;
            if(!ReferenceEquals(boundsLevel,Level.Loaded)){bounds.Clear();boundsLevel=Level.Loaded;}
            int count=Level.Loaded?.ExtraWalls.Count??0;
            if(traffic.Geometry is {} cached && cached.Time==Timing.TotalTime && cached.Position==snapshot.State.Position &&
                cached.WallCount==count && cached.Radius>=c.SurveyRadius)return cached;
            float hullRadius=c.Hull.Max(p=>p.Length());
            var route=c.Navigation.Active?c.Navigation.Goal-snapshot.State.Position:c.IceRoute;
            float radius=Math.Clamp(snapshot.State.Velocity.Length()*10+hullRadius+30,80,220);
            radius=Math.Max(radius,c.SurveyRadius);
            if(Mod.Settings.Options.Profile!=FlightProfile.Silent&&c.Route.HoldAnchor==null&&c.MissionAnchor==null&&c.Docking.Alignment==null)
                radius=Math.Clamp(Math.Max(radius,IceCorridorNavigator.RequiredDistance(snapshot,c.Hull,route)+hullRadius+30),220,360);
            var candidates=new List<(DestructibleLevelWall Wall,MovingIceBody Body,float Distance)>();
            foreach(var wall in Level.Loaded?.ExtraWalls.OfType<DestructibleLevelWall>()??Enumerable.Empty<DestructibleLevelWall>())
            {
                if(!IsRouteIce(wall))continue;
                bool floating=IsMovingIce(wall);
                if(!bounds.TryGetValue(wall,out var local)||!local.Matches(wall))bounds[wall]=local=new(wall);
                bool valid=local.World(wall,out var low,out var high);
                var location=GameVector.Num(wall.Body.Position);
                bool scripted=wall.Body.BodyType==BodyType.Dynamic && wall.MoveSpeed>0 &&
                    float.IsFinite(wall.MoveSpeed) && wall.MoveAmount.LengthSquared()>0;
                var amplitude=scripted?GameVector.Num(ConvertUnits.ToSimUnits(wall.MoveAmount)):NVector.Zero;
                var origin=scripted && wall.originalPos.HasValue?GameVector.Num(ConvertUnits.ToSimUnits(wall.originalPos.Value)):location;
                var body=new MovingIceBody(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wall),location,
                    floating?GameVector.Num(wall.Body.LinearVelocity):NVector.Zero,origin,amplitude,
                    scripted?wall.MoveState:0,scripted?wall.MoveSpeed/Math.Max(1,wall.MoveAmount.Length()):0,
                    wall.Body.BodyType==BodyType.Dynamic?wall.Body.LinearDamping:0,Array.Empty<ObstacleEdge>())
                    {FreeDrift=floating && !scripted};
                if(!valid||IceCaptureRegion.Relevant(snapshot.State.Position,radius,low,high,body))
                {
                    candidates.Add((wall,body,IceCaptureRegion.DistanceSquared(snapshot.State.Position,low,high)));
                }
            }
            var nearby=candidates.OrderBy(candidate=>candidate.Distance).ToArray();
            var walls=nearby.Select(candidate=>candidate.Wall).ToArray();
            var bodies=new List<MovingIceBody>(32);
            var corridorBodies=new List<MovingIceBody>(32);
            var dynamicEdges=new HashSet<(NVector,NVector)>();
            var iceEdges=new HashSet<(NVector,NVector)>();
            foreach(var candidate in nearby)
            {
                var wall=candidate.Wall;var body=candidate.Body;
                bool floating=IsMovingIce(wall);
                var wallEdges=new List<ObstacleEdge>();
                foreach(var cell in wall.Cells)
                {
                    if(!IsRouteIceCell(wall,cell))continue;
                    foreach(var edge in cell.Edges)
                    {
                        if(!edge.IsSolid)continue;
                        NVector a=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)));
                        NVector b=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)));
                        wallEdges.Add(new(a,b,NVector.Zero));iceEdges.Add((a,b));if(floating)dynamicEdges.Add((a,b));
                    }
                }
                body=body with{Edges=wallEdges.ToArray()};
                corridorBodies.Add(body);if(floating)bodies.Add(body);
            }
            return traffic.Geometry=new(Timing.TotalTime,snapshot.State.Position,count,radius,walls,bodies.ToArray(),corridorBodies.ToArray(),
                dynamicEdges,iceEdges,false,false);
        }
    }
}
