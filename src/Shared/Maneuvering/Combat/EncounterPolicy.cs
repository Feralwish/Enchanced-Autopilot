using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal static class EncounterPolicy
{
    public static bool NeedsResponse(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        CreatureThreat threat,Vector2 route,bool retained=false)
    {
        if(!state.IsFinite || !GeometrySweep.Finite(route) || !GeometrySweep.Finite(threat.Position) ||
            !GeometrySweep.Finite(threat.Velocity) || !float.IsFinite(threat.Radius))return false;
        // Incidental wildlife neither blocks navigation nor starts an encounter.
        if(threat.Kind==ThreatKind.Ignored)return false;
        float body=Math.Max(.5f,threat.Radius-5);
        var relative=threat.Position-state.Position;
        float gap=ThreatClearance.Distance(hull,relative)-body;
        var point=new ObstacleEdge(threat.Position,threat.Position,threat.Velocity);
        float margin=retained?1.5f:1;
        // Predict interception by an attacker, not collision with a solid obstacle.
        Vector2 axis=route.LengthSquared()>.0001f?Vector2.Normalize(route):Vector2.Zero;
        // Use reachable speed over this short horizon rather than instantly
        // teleporting a slow boat to its theoretical maximum.
        float acceleration=model.Mass>0?model.HorizontalForce/model.Mass:0;
        float speed=Math.Max(state.Velocity.Length(),Math.Min(model.MaximumHorizontalSpeed,state.Velocity.Length()+acceleration*2));
        bool obstructs=GeometrySweep.Intersects(hull,state.Position,state.Position+axis*Math.Min(route.Length(),speed*4),point,0,4,body+margin) ||
            GeometrySweep.Intersects(hull,state.Position,state.Position+state.Velocity*4,point,0,4,body+margin);
        if(obstructs)return true;
        // Mission membership is exact, never inferred from species or a nearby sonar label.
        if(threat.MissionTarget)return gap<(retained?28:25);
        if(!threat.Aggressive)return false;
        // Determine actual separation along the line between the bodies.
        // A crossing contact can already be leaving at right angles to the route.
        float separating=Vector2.Dot(threat.Velocity-state.Velocity,relative)/Math.Max(.001f,relative.Length());
        if(separating>1 && gap>1)return false;
        return gap<(retained?14:12);
    }
}
