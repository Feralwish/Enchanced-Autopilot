using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// A flooded ballast can fill through valves even when its pump only ever drains.
// The water_% signal refers to the sensor's own hull. Linked compartments
// at other elevations contribute to buoyancy, but not to this measurement.
internal sealed class ValveBallast(Pump pump, Door[] valves)
{
    private const float Tolerance = 3.5f;
    private const float Evidence = 1.5f;
    private const double SettleSeconds = .3;
    private readonly Hull? hull = pump.Item.CurrentHull;
    private float target = float.NaN, upper, previous, origin, stableLevel;
    private int phase, previousFlow, measuring;
    private bool filled, drained, settled;
    private double? stableSince;
    internal bool Confirmed { get; private set; }

    private bool Read(out float level, out int flow)
    {
        level = 0;
        flow = 0;
        if (pump.Item.Removed || hull == null || pump.Item.CurrentHull!=hull || valves.Length == 0) return false;
        float water=hull.WaterVolume,capacity=hull.Volume;
        if (!(capacity > 0) || !float.IsFinite(capacity) || !float.IsFinite(water)) return false;
        level = Math.Clamp(100 * water / capacity, 0, 100);
        foreach (var valve in valves)
        {
            if (valve.Item.Removed) return false;
            if (valve.OpenState > .05f) flow = 1;
        }
        // CurrFlow is unsigned. A negative command without power cannot prove drainage.
        if (pump.IsOn && !pump.Disabled && pump.HasPower)
        {
            if (!float.IsFinite(pump.FlowPercentage)) return false;
            if (pump.FlowPercentage < -1) flow = flow == 0 ? -1 : 2;
            else if (pump.FlowPercentage > 1) flow = 2;
        }
        return true;
    }

    internal bool Observe(float targetPercent, double now)
    {
        if (!float.IsFinite(targetPercent) || !double.IsFinite(now) || !Read(out float level, out int flow))
        {
            stableSince = null;
            previousFlow = measuring = 0;
            return false;
        }
        if (!float.IsFinite(target) || Math.Abs(targetPercent - target) > .01f)
        {
            // A completed high, low and intermediate setpoint are all required.
            if (settled && phase == 0 && targetPercent < target) { upper = target; phase = 1; }
            else if (settled && phase == 1 && target < targetPercent && targetPercent < upper) phase = 2;
            else { phase = 0; filled = drained = Confirmed = false; }
            target = targetPercent;
            previous = level;
            previousFlow = measuring = 0;
            settled = false;
            stableSince = null;
        }
        // Credit a net change over a continuous response, not accumulated sensor noise.
        // The last increment may arrive on the tick the actuator switches off.
        int direction = Math.Sign(target - previous);
        if (direction != 0 && (flow == direction || flow == 0 && previousFlow == direction))
        {
            if (measuring != direction) origin = previous;
            measuring = direction;
            if ((level - origin) * direction >= Evidence)
            {
                if (direction > 0 && phase != 1) filled = true;
                if (direction < 0 && phase == 1) drained = true;
            }
        }
        else measuring = 0;
        previous = level;
        previousFlow = flow;
        if (Math.Abs(level - target) > Tolerance || flow != 0)
        {
            stableSince = null;
            return false;
        }
        if (stableSince == null || Math.Abs(level - stableLevel) > 1 || now < stableSince)
        {
            stableSince = now;
            stableLevel = level;
        }
        if (now + 1e-6 < stableSince.Value + SettleSeconds) return false;
        settled = true;
        Confirmed = phase == 2 && filled && drained;
        return true;
    }

    private double? mismatchSince;
    private double progressSince;
    private float progressLevel;
    private int demand, activeFlow;
    internal bool Observed {get;private set;}
    private double? motionAt;
    private float motionLow,motionHigh;

    internal void ForgetMotion()
    {
        motionAt=null;
        Observed=false;
        activeFlow=0;
    }

    internal bool Matches(float lowPercent, float highPercent, double now)
    {
        Observed=false;
        if (!float.IsFinite(lowPercent) || !float.IsFinite(highPercent) || !double.IsFinite(now) ||
            !Read(out float level, out int flow))
        {
            ForgetMotion();
            return false;
        }
        if (lowPercent > highPercent) (lowPercent, highPercent) = (highPercent, lowPercent);
        int required = level < lowPercent - Tolerance ? 1 : level > highPercent + Tolerance ? -1 : 0;
        if(flow!=activeFlow || required!=demand || lowPercent!=motionLow || highPercent!=motionHigh ||
            motionAt is double at && (now<at || now-at>SettleSeconds))
            motionAt=null;
        if (required != demand || now < mismatchSince)
        {
            demand = required;
            mismatchSince = null;
        }
        // Corrections inside the rounding band are valid while the level actually
        // moves toward one of the recently requested levels.
        bool plausible = flow switch
        {
            1 => level < highPercent - 1,
            -1 => level > lowPercent + 1,
            0 => required == 0,
            _ => false
        };
        bool advancing=activeFlow==flow && now>=progressSince && (level-progressLevel)*flow>=.05f;
        if (activeFlow != flow || now < progressSince || advancing)
        {
            activeFlow = flow;
            progressLevel = level;
            progressSince = now;
        }
        if (plausible && (flow == 0 || now - progressSince < 2.5))
        {
            // Separate inlets can advance on adjacent samples. Reuse only
            // real motion on this same demand, never a tolerated delay.
            if(advancing)
            {
                motionAt=now;
                motionLow=lowPercent;
                motionHigh=highPercent;
            }
            Observed=flow==0 || motionAt.HasValue;
            mismatchSince = null;
            return true;
        }
        motionAt=null;
        mismatchSince ??= now;
        return now - mismatchSince.Value < 1.2;
    }
}
