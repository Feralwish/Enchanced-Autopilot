using Barotrauma.Items.Components;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal static class DriveDirection
{
    // Engine.Update and GetRotatedVector each mirror a flipped, steerable
    // mount once. These cancel. The vessel's mirror remains in world space.
    internal static Vector2 World(Engine engine)
    {
        float sign=engine.Item.Submarine.FlippedX ? -1 : 1;
        if (engine.turret==null && !engine.RotationAffectsThrustDirection)
            return new(sign,0);
        float angle=engine.Rotation;
        if(!float.IsFinite(angle))return Vector2.Zero;
        if(angle==0)return new(sign,0);
        var (sin,cos)=MathF.SinCos(-angle);
        return new(sign*cos,sign*sin);
    }

    // Measurements are normalized for the helm's velocity_x_out inversion.
    // Apply this factor once to convert the normalized signal back to force.
    internal static Vector2 ForHelm(Engine engine,bool flipped) =>
        flipped ? -World(engine) : World(engine);

    internal static bool CanReverse(Engine engine) => engine.AllowBackwardsThrust;

    internal static bool IsStandard(Engine engine) =>
        CanReverse(engine) && engine.turret==null &&
        ForHelm(engine,engine.Item.Submarine.FlippedX).X>.99999f;
}
