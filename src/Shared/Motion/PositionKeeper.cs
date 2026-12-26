using System.Numerics;
namespace EnhancedAutopilot.Prototype;

// Slow position feedback with velocity damping and ballast-lag compensation.
// The target is immutable while holding; it is never replaced with current position.
internal static class PositionKeeper
{
    public static Vector2 Command(PhysicsModel model, PhysicsState state, Vector2 target, bool approach = false,
        bool quiet = false, Vector2 targetVelocity = default, float? verticalClosingSpeed = null,
        Vector2 current = default,float closingLimitX=float.PositiveInfinity)
    {
        if (!state.IsFinite || !PhysicsPredictor.Finite(target) || !PhysicsPredictor.Finite(targetVelocity) ||
            !float.IsFinite(verticalClosingSpeed.GetValueOrDefault())) return Vector2.Zero;
        if (!model.CanPredict) return PhysicsPredictor.BrakeCommand(model, state);
        Vector2 error = target - state.Position;
        if(quiet)
        {
            // Ignore one centimetre of position jitter. Keep damping the
            // measured hull velocity: even 2 cm/s carries us 1.2 m per minute.
            error-=Vector2.Clamp(error,new(-.01f),new(.01f));
        }
        float closingSpeed=Math.Min(closingLimitX,Math.Min(Math.Abs(error.X)/4,RouteFollower.ApproachSpeedX(model,error.X)));
        float requestedVx=targetVelocity.X + MathF.CopySign(closingSpeed,error.X);
        float maxX=approach?model.HorizontalSpeedFor(requestedVx):.65f;
        float desiredVx = Math.Clamp(requestedVx, -maxX, maxX);
        float desiredAx = (desiredVx - state.Velocity.X) / 1.5f;
        float needed = desiredAx + model.DragX * state.Velocity.X * Math.Abs(state.Velocity.X) - current.X;
        float x = needed / (model.ForceFor(needed) / model.Mass) * 100;
        // Native Engine ignores force <=1%. Cross that threshold for a precise
        // approach, but avoid repeated minimum-thrust pulses once holding quietly.
        float correctionFloor=model.EngineDeadzone*120;
        if (!quiet && Math.Abs(error.X) > .015f && Math.Abs(state.Velocity.X) < .02f && Math.Abs(x) > .001f && Math.Abs(x) < correctionFloor)
            x = MathF.CopySign(correctionFloor, x);
        // Native pump feedback gain is ten; keep the outer position loop slower
        // than tank filling so vertical momentum is removed before changing direction.
        float lag = RouteFollower.BallastResponse(model);
        float maxUp=approach?MathF.Sqrt(1.4f/model.DragY):.4f;
        float maxDown=approach?MathF.Sqrt(5f/model.DragY):.4f;
        float closing=state.Velocity.Y-targetVelocity.Y;
        float verticalError=error.Y;
        // Account for an approaching anchor moving closer during pump response.
        // A port supplies its own closing profile and trims the last few cm.
        bool pumpHold=!verticalClosingSpeed.HasValue && model.HasBallast && !model.DirectVertical;
        if(pumpHold && closing*verticalError>0)
        {
            float lead=closing*model.FillSeconds*.1f;
            verticalError-=Math.Clamp(lead,-Math.Abs(verticalError),Math.Abs(verticalError));
        }
        float desiredVy = Math.Clamp(targetVelocity.Y + (verticalClosingSpeed ?? verticalError / (lag * 2)), -maxDown, maxUp);
        float excess=state.Velocity.Y-desiredVy;
        float drag=model.DragY*state.Velocity.Y*Math.Abs(state.Velocity.Y);
        float demand=drag-excess/lag-current.Y;
        if(pumpHold && closing*excess>0)
        {
            // Use a shorter velocity response to arrest excess motion on slow
            // tanks. Include the braking impulse still missing from the measured
            // water level. Fade both corrections at the target speed and at rest.
            float brakeLag=Math.Max(2,lag*.5f);
            float reserve=Math.Min(Math.Abs(closing),Math.Abs(excess));
            demand-=MathF.CopySign(reserve,excess)*(1/brakeLag-1/lag);
            float missing=PhysicsPredictor.Buoyancy(model,state.WaterVolume)-demand;
            if(missing*excess>0)
                demand-=Math.Clamp(missing*(.1f*model.FillSeconds),-reserve,reserve)/brakeLag;
        }
        float y = PhysicsPredictor.VerticalCommand(model,demand);
        return Vector2.Clamp(new(x, y), new(-100), new(100));
    }
}
