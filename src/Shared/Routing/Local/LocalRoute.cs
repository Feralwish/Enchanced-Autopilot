using System.Diagnostics;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Bounded, incremental configuration-space search. Every link sweeps the whole hull.
// Static geometry chooses the corridor; live physics and moving bodies still veto commands.
internal sealed class LocalRoute
{
    private const int NormalCentre=10, ExtendedCentre=30;
    private readonly LocalPassageSearch search=new();
    private Vector2[] path=Array.Empty<Vector2>();
    private Vector2 origin,request,shortcutOrigin;
    // A repair uses a verified tail of the same leg, never a different order.
    private Vector2[]? repairPath;
    private int join;
    private float clearSeconds;
    internal float SpeedFraction {get;private set;}=1;
    internal int ReusedLinks {get;private set;}
    internal ReadOnlySpan<Vector2> Continuation => Active ? path.AsSpan(cursor) : default;
    private float spacing, age, comfort;
    private bool acceptedDirect,forecastConflict,retryWhole;
    private int cursor;
    private bool failed;
    private bool searching=>search.Pending;
    internal bool Active {get;private set;}
    internal bool Blocked {get;private set;}
    internal bool BudgetLimited {get;private set;}
    internal bool CanAdvance {get;private set;}
    internal Vector2[] Path=>path;
    internal Vector2[] RemainingPath=>Active?path.Skip(cursor).ToArray():[];
    internal Vector2 Goal=>request;
    internal void Reset()
    {
        search.Reset();path=Array.Empty<Vector2>();repairPath=null;
        failed=acceptedDirect=forecastConflict=retryWhole=Active=Blocked=BudgetLimited=CanAdvance=false;
        SpeedFraction=1;age=clearSeconds=0;ReusedLinks=cursor=0;
    }

    // Find the earliest usable re-entry after the damaged portion. Scan the
    // tail once, backwards, so a second obstruction cannot be carried forward.
    private void TryRepair(ReadOnlySpan<Vector2> hull, GeometryIndex geometry, Vector2 target,
        Vector2 position, int broken, long deadline)
    {
        if (Vector2.DistanceSquared(target,request)>=.25f || broken+2>=path.Length) return;
        // A rolling prefix can be repaired too, provided its end is still
        // ahead on the very same order. It won't grant full-route clearance.
        if (Vector2.DistanceSquared(target,path[^1])>=.25f &&
            Vector2.Dot(path[^1]-position,target-position)<=0) return;
        int candidate = path.Length-1;
        while (candidate > broken+1)
        {
            if (Stopwatch.GetTimestamp()>deadline) return;
            if (!Clear(hull,geometry,path[candidate-1],path[candidate])) break;
            candidate--;
        }
        // Keep enough room after the obstruction to rejoin with the whole hull.
        while (candidate < path.Length-1 && Vector2.DistanceSquared(path[broken],path[candidate])<4*spacing*spacing)
            candidate++;
        if (candidate>=path.Length-1 || Vector2.DistanceSquared(position,path[candidate])<4) return;
        repairPath=path;join=candidate;
    }

    private Vector2 RetryWholeLeg(Vector2 offset,Vector2? lead,Vector2 position)
    {
        // Failure to reach an optional join point says nothing about reachability
        // of the actual goal. Release it and retry the full window next slice.
        Reset();BudgetLimited=true;
        if(!lead.HasValue)return offset;
        path=[lead.Value];Active=retryWhole=true;
        return lead.Value-position;
    }
    internal static float Horizon(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull)
    {
        float size=0;foreach(var p in hull)size=Math.Max(size,p.Length());
        float stop=Math.Max(model.BrakingReserveX(state),Math.Abs(state.Velocity.Y)*model.BallastReversalDelay(state));
        return Math.Clamp(size*2+state.Velocity.Length()*8+stop,45,160);
    }
    internal static bool Clear(ReadOnlySpan<Vector2> hull,GeometryIndex geometry,Vector2 a,Vector2 b)
    {
        foreach(var e in geometry.Query(hull,a,b,clearance:.8f))
            if(e.Velocity.LengthSquared()<.000001f&&!GeometrySweep.SafeMotion(hull,a,b,e,0,0,.8f))return false;
        return true;
    }
    // A soft cost band may change while the boat accelerates. Keep a half-metre
    // dead zone on either side of its boundary, without delaying a zero margin.
    internal static float ClearanceBand(float margin,float previous)
        =>previous>0 && margin>0 && MathF.Abs(previous-margin)<=1.5f
            ? previous : MathF.Round(margin/2)*2;

    internal float PreferredClearance(float margin)=>ClearanceBand(margin,comfort);

    // All candidates through 'last' were swept by Visible. A longer shortcut
    // can arrive too early at a later crossing. Try shorter skips on the same
    // verified path before steering back to the original (possibly passed) node.
    internal static int ShorterSkip(RouteTrafficForecast traffic,ReadOnlySpan<Vector2> hull,
        Vector2 position,Vector2[] points,int first,int last,long deadline,out bool limited)
    {
        limited=false;
        for(int skip=(last-first)/2;skip>0;skip/=2)
        {
            if(Stopwatch.GetTimestamp()>deadline){limited=true;break;}
            if(traffic.FirstConflict(hull,position,points,first+skip)<0)return first+skip;
        }
        return first;
    }

    private int Visible(PhysicsState state,int first,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,GeometryIndex geometry,RouteTrafficForecast? traffic,
        Func<Vector2,Vector2,float>? penalty,RouteMetric metric,long deadline)
    {
        int next=first;
        float cost=0;
        var pos=state.Position;
        var from=pos;
        for(int i=first;i<path.Length;i++)
        {
            if(Stopwatch.GetTimestamp()>deadline){BudgetLimited=true;break;}
            var to=path[i];
            if(!Clear(hull,geometry,pos,to) ||
                traffic?.Conflicts(hull,pos,to,0,metric.Entry(state.Velocity,to-pos))==true)break;
            if(comfort>0 || penalty!=null)
            {
                cost+=RouteComfort.Cost(hull,edges,from,to,comfort,penalty,geometry,metric);
                if(i>first && RouteComfort.Cost(hull,edges,pos,to,comfort,penalty,geometry,metric)>cost*1.03f+.1f)break;
                from=to;
            }
            next=i;
        }
        return next;
    }

    internal Vector2 Select(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,
        ReadOnlySpan<ObstacleEdge> edges,Vector2 offset,float elapsed,float milliseconds=2,
        MovingIceBody[]? movingIce=null,float preferredClearance=0,Func<Vector2,Vector2,float>? routePenalty=null,Vector2? cruise=null)
    {
        bool paced=SpeedFraction<1;
        SpeedFraction=1;
        Active=Blocked=BudgetLimited=CanAdvance=false;age+=float.IsFinite(elapsed)?Math.Clamp(elapsed,0,.5f):0;
        if(!model.CanPredict||!state.IsFinite||!GeometrySweep.Finite(offset)||hull.Length<3||hull.Length>32)return offset;
        var metric=RouteLookahead.Metric(model);
        preferredClearance=float.IsFinite(preferredClearance)?Math.Clamp(preferredClearance,0,30):0;
        if(Math.Abs(comfort-preferredClearance)>.01f){Reset();comfort=preferredClearance;}
        var target=state.Position+offset;
        long deadline=float.IsFinite(milliseconds)?Stopwatch.GetTimestamp()+(long)(Math.Max(0,milliseconds)*Stopwatch.Frequency/1000):long.MaxValue;
        var traffic=RouteTrafficForecast.Create(model,state,hull,movingIce);
        if(traffic!=null)edges=traffic.CorridorEdges(edges);
        var geometry=GeometryIndex.Get(edges);
        Vector2 fallback=offset;bool following=false;
        // Keep a valid bypass while it is being traversed, even if the direct line flickers clear.
        bool same=Vector2.DistanceSquared(target,request)<MathF.Pow(Math.Max(12,spacing*3),2);
        if(!same)Reset();
        if(repairPath!=null && Vector2.DistanceSquared(target,request)>=.25f)Reset();
        if(path.Length>0&&same)
        {
            bool valid=true,validated=true;var previous=state.Position;
            for(int i=cursor;i<path.Length;i++)
            {
                if(Stopwatch.GetTimestamp()>deadline){BudgetLimited=true;validated=false;break;}
                if(!Clear(hull,geometry,previous,path[i]))
                {
                    TryRepair(hull,geometry,target,state.Position,i,deadline);
                    valid=false;break;
                }
                previous=path[i];
            }
            int conflict=valid && validated && traffic!=null ? traffic.FirstConflict(hull,state.Position,path,cursor) : -1;
            // Only a new intrusion can invalidate a previously clear suffix.
            // Retrying a splice into the same known crossing on every tick
            // alternates a provisional detour with an unverified direct order.
            if(conflict>=0 && !forecastConflict && !searching)
            {
                TryRepair(hull,geometry,target,state.Position,conflict,deadline);
                if(repairPath!=null)valid=false;
            }
            // A forecast crossing farther down the path may alternate the lead
            // between neighbouring grid cells on every tick. Keep the same
            // first leg for at most a second, only after revalidating it.
            if(validated && valid && forecastConflict && conflict>cursor && age<1 &&
                !searching && !retryWhole && Vector2.DistanceSquared(request,target)<.25f &&
                Vector2.DistanceSquared(path[^1],target)<.25f)
            {
                var lead=path[cursor]-state.Position;
                if(lead.LengthSquared()>spacing*spacing && Vector2.Dot(lead,path[cursor]-shortcutOrigin)>0)
                {
                    Active=true;
                    return lead;
                }
            }
            if(validated && valid)forecastConflict=conflict>=0;
            // A shortcut must be clear continuously before it can replace
            // an active bend. Do this before advancing the cursor, otherwise
            // a single clear frame consumes the entire verified bypass.
            bool canSkip = validated && valid && conflict<0 && !searching && cursor < path.Length-1 &&
                Vector2.DistanceSquared(path[^1],target)<.25f &&
                Clear(hull,geometry,state.Position,target) && traffic?.Conflicts(hull,state.Position,target,0,metric.Entry(state.Velocity,offset))!=true;
            clearSeconds=canSkip ? clearSeconds+(float.IsFinite(elapsed)?Math.Clamp(elapsed,0,.5f):0) : 0;
            if(canSkip)
            {
                var ahead=path[cursor]-state.Position;
                bool committed=ahead.LengthSquared()>spacing*spacing && Vector2.Dot(ahead,offset)>0;
                if(committed && clearSeconds<1)
                {
                    Active=CanAdvance=true;
                    return ahead;
                }
                float through=RouteComfort.Cost(hull,edges,state.Position,target,comfort,routePenalty,geometry,metric);
                float via=RouteComfort.Cost(hull,edges,state.Position,path[cursor],comfort,routePenalty,geometry,metric)
                    +metric.Seconds(target-path[cursor]);
                if(through+.5f<via*.9f)
                {Reset();request=target;CanAdvance=true;return offset;}
            }
            // Charge the shortcut tolerance only once per stretch of travel.
            // Reapplying it while stopped gradually erases a deliberate bend.
            bool progressed=Vector2.DistanceSquared(state.Position,shortcutOrigin)>=spacing*spacing*.0625f;
            int next=valid && validated && progressed
                ? Visible(state,cursor,hull,edges,geometry,traffic,routePenalty,metric,deadline) : cursor;
            if(valid&&Clear(hull,geometry,state.Position,path[next])&&Vector2.DistanceSquared(state.Position,path[^1])>4)
            {
                // Skipping a bend can make a later ice crossing arrive earlier.
                // Keep the previous timing if only the shortcut is unsafe.
                if(validated && next!=cursor && traffic!=null)
                {
                    int earlier=traffic.FirstConflict(hull,state.Position,path,next);
                    if(earlier>=0 && conflict<0)
                    {
                        next=ShorterSkip(traffic,hull,state.Position,path,cursor,next,deadline,out var limited);
                        BudgetLimited|=limited;
                    }
                    else conflict=earlier;
                }
                if(next!=cursor)shortcutOrigin=state.Position;
                cursor=next;Active=true;CanAdvance=validated&&Vector2.DistanceSquared(path[^1],target)<.25f;
                fallback=path[next]-state.Position;following=true;
                float preview=Math.Clamp(model.MaximumHorizontalSpeed*4+state.Velocity.Length()*2,25,100);
                // Only extend toward the caller's actual target. A true final
                // holding/docking target is never extrapolated past its position.
                bool extend=Vector2.Distance(state.Position,path[^1])<preview && Vector2.DistanceSquared(path[^1],target)>9
                    && (Vector2.DistanceSquared(state.Position,origin)>.0625f*spacing*spacing ||
                        Vector2.DistanceSquared(target,request)>.25f);
                bool occupied=conflict>=0 || !validated && traffic!=null;
                if(occupied)CanAdvance=false;
                if(!validated)return fallback;
                if(!extend && !occupied && !searching && !retryWhole)return fallback;
                clearSeconds=0;
                if(!searching&&failed&&age<1)return fallback;
            }
            else
            {
                // A failed join farther ahead must never point the helm back
                // through a wall. Keep just the independently verified first link.
                var lead=path[cursor];
                bool retain=repairPath!=null && Vector2.DistanceSquared(state.Position,lead)>4 &&
                    Clear(hull,geometry,state.Position,lead) &&
                    traffic?.Conflicts(hull,state.Position,lead,0,metric.Entry(state.Velocity,lead-state.Position))!=true;
                search.Reset();failed=false;clearSeconds=0;ReusedLinks=cursor=0;
                path=retain?[lead]:[];
                if(retain){Active=following=true;forecastConflict=false;fallback=lead-state.Position;}
            }
        }
        bool staticClear=Clear(hull,geometry,state.Position,target);
        bool directClear=staticClear && traffic?.Conflicts(hull,state.Position,target,0,metric.Entry(state.Velocity,offset))!=true;
        // An unavoidable tight channel is exactly where slowing can help.
        // Keep environmental exclusion separate from the soft room preference.
        bool canPace=staticClear && !directClear && cruise.HasValue && repairPath==null &&
            RouteMetric.Environment(routePenalty?.Invoke(state.Position,target)??0)<.05f;
        if(paced && same && canPace && age<1)
        {
            SpeedFraction=traffic!.PassingFraction(hull,offset,cruise.GetValueOrDefault(),float.PositiveInfinity);
            if(SpeedFraction<1)return offset;
        }
        if(directClear)
        {
            if(acceptedDirect&&same&&age<2){CanAdvance=true;return offset;}
            if(RouteComfort.Penalty(hull,edges,state.Position,target,comfort,routePenalty,geometry)<.05f||offset.Length()<3)
            {Reset();request=target;CanAdvance=true;return offset;}
        }
        if(!same||!searching&&!failed||Vector2.DistanceSquared(state.Position,origin)>MathF.Pow(Math.Max(10,spacing*3),2)||failed&&age>=1)
        {
            // A cul-de-sac or an obstructed provisional endpoint can exhaust the short
            // grid while a navigable passage exists outside it. Retry across a wider
            // area without making the lattice coarser or bypassing the capture boundary.
            bool extendSearch=failed && same && !following && search.ReachedBoundary;
            int centre=extendSearch ? ExtendedCentre : NormalCentre;
            request=target;origin=state.Position;spacing=Horizon(model,state,hull)/NormalCentre;
            acceptedDirect=false;
            // Intersect the intended course with the search window. Independent
            // component clamps can turn a shallow course into a 45-degree dive.
            float limit=spacing*(centre-1);
            Vector2 desired=offset;
            if(repairPath!=null)
            {
                var reconnect=repairPath[join]-origin;
                if(Math.Max(Math.Abs(reconnect.X),Math.Abs(reconnect.Y))<=limit)desired=reconnect;
                else repairPath=null;
            }
            float span=Math.Max(Math.Abs(desired.X),Math.Abs(desired.Y));
            var delta=span>limit ? desired*(limit/span) : desired;
            bool rolling=span>limit && Clear(hull,geometry,origin+delta,origin+delta)
                && (RouteComfort.PointPenalty(hull,edges,origin+delta,comfort,geometry)>.05f
                    || traffic?.Risk(hull,origin,origin+delta,0)>0);
            search.Begin(state,hull,edges,origin+delta,centre,spacing,comfort,metric,traffic,routePenalty,rolling?target:null);
            failed=retryWhole=false;age=0;
        }
        Vector2? safeLead=repairPath!=null && following && !forecastConflict ? path[cursor] : null;
        if(searching)
        {
            var found=search.Step(deadline);
            if(searching){BudgetLimited=true;return fallback;}
            if(found!=null)
            {
                ReusedLinks=0;
                if(repairPath!=null)
                {
                    for(int i=join+1;i<repairPath.Length;i++)found.Add(repairPath[i]);
                    ReusedLinks=repairPath.Length-join-1;repairPath=null;
                }
                path=found.ToArray();cursor=0;clearSeconds=0;
                Active=false;CanAdvance=false;
                // The boat may have moved while the incremental search ran.
                if(path.Length>0&&Clear(hull,geometry,state.Position,path[0]))
                {
                    bool currentProof=true;var previous=state.Position;
                    foreach(var waypoint in path)
                    {
                        if(Stopwatch.GetTimestamp()>deadline){currentProof=false;BudgetLimited=true;break;}
                        if(!Clear(hull,geometry,previous,waypoint))
                        {return RetryWholeLeg(offset,safeLead,state.Position);}
                        previous=waypoint;
                    }
                    if(ReusedLinks>0 && traffic!=null && traffic.FirstConflict(hull,state.Position,path,0)>=0)
                        return RetryWholeLeg(offset,safeLead,state.Position);
                    // A cheap first leg cannot establish the cost of the remainder.
                    if(directClear&&Vector2.DistanceSquared(path[^1],target)<.25f&&(comfort>0||routePenalty!=null))
                    {
                        float pathCost=0;var from=state.Position;
                        foreach(var pointOnPath in path){pathCost+=RouteComfort.Cost(hull,edges,from,pointOnPath,comfort,routePenalty,geometry,metric);from=pointOnPath;}
                        if(RouteComfort.Cost(hull,edges,state.Position,path[^1],comfort,routePenalty,geometry,metric)<=pathCost*1.03f+.1f)
                        {Reset();acceptedDirect=true;request=target;CanAdvance=true;return offset;}
                    }
                    shortcutOrigin=state.Position;
                    int visible=Visible(state,0,hull,edges,geometry,traffic,routePenalty,metric,deadline);
                    bool predictedClear=traffic==null || traffic.FirstConflict(hull,state.Position,path,visible)<0;
                    if(!predictedClear && visible>0 && traffic!.FirstConflict(hull,state.Position,path,0)<0)
                    {
                        visible=ShorterSkip(traffic,hull,state.Position,path,0,visible,deadline,out var limited);
                        BudgetLimited|=limited;
                        predictedClear=true;
                    }
                    if(canPace && Vector2.DistanceSquared(path[^1],target)<.25f)
                    {
                        float other=float.PositiveInfinity;
                        if(predictedClear)
                        {
                            other=0;var from=state.Position;
                            for(int i=visible;i<path.Length;i++)
                            {
                                float room=RouteComfort.Penalty(hull,edges,from,path[i],comfort,null,geometry);
                                other+=traffic!.Seconds(path[i]-from)*(1+room);
                                from=path[i];
                            }
                            other/=1+RouteComfort.Penalty(hull,edges,state.Position,target,comfort,null,geometry);
                        }
                        float fraction=traffic!.PassingFraction(hull,offset,cruise.GetValueOrDefault(),other);
                        if(fraction<1)
                        {
                            Reset();request=target;SpeedFraction=fraction;
                            return offset;
                        }
                    }
                    forecastConflict=!predictedClear;
                    cursor=visible;Active=true;
                    CanAdvance=currentProof && predictedClear && Vector2.DistanceSquared(path[^1],target)<.25f;
                    return path[visible]-state.Position;
                }
                if(ReusedLinks>0)return RetryWholeLeg(offset,safeLead,state.Position);
                path=Array.Empty<Vector2>();failed=true;
            }
        }
        if(!searching)
        {
            if(repairPath!=null)return RetryWholeLeg(offset,safeLead,state.Position);
            failed=true;Blocked=!following;
            // A grid miss cannot turn a separately proven direct passage into a wall.
            if(directClear){Reset();acceptedDirect=true;request=target;CanAdvance=true;return offset;}
        }
        return fallback;
    }
}
