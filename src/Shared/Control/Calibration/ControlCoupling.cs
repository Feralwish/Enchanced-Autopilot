namespace EnhancedAutopilot.Prototype;

// Calibrate the effect of the other helm command from isolated pulses only.
// Diagonal pulses, repeated in a different order, are independent validation.
internal readonly record struct ControlCoupling(float Drive, float Ballast)
{
    internal static float Estimate(ControlResponseCurve primary, float[] other, float[] observed)
    {
        float offset=primary.Output(0), sum=0, energy=0;
        for(int i=0;i<other.Length;i++)
        {
            sum+=other[i]*(observed[i]-offset);
            energy+=other[i]*other[i];
        }
        float slope=energy>0?sum/energy:0;
        return Math.Abs(slope)*other.Max(value=>Math.Abs(value))>1.5f ? slope : 0;
    }

    internal static float Weighted(float[] coefficients,float[] weights)
    {
        float sum=0,weight=0;
        for(int i=0;i<weights.Length;i++)
        {
            sum+=coefficients[i]*weights[i];
            weight+=Math.Abs(weights[i]);
        }
        return sum/weight;
    }

    // Reserve room for compensation anywhere inside the measured rectangle.
    internal float DriveReserve=>65*Math.Abs(Drive);
    internal float BallastReserve=>100*Math.Abs(Ballast);

    internal bool Stable(ControlResponseCurve drive,ControlResponseCurve ballast,float neutral,bool flow)
    {
        if(!float.IsFinite(Drive) || !float.IsFinite(Ballast) ||
            drive.Minimum+DriveReserve > -8 || drive.Maximum-DriveReserve < 8 ||
            ballast.Minimum+BallastReserve > (flow ? -8 : neutral*100-3) ||
            ballast.Maximum-BallastReserve < (flow ? 8 : neutral*100+3))return false;
        if(Drive==0 || Ballast==0)return true;
        // The inverse must converge even on the least responsive segments.
        static float MinSlope(ControlResponseCurve curve)
        {
            var (commands,readings)=curve.Measurements();
            float result=float.MaxValue;
            for(int i=1;i<commands.Length;i++)
                result=Math.Min(result,Math.Abs((readings[i]-readings[i-1])/(commands[i]-commands[i-1])));
            return result;
        }
        return Math.Abs(Drive*Ballast)<.35f*MinSlope(drive)*MinSlope(ballast);
    }

    internal (float X,float Y) Invert(ControlResponseCurve drive,ControlResponseCurve ballast,float force,float water)
    {
        if(Drive==0 && Ballast==0)return (drive.Command(force),ballast.Command(water));
        force=Math.Clamp(force,drive.Minimum+DriveReserve,drive.Maximum-DriveReserve);
        water=Math.Clamp(water,ballast.Minimum+BallastReserve,ballast.Maximum-BallastReserve);
        float x=drive.Command(force), y=ballast.Command(water);
        for(int i=0;i<10;i++)
        {
            float nextX=drive.Command(force-Drive*y);
            float nextY=ballast.Command(water-Ballast*nextX);
            if(Drive==0 || Ballast==0 || Math.Abs(nextY-y)<.001f)return (nextX,nextY);
            x=nextX;y=nextY;
        }
        return (x,y);
    }
}
