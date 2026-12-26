using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal static class RouteFollower
{
    internal static float BallastResponse(PhysicsModel model) =>
        Math.Max(2, model.FillSeconds * .3f)+model.SignalDelayY;
    internal static float VerticalReaction(PhysicsModel model,PhysicsState state) =>
        Math.Max(BallastResponse(model),model.BallastReversalDelay(state)+model.SignalDelayY);

    // Reserve the controller response distance before spending the rest on
    // braking. A fast drive may have much less thrust in the opposite direction.
    // Apply this only to a stopping target, never to an intermediate waypoint.
    internal const float EngineReaction=2;
    internal static float ApproachSpeedX(PhysicsModel model,float distance) =>
        ApproachSpeed(Math.Abs(distance),model.ForceFor(-distance)/model.Mass*.8f,EngineReaction+model.SignalDelayX);
    // The positive root of d = v*t + v²/(2*a), rationalised so subtraction
    // cannot yield a negative speed limit in the last millimetres.
    internal static float ApproachSpeed(float distance,float acceleration,float reaction)
        =>distance>0 && acceleration>0 ? 2*distance/(MathF.Sqrt(reaction*reaction+2*distance/acceleration)+reaction) : 0;

    // At the sustainable speed of a sagging grid full available drive
    // balances drag. Above it the vessel already decelerates at that drive.
    // Never use this for a turn, a requested slowdown or a stopping target.
    internal static bool SustainThroughLeg(PhysicsModel model,PhysicsState state,Vector2 offset,Vector2 desired)
    {
        float speed=state.Velocity.X;
        if(!model.SupplyLimited || speed*offset.X<=0 || speed*desired.X<=0)return false;
        float sustainable=model.HorizontalSpeedFor(speed);
        return Math.Abs(speed)>sustainable && Math.Abs(desired.X)>=sustainable*.9999f &&
            Math.Abs(offset.X)>model.BrakingReserveX(state)+Math.Abs(speed)*(EngineReaction+model.SignalDelayX);
    }

    public static Vector2 Command(PhysicsModel model, PhysicsState state, Vector2 offset, float speedScale = 1,
        Vector2? corridorVelocity=null,Vector2 current=default)
    {
        if (!model.CanPredict || !state.IsFinite || !PhysicsPredictor.Finite(offset)) return PhysicsPredictor.BrakeCommand(model,state);
        float maxX = model.HorizontalSpeedFor(offset.X) * speedScale;
        float vx = corridorVelocity?.X*speedScale ?? Math.Clamp(offset.X / 4, -maxX, maxX);
        float ax = (vx - state.Velocity.X) / 1.5f + model.DragX * state.Velocity.X * Math.Abs(state.Velocity.X) - current.X;
        float x = ax / (model.ForceFor(ax) / model.Mass) * 100;
        float lag = BallastResponse(model);
        float maxUp = MathF.Sqrt(1.4f / model.DragY) * speedScale;
        float maxDown = MathF.Sqrt(5f / model.DragY) * speedScale;
        float vy = corridorVelocity?.Y*speedScale ?? Math.Clamp(offset.Y / (lag * 3), -maxDown, maxUp);
        float ay = (vy - state.Velocity.Y) / lag + model.DragY * state.Velocity.Y * Math.Abs(state.Velocity.Y) - current.Y;
        float y = PhysicsPredictor.VerticalCommand(model,ay);
        return Vector2.Clamp(new(x,y),new(-100),new(100));
    }
}
