using EnhancedAutopilot.Prototype;
using System.Numerics;

internal static class PassageEstimateChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var road=new PassageEstimate();
        Vector2[] pathThroughIce=[new(0,0),new(100,0)];
        road.Sample(0,100,4,false,false,pathThroughIce);
        road.Sample(1,96,4,false,false,pathThroughIce);
        check(road.Read(true).Seconds==24 && !road.Due(1.1,false) && road.Due(1.1,false,true),
            "a newly conditional route invalidates a plausible ETA immediately");
        road.Sample(1.1,95.6f,4,false,false,pathThroughIce,true);
        road.Sample(3,88,4,false,false,pathThroughIce,true);
        check(road.Read(true)==new LegReading(88,-1,12) && road.Read(false)==LegReading.Unknown,
            "a conditional passage measures distance and progress without promising arrival");
        check(!road.Due(3.1,false,true) && road.Due(3.1,false),
            "opening the passage triggers an immediate fresh observation");
        road.Sample(3.1,88,1,false,false,pathThroughIce.ToArray());
        check(road.Read(true)==new LegReading(88,-1,12),"same geometry does not revive pre-obstruction ETA");
        road.Sample(4.1,87,1,false,false,pathThroughIce);
        check(road.Read(true)==new LegReading(87,87,13),"only post-opening movement determines the new ETA");

        // Mule, 20261216-010832-07410a5e5d13. Distances reconstructed from
        // MissionNodes and GeometryIndex on detailed frames after power recovery.
        (double Time,float Left,float Speed)[] departure=[
            (14.517,810.2655f,.39603f),(15.600,809.8286f,.47201f),(16.683,809.2150f,.70388f),
            (17.767,808.3263f,1.07621f),(18.850,807.1032f,1.42721f),(19.933,805.6106f,1.67170f),
            (21.017,803.8720f,1.85778f),(22.100,801.9196f,2.00651f)];
        var estimate=new PassageEstimate();
        foreach(var sample in departure)
        {
            estimate.Sample(sample.Time,sample.Left,sample.Speed,false,false);
            check(estimate.Read(true).Seconds<0,"do not extrapolate the first acceleration to the whole route");
        }
        for(int i=1;i<=8;i++)estimate.Sample(22.1+i,801.9196f-2*i,2,false,false);
        check(Math.Abs(estimate.Read(true).Seconds-393)<=8,"steady travel after acceleration establishes an ETA within 2 percent");

        static PassageEstimate Cruise()
        {
            var meter=new PassageEstimate();
            for(int i=0;i<=16;i++)meter.Sample(i*.5,600-i*2.5f,5,false,false);
            return meter;
        }

        var turn=Cruise();
        var power=Cruise();
        int peak=0;
        for(int i=1;i<=28;i++)
        {
            float left=560-Math.Min(i,12)*.125f-Math.Max(i-12,0)*2.5f;
            turn.Sample(8+i*.5,left,5,false,false);
            int eta=turn.Read(true).Seconds;
            check(eta>0,"visible ETA survives a short turning manoeuvre");
            peak=Math.Max(eta,peak);
            power.Sample(8+i*.5,560-i*.5f,1,false,false);
        }
        check(peak is >112 and <224,"a temporary cross-track turn must not multiply the ETA");
        check(power.Read(true).Seconds is >=480 and <=546,"sustained loss of propulsion must expose the longer passage");

        var stopped=Cruise();
        for(int i=1;i<=10;i++)stopped.Sample(8+i*.5,560,0,false,false);
        check(stopped.Read(true).Seconds<0,"uncommanded standstill expires the countdown");
        stopped.Sample(13.5,557.5f,5,false,false);
        stopped.Sample(14,555,5,false,false);
        check(stopped.Read(true).Seconds==111,"restart measures current progress without extrapolating the previous stop");
        stopped.Sample(14.5,555,0,true,false);
        check(stopped.Read(true).Seconds<0,"power hold immediately clears the ETA");
        stopped.Sample(16,555,0,false,false);
        stopped.Sample(17,554,1,false,false);
        check(stopped.Read(true).Seconds==554,"after power hold use the new available rate");

        var path=new[]{Vector2.Zero,new Vector2(100,0)};
        var leg=new PassageEstimate();
        leg.Sample(0,100,2,false,false,path);
        leg.Sample(1,98,2,false,false,path.ToArray());
        check(leg.Read(true).Seconds==49,"an equivalent replacement preserves the estimate");
        var shorter=new[]{new Vector2(1,1),new Vector2(100,0)};
        leg.Sample(1.5,96,2,false,false,shorter);
        check(leg.Read(true) is {Seconds:-1,Percent:2},"small path changes cannot add false distance");
        leg.Sample(2.5,94,2,false,false,shorter);
        check(leg.Read(true).Seconds==47,"an actual new leg can supply its own speed");

        var limits=new PassageEstimate();
        limits.Sample(0,86402,1,false,false);
        limits.Sample(1,86401,1,false,false);
        check(limits.Read(true).Seconds<0,"an estimate outside the wire range cannot claim a one-day journey");
        limits.Sample(2,86400,1,false,false);
        check(limits.Read(true).Seconds==86400,"the largest encodable countdown is still valid");

        var lateral=new PassageEstimate();
        for(int i=0;i<8;i++)lateral.Sample(i,100-i*.5f,3,false,false);
        check(lateral.Read(true).Seconds==193,"persistent slow advance across the course measures the full delay");
        for(int i=8;i<12;i++)lateral.Sample(i,96.5f+(i-7),3,false,false);
        check(lateral.Read(true).Seconds<0,"retreat cannot continue a countdown");

        var ripple=new PassageEstimate();
        float remaining=600;
        for(int i=0;i<60;i++)
        {
            float speed=i%2==0?3:5;
            if(i>0)remaining-=speed*.5f;
            ripple.Sample(i*.5,remaining,speed,false,false);
            if(i>12)check(Math.Abs(ripple.Read(true).Seconds-remaining/4)<=2,
                "alternating propulsion retains a useful average countdown");
        }
    }
}
