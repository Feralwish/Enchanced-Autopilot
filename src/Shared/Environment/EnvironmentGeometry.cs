using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

// Real solid item fixtures, separate from soft environmental influence zones.
internal static class EnvironmentGeometry
{
    private static Level? level;
    private static int itemCount;
    private static double refreshed=-100;
    private static Item[] crystals=Array.Empty<Item>();
    internal static IEnumerable<NVector[]> Capture(Submarine vessel,NVector position,float range=float.PositiveInfinity)
    {
        if(level!=Level.Loaded || itemCount!=Item.ItemList.Count || Barotrauma.Timing.TotalTime-refreshed>=1)
        {
            level=Level.Loaded;itemCount=Item.ItemList.Count;refreshed=Barotrauma.Timing.TotalTime;
            crystals=Item.ItemList.Where(i=>i.Prefab.Identifier.Value=="piezocrystal").ToArray();
        }
        var own=vessel.PhysicsBody?.FarseerBody;
        if(own==null)yield break;
        foreach(var item in crystals)
        {
            if(item.Removed || item.Condition<=0 || item.Submarine!=null || item.ParentInventory!=null ||
                item.body is not {} body || body.Removed || !body.Enabled || body.BodyType!=BodyType.Static)continue;
            var origin=new NVector(body.SimPosition.X,body.SimPosition.Y);
            if(!float.IsPositiveInfinity(range) && NVector.DistanceSquared(position,origin)>(range+body.GetSize().Length())*(range+body.GetSize().Length()))continue;
            foreach(var fixture in body.FarseerBody.FixtureList)
            {
                if(fixture.IsSensor || !own.FixtureList.Any(f=>!f.IsSensor &&
                    (fixture.CollisionCategories&f.CollidesWith)!=Category.None && (f.CollisionCategories&fixture.CollidesWith)!=Category.None))continue;
                NVector[] points;
                if(fixture.Shape is PolygonShape polygon)
                    points=polygon.Vertices.Select(p=>fixture.Body.GetWorldPoint(p)).Select(p=>new NVector(p.X,p.Y)).ToArray();
                else if(fixture.Shape is CircleShape circle)
                {
                    var world=fixture.Body.GetWorldPoint(circle.Position);var center=new NVector(world.X,world.Y);
                    float radius=circle.Radius/MathF.Cos(MathF.PI/16);
                    points=Enumerable.Range(0,16).Select(i=>center+new NVector(MathF.Cos(i*MathF.Tau/16),MathF.Sin(i*MathF.Tau/16))*radius).ToArray();
                }
                else continue;
                if(points.Length>=3)yield return points;
            }
        }
    }
}
