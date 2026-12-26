using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static class GameVector
{
    internal static NVector Num(XVector v) => new(v.X, v.Y);
    internal static XVector Xna(NVector v) => new(v.X, v.Y);
}
