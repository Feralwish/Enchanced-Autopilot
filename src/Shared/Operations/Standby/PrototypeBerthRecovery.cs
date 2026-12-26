using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using FarseerPhysics.Dynamics;
using NVector=System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class StationController
{
    internal static MissionBerthRecovery? PrepareBerthRecovery(Context c,Submarine vessel,
        PhysicsSnapshot snapshot,NVector anchor)
    {
        // Includes a temporary stand while access is blocked. Do not select
        // a new site, leave a wreck stand, or compete with docking or rescue.
        if(c.MissionMode!=true || c.Missions.CrewBerth!=anchor || c.MissionAnchor!=anchor ||
            c.Wreck.Host!=null || c.Missions.HeldWreck.HasValue || c.Return!=null ||
            c.Docking.Alignment!=null || c.Combat.Diverted || c.UncontrolledDescent || c.EmergencyStopped ||
            c.SonarProblem!=SonarNavigationProblem.None || !snapshot.Model.CanControlDepth())return null;
        var p=snapshot.State.Position;
        var scene=GeometryIndex.Get(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Edges));
        const float margin=MissionBerthRecovery.Margin;
        HashSet<ObstacleEdge>? nearby=null;
        foreach(var edge in scene.Query(c.Hull,p,p,clearance:margin))
            if(MissionBerthRecovery.RockCandidate(edge) && GeometrySweep.Intersects(c.Hull,p,p,edge,0,0,margin))
                (nearby??=[]).Add(edge);
        if(nearby==null)return null;
        HashSet<ObstacleEdge>? contacts=null;
        foreach(var cell in c.CapturedCells)
        {
            if(cell.IsDestructible || cell.Body is not { Enabled:true,BodyType:FarseerPhysics.BodyType.Static } body ||
                body.CollisionCategories==Category.None)continue;
            foreach(var edge in NativeTerrainCache.Capture(cell))
                if(nearby.Contains(edge))(contacts??=[]).Add(edge);
        }
        return contacts==null?null:new(snapshot,anchor,c.Hull,DockingController.CapturePhysicalHull(c,vessel),scene,contacts);
    }
}
