using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal static class IceHazard
{
    // Separate from DoesDamage: permission requires a live, collidable, moving ice object.
    public static bool Eligible(bool destructible,bool destroyed,bool dynamic,bool fixedRotation,
        bool collidable,float health,float moveSpeed,float moveLengthSquared)
        =>destructible && !destroyed && dynamic && fixedRotation && collidable &&
          float.IsFinite(health) && health>0 && float.IsFinite(moveSpeed) && moveSpeed>0 &&
          float.IsFinite(moveLengthSquared) && moveLengthSquared>0;

    internal static bool ClearingRequired(bool yielding,bool passageBlocked,bool provedBlocked,bool budgetLimited,float blockedSeconds)
        =>yielding && passageBlocked && provedBlocked && !budgetLimited && float.IsFinite(blockedSeconds) && blockedSeconds>=10;

    public static bool Interferes(ReadOnlySpan<Vector2> hull,Vector2 position,Vector2 velocity,
        Vector2 route,ObstacleEdge edge)
    {
        if(!GeometrySweep.Finite(position) || !GeometrySweep.Finite(velocity) || !GeometrySweep.Finite(route) ||
            !GeometrySweep.Finite(edge.A) || !GeometrySweep.Finite(edge.B) || !GeometrySweep.Finite(edge.Velocity))return false;
        const float seconds=6;
        if(GeometrySweep.Intersects(hull,position,position+velocity*seconds,edge,0,seconds,2))return true;
        float distance=route.Length();
        if(distance<.01f)return false;
        float lookAhead=Math.Min(distance,Math.Clamp(velocity.Length()*seconds+12,15,60));
        return GeometrySweep.Intersects(hull,position,position+route/distance*lookAhead,edge,0,seconds,2);
    }
}

// Counts simulation updates, not wall time or a particular chunk's identity.
// Small oscillations cannot keep a group of blocking chunks perpetually below ten seconds.
internal sealed class IceBlockageClock
{
    private Vector2? origin;
    private Vector2 axis;
    private float forward;
    internal float Seconds {get;private set;}
    internal void Reset(){origin=null;axis=Vector2.Zero;forward=Seconds=0;}
    internal bool Update(bool enabled,bool blocked,bool uncertain,Vector2 position,float elapsed,Vector2 route=default,bool verifiedBypass=false)
    {
        if(!enabled||!blocked||!GeometrySweep.Finite(position)){Reset();return false;}
        var direction=GeometrySweep.Finite(route)&&route.LengthSquared()>.01f?Vector2.Normalize(route):Vector2.Zero;
        if(origin==null){origin=position;axis=direction;}
        // Callers pass the stable navigation direction, not a local escape aim.
        // Keep it for the complete obstruction, even as candidates turn around.
        if(axis.LengthSquared()<.5f&&direction.LengthSquared()>.5f){axis=direction;origin=position;}
        if(uncertain)return false;
        float age=Seconds+Math.Clamp(float.IsFinite(elapsed)?elapsed:0,0,.5f);
        var delta=position-origin.Value;
        bool progress=false;
        if(axis.LengthSquared()>.5f)
        {
            float along=Vector2.Dot(delta,axis);
            // One metre alone must not restart a long obstruction. Otherwise a
            // slow vertical chase with a little X drift never reaches a timeout.
            progress=along-forward>=Math.Max(1,age*.5f);
            if(progress)forward=along;
        }
        // A safe sideways/backward release is still not progress to the goal.
        // In particular, chasing rising ice cannot repeatedly restart this age.
        Seconds=progress?0:age;
        return Seconds>=10;
    }
}
