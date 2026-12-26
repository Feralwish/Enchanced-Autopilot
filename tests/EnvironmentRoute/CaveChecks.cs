using System.Numerics;
using EnhancedAutopilot.Prototype;

internal static class CaveChecks
{
    internal static void Run(Vector2[] hull, Action<bool,string> check)
    {
        var cave = CaveBounds.FromDisplay(-1200, 800, 900, -400);
        var inverted = CaveBounds.FromDisplay(-1200, -400, 900, 800);
        Vector2[] old = [new(-12,-4), new(9,-4), new(9,8), new(-12,8)];
        check(cave.Polygon().SequenceEqual(new Vector2[]{new(-12,8),new(9,8),new(9,-4),new(-12,-4)}),
            "survey keeps display-space vertex order");
        check(inverted.Polygon().SequenceEqual(old), "survey supports the opposite orientation");
        bool Prior(Vector2 point)
        {
            for (int i=0; i<4; i++)
                if (GeometrySweep.Intersects(hull,point,point,new(old[i],old[(i+1)%4],default),0,0,.75f)) return false;
            return !(point.X >= -12 && point.X <= 9 && point.Y >= -4 && point.Y <= 8);
        }
        int samples = 0;
        for (int x=-76; x<=68; x++)
        for (int y=-32; y<=48; y++)
        {
            var point = new Vector2(x/4f,y/4f);
            var expected = Prior(point);
            check(cave.Clear(hull,point)==expected && inverted.Clear(hull,point)==expected,
                "same cave clearance at interior, edge, corner and open water");
            samples++;
        }
        long start = GC.GetAllocatedBytesForCurrentThread();
        int safe = 0;
        for (int i=0; i<10000; i++)
            if (cave.Clear(hull,new(14+i%2,0))) safe++;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        check(safe == 5000 && bytes == 0, "alternating blocked and clear cave positions allocate no heap storage");
        Console.WriteLine($"Cave clearance: {samples} positions in both orientations, {bytes} bytes per 10000 probes");
    }
}
