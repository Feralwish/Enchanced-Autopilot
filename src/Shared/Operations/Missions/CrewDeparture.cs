namespace EnhancedAutopilot.Prototype;

// Uses simulation time, never a GUI frame counter. A suspended controller restarts the full delay.
internal sealed class CrewDeparture
{
    private double lastUpdate = double.NaN;
    private double deadline = double.NaN;
    private object? configuration;
    internal int Outside { get; private set; }
    internal int Remaining { get; private set; }
    internal bool Counting => !double.IsNaN(deadline);

    internal bool Update(double now, bool eligible, int outside, int delay, object options)
    {
        if (!double.IsFinite(now) || !eligible)
        { Reset(); return false; }
        if (!Equals(configuration, options) || !double.IsFinite(lastUpdate) || now < lastUpdate || now-lastUpdate>.75)
            deadline = double.NaN;
        configuration=options;lastUpdate=now;Outside=Math.Max(0,outside);
        if (Outside>0) { deadline=double.NaN;Remaining=0;return false; }
        if (double.IsNaN(deadline)) deadline=now+Math.Clamp(delay,1,99);
        // Binary addition and subtraction can leave 1.0000000000000002 s.
        // Round the readout only. The actual deadline retains full precision.
        Remaining=now>=deadline?0:Math.Max(1,(int)Math.Ceiling(Math.Round(deadline-now,6)));
        return now>=deadline;
    }

    internal void Reset()
    { lastUpdate=deadline=double.NaN;configuration=null;Outside=Remaining=0; }

    // The caller admits the main vessel and owned, physically docked craft; an
    // outpost, unrelated craft or a swimmer outside a hull is not aboard.
    internal static bool MustWait(bool isDead, bool hasHull, bool hullIsAboard)
        => !isDead && (!hasHull || !hullIsAboard);
}
