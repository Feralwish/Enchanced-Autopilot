using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Keep the full clearance between the two silhouettes. The signal can be
// anywhere inside the wreck, including at the end opposite the incoming ship.
internal static class WreckClearance
{
    // Aim for the same margin on arrival as on recovery. Ending exactly on
    // the exclusion circle caused a late two-metre reversal on small drift.
    internal static float StopRadius(float exclusionRadius)=>exclusionRadius+2;

    internal static float Radius(ReadOnlySpan<Vector2> hull,float wreckExtent,float separation)
    {
        float squared=0;
        foreach(var point in hull)squared=Math.Max(squared,point.LengthSquared());
        return MathF.Sqrt(squared)+wreckExtent+separation;
    }

    // A current can carry the boat around the wreck. Both endpoints may
    // be outside the stand-off circle while the chord cuts through it.
    internal static bool CanReturn(Vector2 from,Vector2 berth,Vector2 target,float radius)
    {
        var radial=from-target;
        var step=berth-from;
        float squared=radius*radius;
        if(Vector2.DistanceSquared(berth,target)<squared)return false;
        float projection=Vector2.Dot(radial,step);
        // After an involuntary incursion allow an outward escape to the
        // original berth, provided the distance never decreases.
        if(projection>=0)return true;
        float t=Math.Min(1,-projection/step.LengthSquared());
        return (radial+step*t).LengthSquared()>=squared;
    }

    // Divers still own the original berth. Latch a temporary position on
    // this side instead of chasing the displacement caused by a current.
    internal static Vector2 DiverHold(Vector2 position,Vector2? previous,Vector2 target,float radius)
    {
        if(previous is {} point && CanReturn(position,point,target,radius))return point;
        var radial=position-target;
        float distance=radial.Length();
        if(distance>=radius)return position;
        return target+(distance>.01f?radial/distance:Vector2.UnitY)*StopRadius(radius);
    }

    // Holding X above a wreck is unsafe when depth control is gone.
    // Keep the side already chosen until the sinking motion has actually stopped.
    internal static float? DriftExit(PhysicsSnapshot snapshot,Vector2 target,float radius,float? previous)
    {
        var (model,state)=snapshot;
        if(!model.CanPredict || !state.IsFinite || !PhysicsPredictor.Finite(target) || !(radius>0))return null;
        if(previous.HasValue && (!model.CanControlDepth() || state.Velocity.Y<-.15f))return previous;
        var radial=state.Position-target;
        if(!model.CannotArrestDescent(state.Velocity.Y) || radial.Y<=0 || Math.Abs(radial.X)>=radius ||
            radial.Y>radius+12*Math.Max(1,-state.Velocity.Y))return null;
        float side=Math.Abs(radial.X)<.01f?state.Velocity.X:radial.X;
        return target.X+MathF.CopySign(StopRadius(radius),side);
    }

    // At the centre either side leads away. Once committed, do not cross
    // the wreck again just because a transient obstruction has appeared.
    internal static float? SelectSide(float x,float centre,float exit,float? previous,Func<float,bool> canMove)
    {
        if(canMove(exit))return exit;
        if(previous.HasValue || Math.Abs(x-centre)>=.75f)return null;
        float opposite=2*centre-exit;
        return canMove(opposite)?opposite:null;
    }

    // A flooded boat may never stop vertically. Check the actual curved fall
    // through the next decision and horizontal brake, not a level segment.
    internal static bool ClearDrift(PhysicsSnapshot snapshot,Vector2[] hull,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 command,bool complete)
    {
        if(!complete || hull.Length<3 || !PhysicsPredictor.Finite(command))return false;
        var (model,state)=snapshot;
        var scene=GeometryIndex.Get(edges);
        const float dt=.25f;
        for(int i=0;i<60;i++)
        {
            var input=i==0?command:PhysicsPredictor.BrakeCommand(model,state);
            var next=PhysicsPredictor.Step(model,state,input,dt);
            if(!next.IsFinite)return false;
            foreach(var edge in scene.Query(hull,state.Position,next.Position,i*dt,dt,.75f))
                if(!GeometrySweep.SafeMotion(hull,state.Position,next.Position,edge,i*dt,dt,.75f))return false;
            state=next;
            if(i>=7 && Math.Abs(state.Velocity.X)<.1f)return true;
        }
        return false;
    }

    // Predict the approach under braking on both channels, including the
    // ballast lag. The last half-second accounts for applying a new command.
    internal static bool Closing(PhysicsSnapshot snapshot,Vector2 target,float radius)
    {
        var (model,state)=snapshot;
        var radial=state.Position-target;
        float distance=radial.Length();
        if(distance<=radius)return true;
        float speed=state.Velocity.Length();
        if(distance-radius>speed*12+4 || Vector2.Dot(radial,state.Velocity)>=0)return false;
        float limit=radius+speed*.5f;
        if(!model.CanPredict)return true;
        for(int i=0;i<24;i++)
        {
            state=PhysicsPredictor.Step(model,state,PhysicsPredictor.BrakeCommand(model,state),.5f);
            if(!state.IsFinite || Vector2.DistanceSquared(state.Position,target)<=limit*limit)return true;
        }
        return false;
    }
}
