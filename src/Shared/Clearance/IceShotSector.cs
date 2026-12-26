using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// A finite sector from the muzzle to the nominated surface, including every
// direction the native spread can produce. All coordinates share a body's frame.
internal readonly struct IceShotSector
{
    private readonly Vector2 origin, direction, left, right;
    private readonly float rangeSquared, cosine;

    internal IceShotSector(Vector2 origin, Vector2 direction, float range, float spreadDegrees)
    {
        this.origin=origin;
        this.direction=direction;
        rangeSquared=range*range;
        float half=Math.Clamp(Math.Abs(spreadDegrees),0,360)*MathF.PI/360;
        cosine=MathF.Cos(half);
        var side=new Vector2(-direction.Y,direction.X)*MathF.Sin(half);
        left=(direction*cosine+side)*range;
        right=(direction*cosine-side)*range;
    }

    internal bool Intersects(ReadOnlySpan<Vector2> polygon)
    {
        // Native exterior wall fixtures are convex. Check the muzzle itself as
        // well as edges, including corners lying between the two spread rays.
        bool positive=false,negative=false;
        for(int i=0;i<polygon.Length;i++)
        {
            var a=polygon[i]-origin;
            var b=polygon[(i+1)%polygon.Length]-origin;
            var edge=b-a;
            float side=Cross(edge,-a);
            positive|=side>0;
            negative|=side<0;
            float lengthSquared=edge.LengthSquared();
            if(lengthSquared<=0)continue;
            var closest=a+edge*Math.Clamp(Vector2.Dot(-a,edge)/lengthSquared,0,1);
            if(closest.LengthSquared()>rangeSquared)continue;
            if(Contains(closest)||Contains(a)||Contains(b)||
                CrossesRay(a,edge,left)||CrossesRay(a,edge,right))return true;
        }
        return polygon.Length>=3 && !(positive&&negative);
    }

    private bool Contains(Vector2 point)
    {
        float squared=point.LengthSquared();
        return squared<=rangeSquared&&Vector2.Dot(point,direction)>=cosine*MathF.Sqrt(squared);
    }

    private static bool CrossesRay(Vector2 start,Vector2 edge,Vector2 ray)
    {
        float determinant=Cross(ray,edge);
        if(Math.Abs(determinant)<1e-8f)return false;
        float t=Cross(start,edge)/determinant,u=Cross(start,ray)/determinant;
        return t>=0&&t<=1&&u>=0&&u<=1;
    }

    private static float Cross(Vector2 a,Vector2 b)=>a.X*b.Y-a.Y*b.X;
}
