using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using static EnhancedAutopilot.Prototype.IceClearanceController;
using Barotrauma;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class IceController
{
    private static int PredictedBlockerIndex(Context c,IceGeometry geometry,bool corridorTravel)
    {
        var preview=c.IceTraffic.CorridorDecision;
        if(!corridorTravel || !c.ObstaclesComplete || !preview.ComparisonComplete ||
            preview.BudgetLimited || preview.BlockerId==0)return -1;
        for(int i=0;i<geometry.CorridorBodies.Length;i++)
            if(geometry.CorridorBodies[i].Id==preview.BlockerId && !IcePassable(c,geometry.Walls[i]))return i;
        return -1;
    }

    private static DestructibleLevelWall? FixedBlocker(Context c,IceGeometry geometry,NVector start,int preferred)
    {
        if(!c.ObstaclesComplete || !c.Navigation.Blocked || c.Navigation.BudgetLimited ||
            c.Route.HoldAnchor!=null || c.MissionAnchor!=null || c.Docking.Alignment!=null)return null;

        // A wall's bounding box can be close to the vessel while its solid
        // face crosses the route much later. Honour a completed corridor's
        // nomination only if that wall also passes the fixed obstruction test.
        bool Blocks(int index)
        {
            var wall=geometry.Walls[index];
            if(WorldSurvey.IsMovingIce(wall) || (index!=preferred && IcePassable(c,wall)))return false;
            foreach(var edge in geometry.CorridorBodies[index].Edges)
                if(GeometrySweep.Intersects(c.Hull,start,c.Navigation.Goal,edge,0,0,.8f))return true;
            return false;
        }
        if(preferred>=0 && Blocks(preferred))return geometry.Walls[preferred];
        for(int i=0;i<geometry.Walls.Length;i++)
            if(i!=preferred && Blocks(i))return geometry.Walls[i];
        return null;
    }
}
