using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Only a failed bypass owns this state. Missing observations or a working
// route break the streak. An unchanged scene never needs a second graph
// search for the same pair, even after an intermittent failure.
internal sealed class ArrivalReview
{
    private double last=double.NegativeInfinity,first,next;
    private int scene;
    private readonly Dictionary<long,(int Scene,double At)> tried=[];
    internal bool Replaced;

    internal bool Due(double now,bool priorBlocked,bool eligible)
    {
        if(Replaced)return false;
        if(!eligible || !double.IsFinite(now))
        {
            last=double.NegativeInfinity;
            return false;
        }
        // Nominal planning interval is 0.2 s. Allow jitter but not a
        // missing planning cycle, regardless of the native update rate.
        if(!priorBlocked || now<last || now-last>.35)first=now;
        last=now;
        if(now-first<2 || now<next)return false;
        next=now+8;
        return true;
    }

    internal bool ObserveScene(ReadOnlySpan<ObstacleEdge> edges,Vector2 position,Vector2 min,Vector2 max,int hullRevision)
    {
        // The four terminal edges belong to WorldSurvey. Keep them in the
        // provisional route so it cannot leave and re-enter surveyed water.
        if(edges.Length<4 || !GeometrySweep.Finite(position) || !GeometrySweep.Finite(min) ||
            !GeometrySweep.Finite(max) || min.X>=max.X || min.Y>=max.Y)return false;
        var bounds=edges[^4..];
        var low=bounds[0].A;
        var high=bounds[2].A;
        if(low.X>=position.X || low.Y>=position.Y || high.X<=position.X || high.Y<=position.Y ||
            bounds[1].A!=new Vector2(high.X,low.Y) || bounds[3].A!=new Vector2(low.X,high.Y))return false;
        for(int i=0;i<4;i++)
            if(!bounds[i].QueryBoundary || bounds[i].B!=bounds[(i+1)%4].A)return false;
        var hash=new HashCode();
        hash.Add(hullRevision);hash.Add(min);hash.Add(max);
        // Even a small shift can bring the edge of a berth into the survey.
        hash.Add(position);
        foreach(var edge in edges)
        {
            if(edge.Velocity!=Vector2.Zero || !GeometrySweep.Finite(edge.A) || !GeometrySweep.Finite(edge.B))return false;
            hash.Add(edge);
        }
        scene=hash.ToHashCode();
        return true;
    }

    private static long Key(DockingAlignment pair)=>((long)pair.Own.Item.ID<<16)|pair.Target.Item.ID;

    internal DockingAlignment? Next(Queue<DockingAlignment> candidates,DockingAlignment current)
    {
        // A port that went out of service or was occupied gets a new
        // evaluation after it becomes available, even in the same scene.
        if(tried.Count!=0)
        {
            var available=candidates.Select(Key).ToHashSet();
            foreach(var key in tried.Keys)
                if(!available.Contains(key))tried.Remove(key);
        }
        // Small continuous drift must not make us repeat the nearest port
        // forever. Prefer unseen pairs, then the least recently tried one.
        DockingAlignment? oldest=null;
        double lastAttempt=double.PositiveInfinity;
        foreach(var candidate in candidates)
        {
            if(candidate.Own==current.Own && candidate.Target==current.Target)continue;
            if(!tried.TryGetValue(Key(candidate),out var trial))return candidate;
            if(trial.Scene==scene || trial.At>=lastAttempt)continue;
            oldest=candidate;
            lastAttempt=trial.At;
        }
        return oldest;
    }

    internal void Record(DockingAlignment pair,double now)
    {
        tried[Key(pair)]=(scene,now);
        next=now+2;
    }

    internal static bool Opening(DockingTransit transit,ReadOnlySpan<Vector2> hull,
        Vector2 min,Vector2 max,DockingGeometry geometry,Vector2 start,ReadOnlySpan<ObstacleEdge> edges,
        float gap,Func<Vector2,Vector2,bool,bool,bool> clear)
    {
        if(!float.IsFinite(gap) || gap<0 || !GeometrySweep.Finite(geometry.Staging) ||
            !GeometrySweep.Finite(geometry.Tolerance) || geometry.ShouldCommit(start,false))return false;
        var gate=DockingTransit.Envelope(hull,min,max,geometry).Gate;
        var stage=geometry.Staging;
        var locked=geometry.LockedPosition(gap);
        // Exact fixtures, including those outside the old pair's forecast,
        // are checked by DockCorridorClear. Validate the first actual closing
        // pose and centred lock before spending a search on the bypass.
        return (gate==stage || clear(gate,gate,false,false) && clear(gate,stage,false,false)) &&
            clear(stage,stage,false,false) && clear(locked,locked,true,true) &&
            geometry.TryClosingPose(end=>clear(stage,end,true,false),out var pose) &&
            clear(pose.Final,locked,true,true) &&
            transit.TryAim(hull,min,max,geometry,start,edges,out _);
    }
}
