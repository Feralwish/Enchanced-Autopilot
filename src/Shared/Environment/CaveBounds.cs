using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Both the global survey and local crew berths use native cave rectangles.
// Keep the original vertex order in the survey. A placement probe needs no heap array.
internal readonly record struct CaveBounds(float Left, float Top, float Right, float Bottom)
{
    internal static CaveBounds FromDisplay(float left, float top, float right, float bottom) =>
        new(left / 100f, top / 100f, right / 100f, bottom / 100f);

    internal Vector2[] Polygon() => [new(Left, Top), new(Right, Top), new(Right, Bottom), new(Left, Bottom)];

    internal bool Clear(ReadOnlySpan<Vector2> hull, Vector2 position)
    {
        float lo = Math.Min(Top, Bottom), hi = Math.Max(Top, Bottom);
        if (position.X >= Left && position.X <= Right && position.Y >= lo && position.Y <= hi) return false;
        ReadOnlySpan<Vector2> corners = stackalloc Vector2[4]
            { new(Left, lo), new(Right, lo), new(Right, hi), new(Left, hi) };
        for (int i = 0; i < 4; ++i)
            if (GeometrySweep.Intersects(hull, position, position,
                new(corners[i], corners[(i + 1) % 4], Vector2.Zero), 0, 0, .75f)) return false;
        return true;
    }
}
