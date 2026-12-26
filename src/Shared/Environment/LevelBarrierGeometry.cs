using Barotrauma;
using FarseerPhysics.Collision.Shapes;
using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal static class LevelBarrierGeometry
{
    internal static IEnumerable<ObstacleEdge> Capture(Level level)
    {
        foreach(var body in new[]{level.TopBarrier,level.BottomBarrier})
        {
            if(body==null||!body.Enabled)continue;
            Vector2 Point(Microsoft.Xna.Framework.Vector2 p)
            {var world=body.GetWorldPoint(p);return new(world.X,world.Y);}
            foreach(var fixture in body.FixtureList)
            {
                if(fixture.Shape is EdgeShape edge)
                    yield return new(Point(edge.Vertex1),Point(edge.Vertex2),Vector2.Zero);
                else if(fixture.Shape is PolygonShape polygon)
                    for(int i=0;i<polygon.Vertices.Count;i++)
                        yield return new(Point(polygon.Vertices[i]),Point(polygon.Vertices[(i+1)%polygon.Vertices.Count]),Vector2.Zero);
            }
        }
    }
}
