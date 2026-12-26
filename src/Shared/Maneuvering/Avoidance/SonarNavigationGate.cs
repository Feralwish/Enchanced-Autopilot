namespace EnhancedAutopilot.Prototype;

internal enum SonarNavigationProblem { None,Missing,Inactive,NoPower,NoTransducer,Passive }

// Navigation permission, not a simulation of sonar observations. Pings need not be continuous.
internal static class SonarNavigationGate
{
    internal static SonarNavigationProblem Check(bool present,bool operational,bool powered,
        bool external,bool connected,bool active)
        =>!present?SonarNavigationProblem.Missing:!operational?SonarNavigationProblem.Inactive:
          !active?SonarNavigationProblem.Passive:external&&!connected?SonarNavigationProblem.NoTransducer:
          !powered?SonarNavigationProblem.NoPower:SonarNavigationProblem.None;

    internal static string Text(SonarNavigationProblem problem)=>problem switch
    {
        SonarNavigationProblem.Missing=>"ОЖИДАНИЕ (СОНАР НЕ ПОДКЛЮЧЁН)",
        SonarNavigationProblem.Inactive=>"ОЖИДАНИЕ (СОНАР НЕИСПРАВЕН ИЛИ ОТКЛЮЧЁН)",
        SonarNavigationProblem.NoPower=>"ОЖИДАНИЕ (НЕТ ПИТАНИЯ СОНАРА)",
        SonarNavigationProblem.NoTransducer=>"ОЖИДАНИЕ (НЕТ СВЯЗИ С ДАТЧИКОМ СОНАРА)",
        SonarNavigationProblem.Passive=>"ОЖИДАНИЕ (ТРЕБУЕТСЯ АКТИВНЫЙ СОНАР)",
        _=>""
    };
}

// Only a working active sonar on this helm can start or renew a window.
internal sealed class SonarPowerWindow
{
    private const double BrownoutSeconds = 4;
    private const double MaxCycleSeconds = 6.5;
    private const double SampleTolerance = .5;
    private double lastSample = double.NegativeInfinity;
    private double rise = double.NegativeInfinity;
    private double deadline = double.NegativeInfinity;
    private double cycleWindow;
    private bool powered;

    internal void Reset()
    {
        lastSample = rise = deadline = double.NegativeInfinity;
        cycleWindow = 0;
        powered = false;
    }

    internal SonarNavigationProblem Observe(SonarNavigationProblem problem, double now)
    {
        if (problem is not (SonarNavigationProblem.None or SonarNavigationProblem.NoPower) || !double.IsFinite(now))
        {
            Reset();
            return problem == SonarNavigationProblem.None ? SonarNavigationProblem.NoPower : problem;
        }
        if (now < lastSample) Reset();
        bool continuous = now - lastSample <= SampleTolerance;
        if (problem == SonarNavigationProblem.None)
        {
            if (!powered || !continuous)
            {
                // A first observed rising edge allows one bounded learning cycle.
                // Later cycles follow the measured interval between power returns.
                double period = now - rise;
                cycleWindow = !continuous ? 0 :
                    double.IsNegativeInfinity(rise) ? MaxCycleSeconds :
                    period <= MaxCycleSeconds ? Math.Min(period + SampleTolerance, MaxCycleSeconds) : 0;
                rise = now;
            }
            deadline = now + BrownoutSeconds;
        }
        else if (powered && continuous && lastSample - rise >= .1 && now - rise <= 1)
        {
            // Only a short, sampled pulse qualifies. Bound the extension from its
            // start so an outage cannot keep moving the expected return forward.
            deadline = Math.Max(deadline, rise + cycleWindow);
        }
        powered = problem == SonarNavigationProblem.None;
        lastSample = now;
        return now < deadline ? SonarNavigationProblem.None : SonarNavigationProblem.NoPower;
    }
}
