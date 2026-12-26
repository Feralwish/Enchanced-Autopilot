namespace EnhancedAutopilot.Prototype;

// A multiplying circuit can reduce auxiliary thrust as speed increases.
// Fit force = command * max(0, 1 - k * |speed|). The circuit can be a few ticks
// behind the physics snapshot, so each reading bounds k over a speed interval.
internal sealed class SpeedGovernor
{
    private float low,high=1,previous;
    private bool sampled,forward,reverse;
    private int evidence;
    internal bool Confirmed => forward && reverse && evidence>=3 && low>0 && low<=high && high-low<.035f;
    internal float Loss => Confirmed ? (low+high)*.5f : 0;

    internal void Observe(float command,float force,float speed,double phaseTime,bool powered)
    {
        float start=sampled?previous:speed;
        previous=speed;
        sampled=true;
        if(phaseTime<.18 || low>high)return;
        if(!float.IsFinite(force) || !float.IsFinite(speed) || !float.IsFinite(start) ||
            (command==0 ? Math.Abs(force)>2 : powered && command*force<0 && Math.Abs(force)>2))
        {
            high=-1;
            return;
        }
        if(command==0)return;
        forward|=command>0 && force>2;
        reverse|=command<0 && force< -2;
        float a=Math.Min(Math.Abs(start),Math.Abs(speed)),b=Math.Max(Math.Abs(start),Math.Abs(speed));
        if(start*speed<0)a=0;
        float loss=1-force/command, margin=1.5f/Math.Abs(command);
        if(b>.001f)low=Math.Max(low,(loss-margin)/b);
        else if(loss>margin)high=-1;
        // A clipped zero proves only a minimum loss. It cannot provide an
        // upper bound or independently identify the gain on the linear part.
        if(Math.Abs(force)>1.5f)
        {
            if(a>.001f)high=Math.Min(high,(loss+margin)/a);
            if(loss>margin && a>.1f)evidence++;
        }
    }

    internal static bool Matches(float loss,float speed,float lower,float upper,float received)
    {
        float factor=Math.Max(0,1-loss*Math.Abs(speed));
        return received>=lower*factor-4 && received<=upper*factor+4;
    }
}

// A second family of feedback circuits subtracts a speed signal, optionally
// only above a throttle threshold. The threshold is bracketed by observed
// settings. Inside an unsampled gap accept only one of the two measured laws.
internal readonly record struct SpeedCorrection(float Gain,float Through,float From,bool Continuous=false)
{
    internal bool Valid=>float.IsFinite(Gain) && Math.Abs(Gain)>0 &&
        (Continuous?Gain is >0 and <=25 && Through==0 && From==0:Through>=0 && Through<From && From<=100);

    internal bool Matches(float speed,float lower,float upper,float received)
    {
        if(!Valid || !float.IsFinite(received) || !float.IsFinite(speed))return false;
        float offset=Gain*speed;
        bool In(float a,float b,float delta)=>a<=b &&
            received>=Math.Clamp(a-delta,-100,100)-4 &&
            received<=Math.Clamp(b-delta,-100,100)+4;
        if(Continuous)return In(lower,upper,offset);
        return In(Math.Max(lower,-From+.001f),Math.Min(upper,From-.001f),0) ||
            In(lower,Math.Min(upper,-Through-.001f),offset) ||
            In(Math.Max(lower,Through+.001f),upper,offset);
    }
}

internal sealed class SpeedCorrectionTrial
{
    private readonly List<(float Command,float Speed,float Force)> readings=new();
    private readonly List<(float Command,float Speed,float Force)> all=new();
    private bool zeroOffset;
    private bool invalid;
    internal SpeedCorrection Result {get; private set;}
    internal bool Confirmed=>Result.Valid;
    internal void Observe(float command,float force,float speed,double phaseTime,bool powered)
    {
        if(invalid || phaseTime<.18 || !powered)return;
        if(!float.IsFinite(force) || !float.IsFinite(speed) || !float.IsFinite(command) ||
            Math.Abs(force)>100.1f || all.Count>=384)
        {invalid=true;Result=default;return;}
        all.Add((command,speed,force));
        zeroOffset|=command==0 && Math.Abs(force)>2;
        if(zeroOffset)
        {
            Result=FitContinuous();
            return;
        }
        if(command==0)return;
        readings.Add((command,speed,force));
        Result=Fit(false);
        if(!Confirmed)Result=Fit(true);
    }

    // A continuous speed damper actively brakes on zero input. Prove the
    // same positive gain on both signs and at a changing speed, including
    // neutral. Clipped observations constrain the fit but cannot set it.
    private SpeedCorrection FitContinuous()
    {
        double sum=0,magnitude=0;
        int samples=0;
        bool positive=false,negative=false,varied=false;
        float? previous=null;
        float priorCommand=0;
        foreach(var (command,speed,force) in all)
        {
            if(Math.Abs(force)>=99.8f){previous=null;continue;}
            if(previous is float last && command==priorCommand && Math.Abs(speed-last)>.09f)varied=true;
            previous=speed;priorCommand=command;
            positive|=command>5 && force>2;
            negative|=command< -5 && force< -2;
            sum+=speed*(command-force);
            magnitude+=speed*speed;
            samples++;
        }
        if(samples<6 || !varied || !positive || !negative || magnitude<.2)return default;
        float gain=(float)(sum/magnitude);
        if(gain is not (>0 and <=25))return default;
        foreach(var (command,speed,force) in all)
            if(Math.Abs(Math.Clamp(command-speed*gain,-100,100)-force)>.85f)return default;
        return new(gain,0,0,true);
    }

    // At low speed a reversing probe can clip at -100 while the other
    // reverse readings move by less than two points. Accept smaller signals
    // only if a fixed command tracks a change of speed and every sample is
    // consistent with the same gain to a much tighter tolerance.
    private SpeedCorrection Fit(bool smallSignal)
    {
        float margin=smallSignal?.4f:2;
        double sum=0,magnitude=0;
        int evidence=0;
        float from=float.PositiveInfinity;
        foreach(var (command,speed,force) in readings)
        {
            float difference=command-force;
            // Clipping constrains the fit but cannot identify its gain.
            if(Math.Abs(speed)<=.1f || Math.Abs(difference)<=(smallSignal?margin:1) || Math.Abs(force)>=99.8f)continue;
            sum+=speed*difference;
            magnitude+=speed*speed;
            evidence++;
            from=Math.Min(from,Math.Abs(command));
        }
        if(evidence<3 || magnitude<.2)return default;
        float gain=(float)(sum/magnitude),through=0;
        bool positive=false,negative=false,tracked=false;
        for(int i=0;i<readings.Count;i++)
        {
            var (request,velocity,actual)=readings[i];
            bool direct=Math.Abs(request-actual)<=margin;
            float predicted=Math.Clamp(request-gain*velocity,-100,100);
            if(Math.Abs(request)<from)
            {
                if(!direct)return default;
                // Near zero speed the two laws are indistinguishable.
                if(Math.Abs(request-predicted)>margin)
                    through=Math.Max(through,Math.Abs(request));
                continue;
            }
            if(Math.Abs(predicted-actual)>(smallSignal?.3f:3))return default;
            if(smallSignal && Math.Abs(actual)>=99.8f)continue;
            if(smallSignal && i>0)
            {
                var previous=readings[i-1];
                float change=gain*(velocity-previous.Speed);
                if(request==previous.Command && Math.Abs(previous.Force)<99.8f && Math.Abs(change)>.35f &&
                    Math.Abs(previous.Force-actual-change)<.15f)tracked=true;
            }
            if(direct)continue;
            positive|=request>0;
            negative|=request<0;
        }
        return positive && negative && (!smallSignal || tracked)?new(gain,through,from):default;
    }
}
