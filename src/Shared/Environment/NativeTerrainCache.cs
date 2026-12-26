using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using System.Runtime.CompilerServices;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// Native GetCells is the world's spatial broad phase. Keep its unchanged static
// cell transforms between observations; moving/edited bodies refresh separately.
internal static class NativeTerrainCache
{
    private static Level? level;
    private static ConditionalWeakTable<Voronoi2.VoronoiCell,Cell> cache=new();
    internal static void Reset(){level=null;cache=new();}
    internal static ObstacleEdge[] Capture(Voronoi2.VoronoiCell cell)
    {
        if(!ReferenceEquals(level,Level.Loaded)){Reset();level=Level.Loaded;}
        if(cache.TryGetValue(cell,out var found)&&found.Matches(cell))return found.World;
        cache.Remove(cell);found=new(cell);cache.Add(cell,found);return found.World;
    }
    private sealed class Cell
    {
        private readonly Body body;
        private readonly XVector position,velocity;
        private readonly float rotation;
        private readonly Voronoi2.GraphEdge[] edges;
        private readonly XVector[] a,b;
        private readonly bool[] solid;
        internal readonly ObstacleEdge[] World;
        internal Cell(Voronoi2.VoronoiCell cell)
        {
            body=cell.Body;position=body.Position;velocity=body.LinearVelocity;rotation=body.Rotation;
            edges=cell.Edges.ToArray();a=new XVector[edges.Length];b=new XVector[edges.Length];solid=new bool[edges.Length];
            var result=new List<ObstacleEdge>(edges.Length);
            for(int i=0;i<edges.Length;i++)
            {
                a[i]=edges[i].Point1;b[i]=edges[i].Point2;solid[i]=edges[i].IsSolid;
                if(!solid[i])continue;
                var first=body.GetWorldPoint(ConvertUnits.ToSimUnits(a[i]));var last=body.GetWorldPoint(ConvertUnits.ToSimUnits(b[i]));
                result.Add(new(new NVector(first.X,first.Y),new NVector(last.X,last.Y),new NVector(velocity.X,velocity.Y)));
            }
            World=result.ToArray();
        }
        internal bool Matches(Voronoi2.VoronoiCell cell)
        {
            if(cell.Body!=body || body.Position!=position || body.LinearVelocity!=velocity || body.Rotation!=rotation || cell.Edges.Count!=edges.Length)return false;
            for(int i=0;i<edges.Length;i++)
                if(!ReferenceEquals(cell.Edges[i],edges[i])||edges[i].Point1!=a[i]||edges[i].Point2!=b[i]||edges[i].IsSolid!=solid[i])return false;
            return true;
        }
    }
}
