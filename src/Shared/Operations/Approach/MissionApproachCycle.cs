namespace EnhancedAutopilot.Prototype;

internal enum ApproachSearchResult { Searching, Found, Unavailable }

internal struct ApproachQueryLimit
{
    private bool insideSeen;
    internal bool NeedsRefinement {get;private set;}
    internal void Observe(bool inside)
    {
        if(inside)insideSeen=true;
        else if(!insideSeen)NeedsRefinement=true;
    }
}

internal static class ApproachPlacement
{
    internal static bool BeginLocalSearch(float distance,float arrivalRadius,float lead=0)=>
        distance<=arrivalRadius+60+Math.Clamp(lead,0,60);
    // Include a stand on the far side of the nearest access point, with the
    // complete hull still inside the captured area. Larger legs remain staged.
    internal static float SurveyRadius(float distance,float hullRadius)=>
        Math.Clamp(distance+2*hullRadius+6,100,220);
    internal static bool RefineAfterArrival(bool queryLimited,float error,float speedSquared)=>
        queryLimited && error<1 && speedSquared<.04f;
    internal static bool Moved(System.Numerics.Vector2 current,System.Numerics.Vector2 candidate)=>
        float.IsFinite(candidate.X) && float.IsFinite(candidate.Y) && System.Numerics.Vector2.DistanceSquared(current,candidate)>=4;
    internal static System.Numerics.Vector2 ByExit(System.Numerics.Vector2 goal,System.Numerics.Vector2 exitOffset,
        System.Numerics.Vector2 outward,float clearance,float lateral)=>
        goal-exitOffset-outward*clearance+new System.Numerics.Vector2(-outward.Y,outward.X)*lateral;
}

// Time while still making progress towards the work site is useful travel.
// Only charge stalled, active survey ticks. Avoid timing out on e.g. a power loss.
internal sealed class MissionSurveyProgress
{
    private float best=float.PositiveInfinity;
    private double last=double.NaN,stalled;
    internal bool Exhausted(double now,float distance)
    {
        if(distance<best-2)
        {
            best=distance;
            stalled=0;
        }
        else if(now>=last)stalled+=Math.Min(.25,now-last);
        last=now;
        return stalled>=4;
    }
    internal void Reset(){best=float.PositiveInfinity;last=double.NaN;stalled=0;}
}

// Pure retry policy. A native path calculation spanning several ticks is still one attempt.
internal sealed class MissionApproachCycle
{
    internal int Attempt { get; private set; }=1;
    internal int Sector { get; private set; }
    internal bool Fallback { get; private set; }
    internal float Radius => Fallback?220:100+40*Sector;
    internal bool Unavailable { get; private set; }
    internal bool HadFailure { get; private set; }
    private int pending;
    internal string Status { get; private set; }="ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА 1/5)";
    internal bool Ready(double now)
    {
        if(Unavailable)return false;
        if(pending==1)
        {
            pending=0;
            if(Attempt<5)Attempt++;
            else if(Sector<2)
            {
                Sector++;Attempt=1;pending=2;
                Status="РАСШИРЕНИЕ СЕКТОРА ПОИСКА";return false;
            }
            else if(!Fallback)
            {
                Fallback=true;Attempt=1;pending=2;
                Status="ПОДБОР ПОЗИЦИИ ПО ВЫХОДУ ШЛЮЗА";return false;
            }
            else {UseOrdinaryStand();return false;}
        }
        if(pending==2)pending=0;
        Status=Fallback?"ПОДБОР ПОЗИЦИИ ПО ВЫХОДУ ШЛЮЗА":$"ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА {Attempt}/5)";
        return true;
    }
    internal void Failed(double now)
    {
        HadFailure=true;pending=1;
        Status=$"ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА {Attempt}/5) (НЕУДАЧА)";
    }
    internal void UseOrdinaryStand()
    {
        Unavailable=HadFailure=true;
        Status="СБЛИЖЕНИЕ С ОБЪЕКТОМ ЗАДАНИЯ";
    }
    internal void Reset()
    {
        Attempt=1;Sector=0;Fallback=Unavailable=HadFailure=false;pending=0;
        Status="ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА 1/5)";
    }
}

// A route found after subtracting ice is only a hypothesis. A real, full
// survey may be retried if the scene changed, never on a static discrepancy.
internal sealed class MissionClearanceProgress(double now)
{
    private readonly Dictionary<int,System.Numerics.Vector2> positions=new();
    private double deadline=now+20;
    private bool hadBlocker;
    private float closest=float.PositiveInfinity;

    internal bool Expired(double time)=>time>=deadline;
    internal void ObserveApproach(double time,float remaining)
    {
        // A new plan or oscillation around the same point must not renew the timer.
        if(!float.IsFinite(remaining) || remaining<0 || remaining>closest-2)return;
        if(float.IsFinite(closest))deadline=time+20;
        closest=remaining;
    }
    internal void BeginScene()=>positions.Clear();
    internal void Remember(int id,System.Numerics.Vector2 position)=>positions[id]=position;
    internal bool Moved(int id,System.Numerics.Vector2 position)=>
        !positions.TryGetValue(id,out var previous) || System.Numerics.Vector2.DistanceSquared(previous,position)>=1;
    internal bool Recheck(int count,bool moved,bool passageOpened,double time) =>
        passageOpened || !Expired(time) && (positions.Count!=count || moved);
    internal void ObserveBlocker(double time,bool improved)
    {
        // A different candidate on each frame is not progress.
        if(!hadBlocker || improved)deadline=time+20;
        hadBlocker=true;
    }
}
