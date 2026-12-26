namespace EnhancedAutopilot.Prototype;

// Presentation may retain a stale snapshot briefly; control always requires a fresh one.
internal static class NetworkTiming
{
    internal const double FreshSeconds=.75, DisplaySeconds=5, RateSeconds=.1;
    internal static bool Fresh(double now,double received)=>double.IsFinite(now) && double.IsFinite(received) && now>=received && now-received<=FreshSeconds;
    internal static bool Displayable(double now,double received)=>double.IsFinite(now) && double.IsFinite(received) && now>=received && now-received<=DisplaySeconds;
    internal static bool MaySend(double now,double last)=>double.IsFinite(now) && (double.IsNegativeInfinity(last) || double.IsFinite(last) && now>=last && now-last>=RateSeconds);
    internal static ConsoleSnapshot StaleView(ConsoleSnapshot snapshot)=>snapshot with
    { Motion="СВЯЗЬ НЕУСТОЙЧИВА",Status="",CanContinue=false,IceToken=0,DepartureSeconds=-1,AlertSequence=0,AlertKind=0,PlanningProgress=-1,Stale=true };
}
