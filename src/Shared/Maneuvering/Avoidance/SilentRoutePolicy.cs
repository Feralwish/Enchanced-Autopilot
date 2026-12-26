using System.Diagnostics;
using System.Numerics;
namespace EnhancedAutopilot.Prototype;

internal readonly record struct AcousticSource(int Id,Vector2 Offset,float SoundRange,float Spread=0);
internal readonly record struct AcousticListener(int Id,Vector2 Position,Vector2 Velocity,float Hearing,float MaximumDistance,bool Attacking);
internal enum SilentRouteMode { Inactive, Direct, DetourAbove, DetourBelow, Wait, Defense }
internal readonly record struct SilentRouteDecision(SilentRouteMode Mode,Vector2 CommandVirtual,string Reason,float AcousticRisk,bool BudgetLimited=false);

// SoundRange is a native radius, not a logarithmic sound level. Sources are
// evaluated at their own positions; their radii are never added as decibels.
internal sealed class SilentRoutePolicy
{
    private int side;
    private float sideAge,waitAge;
    private Vector2? waitingAnchor;
    internal void Reset(){side=0;sideAge=waitAge=0;waitingAnchor=null;}

    internal SilentRouteDecision Plan(PhysicsSnapshot snapshot,Vector2[] hull,ObstacleEdge[] terrain,
        CreatureThreat[] creatures,AcousticSource[] sources,AcousticListener[] listeners,Vector2 route,
        Vector2 planned,float elapsed,float budgetMilliseconds=2)
    {
        if(listeners.Any(listener=>listener.Attacking))
        {Reset();return new(SilentRouteMode.Defense,planned,"",0);}
        if(sources.Length==0||listeners.Length==0||route.LengthSquared()<.01f||!snapshot.Model.CanPredict||!snapshot.State.IsFinite||hull.Length<3)
        {Reset();return new(SilentRouteMode.Direct,planned,"",0);}
        var model=snapshot.Model;var state=snapshot.State;
        elapsed=float.IsFinite(elapsed)?Math.Clamp(elapsed,0,.5f):0;sideAge+=elapsed;
        long deadline=float.IsFinite(budgetMilliseconds)?Stopwatch.GetTimestamp()+(long)(Math.Max(0,budgetMilliseconds)*Stopwatch.Frequency/1000):long.MaxValue;
        bool limited=false;
        if(Stopwatch.GetTimestamp()>=deadline)return new(SilentRouteMode.Direct,planned,"",0,true);
        var scene=GeometryIndex.Get(terrain);
        var bounds=SourceBounds.Capture(sources);
        bool Evaluate(Vector2 initial,Vector2? hold,out float exposure,out float progress,out Vector2 command)
        {
            var predicted=state;float total=0,peak=0;progress=0;exposure=0;command=initial;
            for(int step=0;step<40;step++)
            {
                if(Stopwatch.GetTimestamp()>deadline){limited=true;return false;}
                var control=hold is {} anchor?PositionKeeper.Command(model,predicted,anchor,true):
                    step<12?initial:PhysicsPredictor.BrakeCommand(model,predicted);
                if(step==0)command=control;
                var next=PhysicsPredictor.Step(model,predicted,control,.25f);
                if(!next.IsFinite)return false;
                foreach(var edge in scene.Query(hull,predicted.Position,next.Position,step*.25f,.25f,.8f))
                    if(!GeometrySweep.SafeMotion(hull,predicted.Position,next.Position,edge,step*.25f,.25f,.8f))return false;
                float risk=Risk((predicted.Position+next.Position)*.5f,(step+.5f)*.25f,sources,listeners,bounds);
                total+=risk*.25f;peak=Math.Max(peak,risk);predicted=next;
            }
            exposure=total/10*12+peak*8;
            progress=Vector2.Dot(predicted.Position-state.Position,Vector2.Normalize(route));
            return true;
        }
        if(!Evaluate(planned,null,out float directRisk,out float directProgress,out _))
            // The existing physical planner owns an unsafe/unverifiable baseline.
            // Acoustic optimization must not invent an unvalidated replacement.
            return new(SilentRouteMode.Direct,planned,"",0,limited);
        if(directRisk<.05f)
        {Reset();return new(SilentRouteMode.Direct,planned,"",directRisk);}
        float distance=Math.Max(10,model.MaximumHorizontalSpeed*4);
        float directScore=directRisk-directProgress/distance*2;
        float bestScore=directScore;var bestCommand=planned;int bestSide=0;
        var bestMode=SilentRouteMode.Direct;float bestRisk=directRisk;
        int[] order=side<0?new[]{-1,1}:new[]{1,-1};
        foreach(int candidateSide in order)
        foreach(float forward in new[]{25f,0f})
        {
            // When advancing diagonally would enter hearing range too early,
            // first clear laterally, then resume forward travel on a later tick.
            var offset=new Vector2(MathF.Sign(route.X)*forward,candidateSide*35);
            var candidate=RouteFollower.Command(model,state,offset);
            if(!Evaluate(candidate,null,out float risk,out float progress,out var command))continue;
            float score=risk-progress/distance*2+.25f;
            if(side==candidateSide)score-=.5f;
            else if(side!=0&&sideAge<3)score+=1.5f;
            if(score>=bestScore-.4f)continue;
            bestScore=score;bestCommand=command;bestSide=candidateSide;bestRisk=risk;
            bestMode=candidateSide>0?SilentRouteMode.DetourAbove:SilentRouteMode.DetourBelow;
        }
        Vector2 holdPoint=waitingAnchor??state.Position;
        if(Evaluate(Vector2.Zero,holdPoint,out float waitRisk,out _,out var holdCommand))
        {
            float score=waitRisk+.8f+Math.Min(2,waitAge*.15f);
            if(score<bestScore-.4f){bestScore=score;bestCommand=holdCommand;bestSide=0;bestMode=SilentRouteMode.Wait;bestRisk=waitRisk;}
        }
        if(bestMode==SilentRouteMode.Wait){waitingAnchor=holdPoint;waitAge+=elapsed;}
        else{waitingAnchor=null;waitAge=0;}
        if(side!=bestSide){side=bestSide;sideAge=0;}
        string reason=bestMode switch
        {
            SilentRouteMode.DetourAbove or SilentRouteMode.DetourBelow=>"МАНЁВР (СНИЖЕНИЕ СЛЫШИМОСТИ)",
            SilentRouteMode.Wait=>"УДЕРЖАНИЕ (ОЖИДАНИЕ ТИХОГО ПРОХОДА)",
            _=>""
        };
        return new(bestMode,bestCommand,reason,bestRisk,limited);
    }

    // Bound the entire ship once, including overflow spread. The exact risk
    // inside that bound is still the maximum over the individual sources.
    internal readonly record struct SourceBounds(float Offset,float Range,float Spread)
    {
        internal static SourceBounds Capture(ReadOnlySpan<AcousticSource> sources)
        {
            float offset=0,range=0,spread=0;
            foreach(var source in sources)
            {
                offset=Math.Max(offset,source.Offset.Length());
                range=Math.Max(range,source.SoundRange);
                spread=Math.Max(spread,source.Spread);
            }
            return new(offset,range,spread);
        }
    }

    internal static float Risk(Vector2 vessel,float time,ReadOnlySpan<AcousticSource> sources,ReadOnlySpan<AcousticListener> listeners)
        =>Risk(vessel,time,sources,listeners,SourceBounds.Capture(sources));

    private static float Risk(Vector2 vessel,float time,ReadOnlySpan<AcousticSource> sources,ReadOnlySpan<AcousticListener> listeners,SourceBounds bounds)
    {
        float loudest=0;
        foreach(var listener in listeners)
        {
            if(listener.Attacking||!float.IsFinite(listener.Hearing)||listener.Hearing<=0)continue;
            var position=listener.Position+listener.Velocity*time;
            float maxRadius=bounds.Range*listener.Hearing;
            if(listener.MaximumDistance>=0)maxRadius=Math.Min(maxRadius,listener.MaximumDistance);
            float reach=bounds.Offset+(maxRadius+bounds.Spread)*1.1f+.01f;
            if(Vector2.DistanceSquared(vessel,position)>reach*reach)continue;
            foreach(var source in sources)
            {
                float radius=source.SoundRange*listener.Hearing;
                if(listener.MaximumDistance>=0)radius=Math.Min(radius,listener.MaximumDistance);
                // Only the bounded overflow source uses Spread: geometric source
                // displacement is not multiplied by the creature's hearing ability.
                radius+=Math.Max(0,source.Spread);
                if(!float.IsFinite(radius)||radius<=0)continue;
                float distance=Vector2.Distance(vessel+source.Offset,position);
                // Include a small approach band outside the exact native threshold;
                // native current SoundRange remains the centre of the risk function.
                loudest=Math.Max(loudest,Math.Clamp((radius*1.1f-distance)/(radius*.4f),0,1));
                if(loudest==1)return 1;
            }
        }
        return loudest;
    }
}
