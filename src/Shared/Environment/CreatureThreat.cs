using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal enum ThreatKind { Ignored, Attacker, MissionTarget }

internal readonly record struct CreatureThreat(Vector2 Position, Vector2 Velocity, float Radius, int Id = 0,
    bool Aggressive=false,bool MissionTarget=false)
{
    // Survey radii include a five-metre observation buffer, not part of the body.
    internal float BodyRadius=>Math.Max(.5f,Radius-5);
    internal float BodyClearance=>BodyRadius+.75f;
    public ThreatKind Kind => MissionTarget ? ThreatKind.MissionTarget : Aggressive ? ThreatKind.Attacker : ThreatKind.Ignored;
}
internal static class ThreatClearance
{
    public static float Risk(ReadOnlySpan<Vector2> hull, Vector2 vessel, CreatureThreat threat, float time)
    {
        if(time>6)return 0; // Re-evaluate live movement; do not extrapolate AI attacks for 25 seconds.
        Vector2 point=threat.Position+threat.Velocity*time-vessel;
        return Math.Clamp(1-Distance(hull,point)/Math.Max(.1f,threat.Radius),0,1);
    }
    public static float Distance(ReadOnlySpan<Vector2> hull,Vector2 point)
        =>Math.Max(0,SignedDistance(hull,point));
    internal static float SignedDistance(ReadOnlySpan<Vector2> hull,Vector2 point)
    {
        float distance=float.PositiveInfinity;bool positive=false,negative=false;
        for(int i=0;i<hull.Length;i++)
        {
            Vector2 a=hull[i],side=hull[(i+1)%hull.Length]-a;
            float cross=side.X*(point.Y-a.Y)-side.Y*(point.X-a.X);
            positive|=cross>0;negative|=cross<0;
            float t=side.LengthSquared()>0?Math.Clamp(Vector2.Dot(point-a,side)/side.LengthSquared(),0,1):0;
            distance=Math.Min(distance,Vector2.Distance(point,a+side*t));
        }
        if(!(positive && negative))distance=-distance;
        return distance;
    }
}

// Keep the existing short list for consumers which only need nearby actors.
// Navigation must also see distant crossings. Only a crowded scan needs a
// second buffer, and it is reused by this helm on the next survey.
internal static class ContactSurvey
{
    internal const int NearbyCount=16;
    internal static ReadOnlySpan<CreatureThreat> ForMotion(ReadOnlySpan<CreatureThreat> nearby,
        ReadOnlySpan<CreatureThreat> overflow)=>overflow.IsEmpty?nearby:overflow;

    internal static void Record(List<CreatureThreat> nearby,ref List<CreatureThreat>? all,
        CreatureThreat contact,Vector2 position)
    {
        if(nearby.Count<NearbyCount){nearby.Add(contact);return;}
        all??=new(NearbyCount*2);
        if(all.Count==0)all.AddRange(nearby);
        all.Add(contact);
        int far=0;
        for(int i=1;i<nearby.Count;i++)
            if(Vector2.DistanceSquared(nearby[i].Position,position)>Vector2.DistanceSquared(nearby[far].Position,position))far=i;
        if(Vector2.DistanceSquared(contact.Position,position)<Vector2.DistanceSquared(nearby[far].Position,position))
            nearby[far]=contact;
    }
}
