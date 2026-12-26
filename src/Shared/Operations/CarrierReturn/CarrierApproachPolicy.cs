using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal static class CarrierApproachPolicy
{
    internal const float ApproachRadius=14;

    // Retain the approach until the craft leaves the outer radius.
    internal static bool Near(float range,bool approaching)=>
        range<=ApproachRadius+12 || approaching && range<=60;

    // The craft must match the carrier with thrust in reserve to close the
    // gap. Use the actual profile, power, ballast and drive direction. Leave
    // more headroom on restart to avoid switching back and forth at the limit.
    internal static bool MustWait(PhysicsModel model,Vector2 velocity,bool waiting)
    {
        if(!model.CanControlDepth() || !PhysicsPredictor.Finite(velocity))return true;
        float limit=waiting?.70f:.85f;
        return Math.Abs(velocity.X)>model.HorizontalSpeedFor(velocity.X)*limit ||
            Math.Abs(velocity.Y)>model.VerticalSpeedFor(velocity.Y)*limit;
    }

    internal static bool GoalMoved(float range,float displacementSquared)=>
        displacementSquared>MathF.Pow(Math.Clamp(range*.15f,8,50),2);
}
