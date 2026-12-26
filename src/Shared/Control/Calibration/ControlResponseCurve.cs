namespace EnhancedAutopilot.Prototype;

// Piecewise linear inverse of an observed monotone response. Never extrapolate.
internal sealed class ControlResponseCurve
{
    private readonly float[] inputs, outputs;
    private readonly float[]? probes;
    internal float Minimum => outputs[0];
    internal float Maximum => outputs[^1];
    internal ReadOnlySpan<float> SampleCommands => inputs;
    internal bool Refined => probes!=null;
    internal float[] ProbeCommands() => (probes??inputs).ToArray();
    internal (float[] Commands, float[] Readings) Measurements() => (inputs.ToArray(), outputs.ToArray());

    private ControlResponseCurve(float[] inputs, float[] outputs,float[]? probes=null)
    { this.inputs = inputs; this.outputs = outputs; this.probes=probes; }

    internal static ControlResponseCurve? Fit(float[] commands, float[] readings) => FitWithSpan(commands,readings,12);
    internal static ControlResponseCurve? FitActuator(float[] commands, float[] readings) => FitWithSpan(commands,readings,3);

    // A clipped proportional drive reaches its limit before the first
    // saturated sample. Insert that intersection only if the entire half
    // axis agrees with a line through zero followed by the measured limit.
    // Other motors on the same command can have different, lower limits.
    // Each direction is independent, including a one-way motor's idle side.
    internal static ControlResponseCurve? FitDrive(float[] commands,float[] readings,float fullStroke=100)
    {
        var measured=FitActuator(commands,readings);
        if(measured==null || !commands.Contains(0) || Math.Abs(measured.Output(0))>.01f)return measured;
        List<float>? knees=null;
        foreach(int sign in new[]{-1,1})
        {
            int end=Array.IndexOf(commands,fullStroke*sign);
            if(end<0 || Math.Abs(readings[end])<=.01f)continue;
            float maximum=Math.Abs(readings[end]);
            int samples=0;
            float gain=0,last=0,limit=fullStroke;
            for(int i=0;i<commands.Length;i++)
            {
                float x=commands[i]*sign;
                if(x<=0)continue;
                samples++;
                if(readings[i]==readings[end])limit=Math.Min(limit,x);
                else if(x>last){last=x;gain=readings[i]/commands[i];}
            }
            // A single endpoint could be a soft reduction in gain. Require
            // a second reading at the limit and an independent linear sample.
            // This also preserves legacy five-point profiles.
            if(samples<3 || limit==fullStroke || Math.Abs(gain)*fullStroke<=maximum)continue;
            float knee=readings[end]/gain;
            if(knee*sign<=last || knee*sign>=limit-.001f)continue;
            bool fits=true;
            for(int i=0;i<commands.Length;i++)
                if(commands[i]*sign>0 && Math.Abs(Math.Clamp(gain*commands[i],-maximum,maximum)-readings[i])>.05f)
                    fits=false;
            if(fits)(knees??=new()).Add(knee);
        }
        if(knees==null)return measured;
        return FitWithSpan([..commands,..knees],[..readings,..knees.Select(x=>measured.Output(MathF.CopySign(fullStroke,x)))],
            3,measured.inputs);
    }

    private static ControlResponseCurve? FitWithSpan(float[] commands, float[] readings,float minimumSpan,float[]? probes=null)
    {
        if (commands.Length < 3 || commands.Length != readings.Length ||
            commands.Any(value => !float.IsFinite(value)) || readings.Any(value => !float.IsFinite(value)))
            return null;
        var points = commands.Zip(readings).OrderBy(point => point.First).ToArray();
        if (points[0].Second > points[^1].Second) Array.Reverse(points);
        for (int i = 1; i < points.Length; i++)
            if (points[i].First == points[i - 1].First || points[i].Second + .25f < points[i - 1].Second)
                return null;
        if (points[^1].Second - points[0].Second < minimumSpan) return null;
        var values = points.Select(point => point.Second).ToArray();
        for (int i = 1; i < values.Length; i++) values[i] = Math.Max(values[i - 1], values[i]);
        return new(points.Select(point => point.First).ToArray(), values,probes);
    }

    // A speed input specifies flow, not water level. Reproduce the target-level
    // pump regulator using measured tank water and only the calibrated authority.
    internal static float FlowRequest(float target,float water,float volume,float authority)
    {
        if(!(volume>0) || !float.IsFinite(volume) || !float.IsFinite(water) ||
            !float.IsFinite(target) || !float.IsFinite(authority))return 0;
        float nativeFlow = MathF.Round(Math.Clamp((target-water/volume)*1000,-100,100));
        return nativeFlow * (Math.Clamp(authority,0,100)/100);
    }

    internal float Command(float output)
    {
        float target=Math.Clamp(output,Minimum,Maximum);
        // A dead zone or limiter can map several helm positions to the same
        // output. Prefer the least deflected one, especially while stopped.
        for(int i=1;i<outputs.Length;i++)
        {
            if(outputs[i]!=target || outputs[i-1]!=target)continue;
            int last=i;
            while(last+1<outputs.Length && outputs[last+1]==target)last++;
            return Math.Clamp(0,Math.Min(inputs[i-1],inputs[last]),Math.Max(inputs[i-1],inputs[last]));
        }
        return Interpolate(target, outputs, inputs);
    }

    internal float Output(float input) => inputs[0] < inputs[^1]
        ? Interpolate(input, inputs, outputs)
        : Interpolate(input, inputs, outputs, descending: true);

    private static float Interpolate(float value, float[] axis, float[] result, bool descending = false)
    {
        for (int i = 1; i < axis.Length; i++)
        {
            if (descending ? value < axis[i] : value > axis[i]) continue;
            float span = axis[i] - axis[i - 1];
            float fraction = span == 0 ? 0 : Math.Clamp((value - axis[i - 1]) / span, 0, 1);
            return result[i - 1] + (result[i] - result[i - 1]) * fraction;
        }
        return result[^1];
    }
}
