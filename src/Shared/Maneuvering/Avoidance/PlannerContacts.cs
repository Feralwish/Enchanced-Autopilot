using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Contacts can change course, so they influence the choice between proven
// manoeuvres only. The optional forecast cannot veto the last passage.
internal readonly ref struct PlannerContacts
{
    internal const float Horizon=3;
    private readonly ReadOnlySpan<Vector3> faces;
    private readonly Vector2 min,max;
    private readonly ReadOnlySpan<Vector2> shape;
    internal PlannerContacts(ReadOnlySpan<Vector2> hull,Span<Vector3> buffer)
    {
        shape=hull;
        min=max=hull[0];
        Vector2 centre=default;
        foreach(var p in hull)
        {
            centre+=p;
            min=Vector2.Min(min,p);
            max=Vector2.Max(max,p);
        }
        centre/=hull.Length;
        int n=0;
        for(int i=0;i<hull.Length;i++)
        {
            var a=hull[i];
            var edge=hull[(i+1)%hull.Length]-a;
            if(edge.LengthSquared()<1e-10f)continue;
            var normal=Vector2.Normalize(new Vector2(edge.Y,-edge.X));
            if(Vector2.Dot(normal,centre-a)>0)normal=-normal;
            buffer[n++]=new(normal,Vector2.Dot(normal,a));
        }
        faces=buffer[..n];
    }

    // Clip a relative trajectory against the expanded convex hull. Recording
    // both endpoints in time catches crossings entirely between physics samples.
    private float Exposure(Vector2 a,Vector2 b,float radius,float start,float duration)
    {
        if(Math.Max(a.X,b.X)<min.X-radius || Math.Min(a.X,b.X)>max.X+radius ||
            Math.Max(a.Y,b.Y)<min.Y-radius || Math.Min(a.Y,b.Y)>max.Y+radius)return 0;
        float enter=0,exit=1;
        foreach(var face in faces)
        {
            float da=a.X*face.X+a.Y*face.Y-face.Z-radius;
            float db=b.X*face.X+b.Y*face.Y-face.Z-radius;
            if(da>0 && db>0)return 0;
            if(da>0)enter=Math.Max(enter,da/(da-db));
            else if(db>0)exit=Math.Min(exit,da/(da-db));
            if(enter>=exit)return 0;
        }
        // Face padding rounds out the hull conservatively. On an oblique
        // pass the path normal can separate the disk from a protruding corner.
        var normal=new Vector2(b.Y-a.Y,a.X-b.X);
        float limit=radius*normal.Length(),low=float.PositiveInfinity,high=float.NegativeInfinity;
        foreach(var v in shape)
        {
            float side=Vector2.Dot(v-a,normal);
            low=Math.Min(side,low);
            high=Math.Max(side,high);
        }
        if(low>limit || high< -limit)return 0;
        // Integral of a linearly decreasing weight, with a higher cost
        // for an immediate overlap than for a possible late interception.
        float middle=start+duration*(enter+exit)*.5f;
        return duration*(exit-enter)*Math.Max(0,1-middle/Horizon);
    }

    internal float Risk(ReadOnlySpan<CreatureThreat> contacts,ReadOnlySpan<Vector2> path,
        float step,Vector2 velocity,Vector2 initialVelocity=default)
    {
        double total=0;
        float worst=0;
        float endTime=(path.Length-1)*step;
        foreach(var contact in contacts)
        {
            if(!contact.Aggressive || !GeometrySweep.Finite(contact.Position) ||
                !GeometrySweep.Finite(contact.Velocity) || !float.IsFinite(contact.Radius))continue;
            float radius=contact.BodyClearance;
            Vector2 a=contact.Position-path[0];
            // A contact already carried along on the hull is handled by
            // the encounter controller. Repeatedly steering away here would
            // keep overriding recovery long after the escape window closed.
            if(Vector2.DistanceSquared(contact.Velocity,initialVelocity)<.15f*.15f &&
                ThreatClearance.Distance(shape,a)<=contact.BodyRadius+.0001f)continue;
            float exposure=0;
            bool intersects=false;
            for(int i=1;i<path.Length;i++)
            {
                Vector2 b=contact.Position+contact.Velocity*(i*step)-path[i];
                var pass=Exposure(a,b,radius,(i-1)*step,step);
                exposure+=pass;
                if(pass>0 && !intersects)intersects=Exposure(a,b,contact.BodyRadius,(i-1)*step,step)>0;
                a=b;
            }
            // A quick stop can finish the proof before the horizon.
            if(endTime<Horizon)
            {
                Vector2 end=a+(contact.Velocity-velocity)*(Horizon-endTime);
                float tail=Exposure(a,end,radius,endTime,Horizon-endTime);
                exposure+=tail;
                if(tail>0 && !intersects)intersects=Exposure(a,end,contact.BodyRadius,endTime,Horizon-endTime)>0;
            }
            // A short impact is worse than a long pass inside the margin.
            if(intersects)exposure+=Horizon;
            total+=exposure;
            worst=Math.Max(worst,exposure);
        }
        // Keep the worst encounter prominent. Secondary encounters still
        // matter, but a large group must not multiply the penalty without bound.
        double rest=total-worst;
        return worst+(float)(rest/(1+rest));
    }
}
