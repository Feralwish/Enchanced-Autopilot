using System;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

public static class GeometryHull
{
    public static Vector2[] BuildColliderHull(ReadOnlySpan<Vector2> vertices)
    {
        var points=vertices.ToArray().Distinct().OrderBy(p=>p.X).ThenBy(p=>p.Y).ToArray();
        if(points.Length<3 || points.Any(p=>!GeometrySweep.Finite(p)))return Array.Empty<Vector2>();
        var hull=new List<Vector2>(points.Length*2);
        static float Cross(Vector2 a,Vector2 b,Vector2 c)=>(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
        foreach(var point in points)
        {
            while(hull.Count>=2 && Cross(hull[^2],hull[^1],point)<=0)hull.RemoveAt(hull.Count-1);
            hull.Add(point);
        }
        int lower=hull.Count;
        for(int i=points.Length-2;i>=0;i--)
        {
            var point=points[i];
            while(hull.Count>lower && Cross(hull[^2],hull[^1],point)<=0)hull.RemoveAt(hull.Count-1);
            hull.Add(point);
        }
        hull.RemoveAt(hull.Count-1);
        return hull.Count<=32 ? hull.ToArray() : BuildConservativeHull(vertices,32);
    }

    /// <summary>
    /// Outer support polygon, never an inscribed vertex simplification. Cache until vessel/docking changes.
    /// Input/output coordinates share the same origin. Sixteen support directions bound SAT work.
    /// </summary>
    public static Vector2[] BuildConservativeHull(ReadOnlySpan<Vector2> vertices, int maximumVertices = 16)
    {
        if (vertices.Length < 3) return Array.Empty<Vector2>();
        int count = Math.Clamp(maximumVertices, 4, 32);
        Span<Vector2> normals = stackalloc Vector2[count];
        Span<float> distances = stackalloc float[count];
        for (int i = 0; i < count; i++)
        {
            float angle = 2 * MathF.PI * i / count;
            Vector2 normal = normals[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            float support = float.NegativeInfinity;
            foreach (Vector2 vertex in vertices)
            {
                if (!GeometrySweep.Finite(vertex)) return Array.Empty<Vector2>();
                support = MathF.Max(support, Vector2.Dot(vertex, normal));
            }
            distances[i] = support;
        }
        Vector2[] result = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            int next = (i + 1) % count;
            Vector2 a = normals[i], b = normals[next];
            float determinant = a.X * b.Y - a.Y * b.X;
            result[i] = new Vector2((distances[i] * b.Y - a.Y * distances[next]) / determinant,
                (a.X * distances[next] - distances[i] * b.X) / determinant);
            if (!GeometrySweep.Finite(result[i])) return Array.Empty<Vector2>();
        }
        return result;
    }
}
