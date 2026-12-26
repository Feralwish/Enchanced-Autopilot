using System;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal enum MissionStop { Approach, SurveyBoundary, Berth }

/// <summary>Actual pose progress, independent of transient lookahead/local-search aims.</summary>
internal static class RouteProgressCursor
{
    internal static int Advance(ReadOnlySpan<Vector2> route,int pending,Vector2 position,
        ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,float tolerance=5,bool suspended=false,
        bool rejoining=false)
    {
        if(route.IsEmpty)return 0;
        pending=Math.Clamp(pending,0,route.Length-1);
        if(suspended || hull.Length<3 || !GeometrySweep.Finite(position))return pending;
        // A proven shortcut can enter a later outgoing leg without ever passing
        // within tolerance of an earlier vertex. Commit only the boat's actual
        // presence in that corridor, never a distant lookahead/search result.
        for(int i=Math.Min(route.Length-2,pending+23);i>pending;i--)
        {
            if(EnteredLeg(route,i,position,hull,edges,tolerance,rejoining))
            {pending=i+1;break;}
        }
        while(pending<route.Length-1)
        {
            if(Vector2.DistanceSquared(position,route[pending])<=tolerance*tolerance &&
                Connected(hull,edges,position,route[pending],arrival:rejoining)){pending++;continue;}
            if(Vector2.DistanceSquared(route[pending],route[pending+1])<.000001f){pending++;continue;}
            if(!EnteredLeg(route,pending,position,hull,edges,tolerance,rejoining))break;
            pending++;
        }
        return pending;
    }
    private static bool EnteredLeg(ReadOnlySpan<Vector2> route,int index,Vector2 position,
        ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,float tolerance,bool rejoining)
    {
        var leg=route[index+1]-route[index];float length=leg.LengthSquared();
        if(length<.000001f)return false;
        var offset=position-route[index];
        float along=Vector2.Dot(offset,leg)/length;
        if(along<=0)return false;
        var nearest=route[index]+leg*Math.Min(along,1);
        float gap=Vector2.DistanceSquared(position,nearest);
        if(gap<=tolerance*tolerance)
        {
            if(Connected(hull,edges,position,nearest,arrival:rejoining))return true;
            // While a new route was calculated the hull may have drifted
            // away from a dock. Do not head back into the clearance margin
            // to touch the origin if we can enter its outgoing leg directly.
            if(index!=0 || rejoining || offset.LengthSquared()>tolerance*tolerance)return false;
            var departure=route[index]+leg*Math.Min(1,along+tolerance/MathF.Sqrt(length));
            return Connected(hull,edges,position,departure,arrival:true);
        }
        // After a sidestep the boat may pass a turn outside the usual 5 m
        // corridor. Only accept a nearby leg already entered in its forward
        // direction, beyond the incoming corner, with a clear way back onto it.
        if(!rejoining || index==0 || gap>18*18 || gap>along*along*length ||
            Vector2.Dot(offset,route[index]-route[index-1])<0)return false;
        var ahead=route[index]+leg*Math.Min(1,along+tolerance/MathF.Sqrt(length));
        return Connected(hull,edges,position,nearest,arrival:true) &&
            (ahead==nearest || Connected(hull,edges,position,ahead,arrival:true));
    }
    // A stopping point becomes a persistent hold. A temporary manoeuvre can bring
    // the hull close to it from the wrong side of a wall or a passing obstacle.
    internal static bool CanFinish(Vector2 position,Vector2 target,float tolerance,
        ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,bool complete,bool diverted)
    {
        return complete && !diverted && hull.Length>=3 && float.IsFinite(tolerance) && tolerance>=0 &&
            Vector2.DistanceSquared(position,target)<=tolerance*tolerance &&
            Connected(hull,edges,position,target,arrival:true);
    }

    // At a survey boundary the diver's access has not been verified yet.
    // Settling here may start another leg, never a permanent crew hold.
    internal static MissionStop ClassifyStop(bool canClose,bool precise,float error,bool needsRefinement)
    {
        if(!canClose || precise && !(error<3))return MissionStop.Approach;
        return precise && needsRefinement ? MissionStop.SurveyBoundary : MissionStop.Berth;
    }

    private static bool Connected(ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,Vector2 a,Vector2 b,
        bool arrival=false)
    {
        foreach(var edge in GeometryIndex.Get(edges).Query(hull,a,b,clearance:.75f))
        {
            if(!arrival && edge.Velocity.LengthSquared()>=.000001f)continue;
            if(!GeometrySweep.SafeMotion(hull,a,b,edge,0,0,.75f))return false;
            // SafeMotion permits retreat from an initial overlap. The actual
            // stand still has to clear the hull margin used by KeepPosition.
            if(arrival && GeometrySweep.Intersects(hull,b,b,edge,0,0,.5f))return false;
        }
        return true;
    }
}

/// <summary>Only new best progress toward the pending route corner resets the clock.</summary>
internal sealed class RouteProgressWatchdog
{
    internal const float Timeout=20;
    private Vector2[]? route;
    private float best;
    private int lastPending;
    private const float ProgressStep=.25f;
    private bool rejoining;
    internal bool Rejoining=>rejoining;
    internal float StalledSeconds {get;private set;}
    internal float BestProgress=>best;
    internal void Reset(){route=null;best=0;StalledSeconds=0;rejoining=false;}
    internal static float Measure(ReadOnlySpan<Vector2> nodes,int pending,Vector2 position)
    {
        if(nodes.IsEmpty || !GeometrySweep.Finite(position))return float.NaN;
        pending=Math.Clamp(pending,0,nodes.Length-1);
        float prefix=0;for(int i=1;i<=pending;i++)prefix+=Vector2.Distance(nodes[i-1],nodes[i]);
        return prefix-Vector2.Distance(position,nodes[pending]);
    }
    internal bool Observe(Vector2[] nodes,int pending,Vector2 position,float elapsed,bool travelling=true,
        bool diverted=false,bool? reconnected=true)
    {
        float progress=Measure(nodes,pending,position);
        if(!float.IsFinite(progress) || !float.IsFinite(elapsed) || elapsed<0){Reset();return false;}
        // An identical survey is not progress. A new launch point can shift the
        // prefix length even when the remaining route and real position are identical.
        bool changed=false;
        if(!ReferenceEquals(route,nodes))
        {
            int from=pending>0 && lastPending>0 && nodes.Length>1 ? 1 : 0;
            changed=route==null || route.Length!=nodes.Length ||
                !route.AsSpan(from).SequenceEqual(nodes.AsSpan(from));
            if(changed)
            {
                best=progress;StalledSeconds=0;rejoining=false;
            }
            else if(from>0)
            {
                best+=Vector2.Distance(nodes[0],nodes[1])-Vector2.Distance(route![0],route[1]);
            }
            route=nodes;
        }
        lastPending=pending;
        // A temporary manoeuvre owns the motion, never the navigation destination.
        // When control returns, a confirmed local dead end warrants a fresh route
        // immediately. An unfinished search has not established a dead end.
        // A pursuit can last the entire voyage. Count actual advances during
        // it, and keep the timeout live even if the pursuer changes repeatedly.
        if(diverted)rejoining=true;
        if(!travelling || changed)return false;
        if(!diverted && rejoining && reconnected.HasValue)
        {
            rejoining=false;
            if(!reconnected.Value)return true;
        }
        // Crossing the plane of a still-unconfirmed corner can put the hull
        // on the wrong side of a wall. Only the physical cursor can credit
        // that shortcut. A return toward this stale vertex is not new progress.
        bool pastCorner=pending>0 && pending<nodes.Length-1 &&
            Vector2.Dot(position-nodes[pending],nodes[pending]-nodes[pending-1])>0;
        if(!pastCorner && progress>=best+ProgressStep){best=progress;StalledSeconds=0;}
        else StalledSeconds+=Math.Min(elapsed,1);
        return StalledSeconds>=Timeout;
    }
}
