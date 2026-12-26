using System.Numerics;
namespace EnhancedAutopilot.Prototype;

// Native turret angles are clockwise radians; offsets and range are simulation units.
internal readonly record struct WeaponSector(int Id, Vector2 Offset, Vector2 MuzzleOffset,
    float Minimum, float Maximum, float Range, float Readiness = 1)
{
    public float AimQuality(Vector2 vessel, Vector2 target)
    {
        Vector2 relative=target-vessel-Offset;
        float center=(Minimum+Maximum)*.5f;
        float angle=-MathF.Atan2(relative.Y,relative.X);
        float delta=MathF.IEEERemainder(angle-center,MathF.Tau);
        float outside=Math.Max(0,Math.Abs(delta)-Math.Max(0,(Maximum-Minimum)*.5f));
        float distance=relative.Length();
        return 1-outside/MathF.PI-Math.Max(0,distance-Range)/Math.Max(1,Range);
    }
    public bool Covers(Vector2 vessel, Vector2 target)=>AimQuality(vessel,target)>=.999f;
}
internal static class WeaponVisibility
{
    public static bool Clear(WeaponSector gun,Vector2 vessel,Vector2 target,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,float time)
    {
        Vector2 muzzle=vessel+gun.MuzzleOffset;
        Vector2 delta=target-muzzle;
        if(delta.LengthSquared()<.0001f)return false;
        // Skip the barrel mounting depth only, then reject shooting through our own hull.
        Vector2 start=muzzle+Vector2.Normalize(delta)*Math.Min(2,delta.Length()*.5f);
        if(GeometrySweep.Intersects(hull,vessel,vessel,new(start,target,Vector2.Zero),0,0,0))return false;
        foreach(var edge in edges)
            // Navigation exclusions have no physical body to stop a projectile.
            if(!edge.ShipOnly &&
                Intersects(start,target,edge.A+edge.Velocity*time,edge.B+edge.Velocity*time))return false;
        return true;
    }
    private static float Cross(Vector2 a,Vector2 b)=>a.X*b.Y-a.Y*b.X;
    private static bool Intersects(Vector2 a,Vector2 b,Vector2 c,Vector2 d)
    {
        Vector2 ab=b-a,cd=d-c;float denominator=Cross(ab,cd);
        if(Math.Abs(denominator)<1e-7f)
        {
            if(Math.Abs(Cross(c-a,ab))>1e-5f)return false;
            float length=ab.LengthSquared();if(length<1e-8f)return false;
            float t0=Vector2.Dot(c-a,ab)/length,t1=Vector2.Dot(d-a,ab)/length;
            return Math.Max(Math.Min(t0,t1),0)<=Math.Min(Math.Max(t0,t1),1);
        }
        float t=Cross(c-a,cd)/denominator,u=Cross(c-a,ab)/denominator;
        return t>=0 && t<=1 && u>=0 && u<=1;
    }
}
