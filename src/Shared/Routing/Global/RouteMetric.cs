using System;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Immutable for a search. Units are seconds, including the cost of changing
// velocity. The time without turns or exposure is a lower bound for A*.
// A unit metric keeps geometry-only callers independent of the physics model.
internal readonly record struct RouteMetric(float Forward, float Reverse, float Rise, float Dive,
    float BrakeForward = 0, float BrakeReverse = 0, float BallastResponse = 0)
{
    internal bool Valid => Forward > 0 && Reverse > 0 && Rise > 0 && Dive > 0 &&
        BrakeForward >= 0 && BrakeReverse >= 0 && BallastResponse >= 0 &&
        float.IsFinite(Forward + Reverse + Rise + Dive + BrakeForward + BrakeReverse + BallastResponse);

    internal float Seconds(Vector2 delta)
    {
        if (Forward == 0) return delta.Length();
        float x = delta.X / (delta.X < 0 ? Reverse : Forward);
        float y = delta.Y / (delta.Y < 0 ? Dive : Rise);
        return MathF.Sqrt(x*x + y*y);
    }

    internal bool Directional => BrakeForward > 0 || BrakeReverse > 0 || BallastResponse > 0;

    // The first bend starts at the measured velocity, not at cruise speed.
    // Charge for momentum which the next leg cannot carry. A stopped boat
    // has no inherited heading, and an aligned steady leg has no entry cost.
    internal float Entry(Vector2 velocity,Vector2 leg)
    {
        if (!Directional || velocity.LengthSquared()<.0001f) return 0;
        float duration=Seconds(leg);
        if (!(duration>.0001f)) return 0;
        Vector2 desired=leg/duration;
        float brake=velocity.X<0?BrakeReverse:BrakeForward;
        float speed=Math.Abs(velocity.X);
        float shed=Math.Clamp(speed-desired.X*Math.Sign(velocity.X),0,speed);
        float x=brake>0 && speed>.001f?shed*shed/(2*brake*speed):0;
        float lostY=Math.Max(0,Math.Abs(velocity.Y)-desired.Y*Math.Sign(velocity.Y));
        return Math.Max(x,BallastResponse*Math.Min(1,lostY/(Rise+Dive)));
    }

    internal static float Room(float gap, float preferred)
    {
        if (!(preferred > 0)) return 0;
        float deficit = 1 - Math.Clamp(gap / preferred, 0, 1);
        return 2 * deficit * deficit;
    }

    internal static float Environment(float exposure, float limit = 1000) =>
        float.IsFinite(exposure) ? Math.Clamp(exposure, 0, limit) : limit;

    internal static float Weighted(float seconds, float room, float exposure, float traffic = 0) =>
        seconds * (1 + room + exposure + 6 * traffic);

    // Penalise the part of the incoming velocity that must be shed. A turn
    // through several cells must not be charged as several full stops.
    internal float Turn(Vector2 incoming, Vector2 outgoing)
    {
        if (BrakeForward == 0 && BrakeReverse == 0 && BallastResponse == 0) return 0;
        float before = Seconds(incoming), after = Seconds(outgoing);
        if (before < .001f || after < .001f) return 0;
        float x = incoming.X / before;
        float y = incoming.Y / before;
        float nextX = outgoing.X / after, nextY = outgoing.Y / after;
        float brake = x < 0 ? BrakeReverse : BrakeForward;
        // The extra travel time is lost progress during braking, not the
        // whole braking interval. On a short leg cruise speed is never reached.
        float speed = Math.Abs(x);
        float shed = Math.Clamp(speed - nextX * Math.Sign(x), 0, speed);
        float horizontal = brake > 0 && speed > .001f ? shed * shed / (2 * brake * speed) : 0;
        float vertical = Math.Abs(y - nextY) / (Rise + Dive) * BallastResponse;
        return Math.Min(Math.Max(horizontal, vertical), before + after);
    }
}

// All grid links have one of eight directions. Slot four is the exact,
// potentially off-grid initial connection. Keep tables per search, never global.
internal sealed class GridTravel
{
    internal const int Entry=4, Directions=9;
    internal readonly float[] Time=new float[Directions];
    internal readonly float[] Bend=new float[Directions*Directions];
    private readonly float[] advantage=new float[Directions*Directions];
    internal float TerminalAllowance { get;private set; }
    internal bool Directional {get;private set;}
    internal static int Heading(int dx,int dy)=>Entry+dx+3*dy;
    internal static Vector2 Delta(int d)=>new(d%3-1,d/3-1);
    internal void Set(RouteMetric travel,float step)
    {
        Directional=travel.Directional;
        for(int i=0;i<Directions;i++)
        {
            Time[i]=travel.Seconds(Delta(i)*step);
            if(!Directional)continue;
            for(int j=0;j<Directions;j++)
                Bend[i*Directions+j]=travel.Turn(Delta(i)*step,Delta(j)*step);
        }
        // The last link can be off-grid up to sqrt(5) cells away. Subtract
        // the worst possible overestimate of the 8-way travel time there.
        float inv=1/Math.Min(Math.Min(travel.Forward,travel.Reverse),Math.Min(travel.Rise,travel.Dive));
        TerminalAllowance=0;
        for(int d=0;d<Directions;d+=2)
        {
            if(d==Entry)continue;
            float a=Time[Heading(d%3-1,0)],b=Time[Heading(0,d/3-1)];
            float gradient=Math.Max((Time[d]-a)/b,(Time[d]-b)/a);
            TerminalAllowance=Math.Max(TerminalAllowance,MathF.Sqrt(5)*step*inv*(MathF.Sqrt(1+gradient*gradient)-1));
        }
        if(!Directional)return;
        for(int a=0;a<Directions;a++)
        for(int b=0;b<Directions;b++)
        {
            float gain=0;
            for(int i=0;i<Directions;i++)
                gain=Math.Max(gain,Bend[a*Directions+i]-Bend[b*Directions+i]);
            advantage[a*Directions+b]=gain;
        }
    }

    // With no time-dependent obstacle, a more expensive incoming heading
    // need only survive if it could save the difference on some outgoing edge.
    internal bool Dominated(int best,int candidate,float difference) =>
        best!=Entry && candidate!=Entry && difference>=advantage[best*Directions+candidate]+.00001f;

    internal float LowerBound(Vector2 delta,float step,float straight) =>
        Math.Max(straight,Octile(delta,step)-TerminalAllowance);

    internal float Octile(Vector2 delta,float step)
    {
        float x=Math.Abs(delta.X)/step,y=Math.Abs(delta.Y)/step;
        int dx=delta.X<0?-1:1,dy=delta.Y<0?-1:1;
        return Math.Min(x,y)*Time[Heading(dx,dy)]+
            (x>=y?(x-y)*Time[Heading(dx,0)]:(y-x)*Time[Heading(0,dy)]);
    }
}
