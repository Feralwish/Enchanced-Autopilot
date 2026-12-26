using System;
using System.Buffers;
using System.Linq;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal enum EnvironmentKind { Flora, Web, Vent, Crystal, Force }
internal enum EnvironmentShape { Circle, Capsule, Box }

// All dimensions and positions are simulation units; a capsule's HalfSize.Y is
// the half length between end-circle centres. Radius excludes the soft margin.
internal readonly record struct EnvironmentHazard(EnvironmentKind Kind, EnvironmentShape Shape,
    Vector2 Center, Vector2 HalfSize, float Radius, float Rotation, float Margin, float Cost);

/// <summary>Immutable route costs and separate opt-in ship exclusion geometry.</summary>
internal sealed class EnvironmentRoute
{
    private const int StackZones=256;
    // Keep an unavoidable web traversable, even when it can stall the vessel.
    private const float MaximumWebDelay=8;
    internal float MaximumPenalty=>WebCount>0?MaximumWebDelay:2;
    private readonly Vector2[] hull;
    private readonly EnvironmentHazard[] hazards;
    private readonly EnvironmentHazard[] required=Array.Empty<EnvironmentHazard>();
    private Vector2[][]? requiredGeometry;
    private readonly Vector2 minimum,maximum;
    private readonly Dictionary<(int X,int Y),int[]> grid=new();
    private readonly int[] unindexed=Array.Empty<int>();
    private readonly int capturedCount;
    private readonly bool ignoreWeb;
    private readonly Vector2? finalGoal;
    internal int Count=>capturedCount;
    internal int FloraCount {get;}
    internal int WebCount {get;}
    internal int VentCount {get;}
    internal int CrystalCount {get;}
    internal int ForceCount {get;}
    internal int DroppedCount {get;}
    internal static EnvironmentRoute Empty {get;}=new(Array.Empty<Vector2>(),Array.Empty<EnvironmentHazard>());

    internal EnvironmentRoute(Vector2[] shape,EnvironmentHazard[] zones,bool ignoreWeb=false,Vector2? finalGoal=null)
    {
        this.ignoreWeb=ignoreWeb;
        this.finalGoal=finalGoal is {} goal && Finite(goal)?goal:null;
        if(shape.Length<3 || shape.Length>128 || shape.Any(p=>!Finite(p)))
        {hull=Array.Empty<Vector2>();hazards=Array.Empty<EnvironmentHazard>();return;}
        hull=shape.ToArray();minimum=hull.Aggregate(Vector2.Min);maximum=hull.Aggregate(Vector2.Max);
        var valid=zones.Where(Valid).ToArray();
        required=valid.Where(z=>z.Kind is EnvironmentKind.Crystal or EnvironmentKind.Vent or EnvironmentKind.Web).Distinct().ToArray();
        capturedCount=valid.Length;DroppedCount=zones.Length-valid.Length;
        FloraCount=valid.Count(z=>z.Kind==EnvironmentKind.Flora);
        WebCount=valid.Count(z=>z.Kind==EnvironmentKind.Web);
        VentCount=valid.Count(z=>z.Kind==EnvironmentKind.Vent);
        CrystalCount=valid.Count(z=>z.Kind==EnvironmentKind.Crystal);
        ForceCount=valid.Count(z=>z.Kind==EnvironmentKind.Force);
        // Identical geometry is evaluated once. Summed strength preserves the
        // pointwise capped exposure, including gradients in a dense modded cloud.
        hazards=valid.GroupBy(z=>z with{Cost=0}).Select(g=>g.Key with
            {Cost=(float)Math.Min(float.MaxValue,g.Sum(z=>(double)z.Cost))}).ToArray();
        var cells=new Dictionary<(int,int),List<int>>();var overflow=new List<int>();
        for(int i=0;i<hazards.Length;i++)
        {
            Bounds(hazards[i],out var low,out var high);
            int x0=Cell(low.X),x1=Cell(high.X),y0=Cell(low.Y),y1=Cell(high.Y);
            if((long)(x1-x0+1)*(y1-y0+1)>64){overflow.Add(i);continue;}
            for(int x=x0;x<=x1;x++)for(int y=y0;y<=y1;y++)
            {if(!cells.TryGetValue((x,y),out var list))cells[(x,y)]=list=new();list.Add(i);}
        }
        foreach(var pair in cells)grid[pair.Key]=pair.Value.ToArray();unindexed=overflow.ToArray();
    }

    internal IEnumerable<Vector2[]> RequiredGeometry()=>requiredGeometry??=EnvironmentSafety.Capture(required,ignoreWeb,finalGoal).ToArray();

    private static bool Valid(EnvironmentHazard z)=>Enum.IsDefined(z.Kind) && Enum.IsDefined(z.Shape) &&
        Finite(z.Center) && Finite(z.HalfSize) && z.HalfSize.X>=0 && z.HalfSize.Y>=0 &&
        float.IsFinite(z.Radius) && z.Radius>=0 && float.IsFinite(z.Rotation) &&
        float.IsFinite(z.Margin) && z.Margin>=0 && float.IsFinite(z.Cost) && z.Cost>0 &&
        (z.Shape!=EnvironmentShape.Circle || z.Radius>0) &&
        (z.Shape!=EnvironmentShape.Box || z.HalfSize.X>0 && z.HalfSize.Y>0);

    private readonly record struct ExposureEvent(float Time,int Index,bool Entering);
    private static int Cell(float value)=>(int)Math.Clamp(Math.Floor(value/64d),-1000000,1000000);
    private void Bounds(EnvironmentHazard z,out Vector2 low,out Vector2 high)
    {var extent=Extent(z)+new Vector2(z.Margin);low=z.Center-extent-maximum;high=z.Center+extent-minimum;}

    // Mean pointwise-capped exposure. An event sweep integrates only the zones
    // overlapping each interval, so narrow clouds survive long route shortcuts.
    internal float Penalty(Vector2 from,Vector2 to)
    {
        int size=hazards.Length;
        if(size==0 || !Finite(from) || !Finite(to))return 0;
        // Bound stack use, not the number of zones in the survey. Large maps
        // borrow buffers only for the duration of this synchronous query.
        if(size<=StackZones)
            return Integrate(from,to,stackalloc int[size*2],stackalloc ExposureEvent[size*2]);
        var indices=ArrayPool<int>.Shared.Rent(checked(size*2));
        try
        {
            var events=ArrayPool<ExposureEvent>.Shared.Rent(size*2);
            try{return Integrate(from,to,indices,events);}
            finally{ArrayPool<ExposureEvent>.Shared.Return(events);}
        }
        finally{ArrayPool<int>.Shared.Return(indices);}
    }

    private float Integrate(Vector2 from,Vector2 to,Span<int> indices,Span<ExposureEvent> events)
    {
        var candidates=indices[..hazards.Length];
        var slots=indices.Slice(hazards.Length,hazards.Length);
        int count=0;
        int x0=Cell(Math.Min(from.X,to.X)),x1=Cell(Math.Max(from.X,to.X));
        int y0=Cell(Math.Min(from.Y,to.Y)),y1=Cell(Math.Max(from.Y,to.Y));
        if((long)(x1-x0+1)*(y1-y0+1)>256)
        {for(int i=0;i<hazards.Length;i++)candidates[count++]=i;}
        else
        {
            slots.Clear();
            for(int x=x0;x<=x1;x++)for(int y=y0;y<=y1;y++)if(grid.TryGetValue((x,y),out var entries))
                foreach(int index in entries)if(slots[index]==0){slots[index]=1;candidates[count++]=index;}
            foreach(int index in unindexed)if(slots[index]==0){slots[index]=1;candidates[count++]=index;}
        }
        if(count==0)return 0;
        int eventCount=0;
        for(int i=0;i<count;i++)
        {
            int index=candidates[i];var z=hazards[index];
            if(z.Kind==EnvironmentKind.Web && ignoreWeb && finalGoal==null)continue;
            Bounds(z,out var minimumPosition,out var maximumPosition);
            float low=0,high=1;
            if(!Clip(from.X,to.X,minimumPosition.X,maximumPosition.X,ref low,ref high) ||
               !Clip(from.Y,to.Y,minimumPosition.Y,maximumPosition.Y,ref low,ref high))continue;
            if(low==high)continue;
            events[eventCount++]=new(low,index,true);events[eventCount++]=new(high,index,false);
        }
        if(eventCount==0)return 0;
        if(Vector2.DistanceSquared(from,to)<.000001f)return PointCost(from,candidates[..count]);
        events=events[..eventCount];events.Sort(static(a,b)=>a.Time.CompareTo(b.Time));
        // Every exit follows its own entry. Only the candidate slots are used.
        foreach(int index in candidates[..count])slots[index]=-1;
        Span<int> active=candidates;
        int activeCount=0,e=0;float total=0,length=Vector2.Distance(from,to);
        Span<int> kinds=stackalloc int[5];kinds.Clear();int kindMask=0;
        while(e<events.Length)
        {
            float start=events[e].Time;
            do
            {
                var change=events[e++];
                int kind=(int)hazards[change.Index].Kind;
                if(change.Entering){slots[change.Index]=activeCount;active[activeCount++]=change.Index;kinds[kind]++;kindMask|=1<<kind;}
                else if(slots[change.Index]>=0)
                {int slot=slots[change.Index];int moved=active[--activeCount];active[slot]=moved;slots[moved]=slot;slots[change.Index]=-1;if(--kinds[kind]==0)kindMask&=~(1<<kind);}
            }while(e<events.Length && events[e].Time==start);
            if(e>=events.Length || activeCount==0)continue;
            float width=events[e].Time-start;if(width<=0)continue;
            int samples=Math.Clamp((int)MathF.Ceiling(width*length),8,128);float sum=0;
            for(int sample=0;sample<samples;sample++)
                sum+=PointCost(Vector2.Lerp(from,to,start+width*(sample+.5f)/samples),active[..activeCount],kindMask);
            total+=width*sum/samples;
        }
        return float.IsFinite(total)?Math.Clamp(total,0,MaximumPenalty):0;
    }

    private float PointCost(Vector2 position,ReadOnlySpan<int> indices,int kindMask=31)
    {
        Span<float> costs=stackalloc float[5];costs.Clear();
        foreach(int index in indices)
        {
            var z=hazards[index];int kind=(int)z.Kind;
            float cap=z.Kind switch
            {
                EnvironmentKind.Flora=>.2f,
                EnvironmentKind.Web=>MaximumWebDelay,
                EnvironmentKind.Force=>1,
                _=>2
            };
            if(costs[kind]>=cap)continue;
            if(z.Kind==EnvironmentKind.Web && ignoreWeb && (finalGoal==null || Vector2.DistanceSquared(position,finalGoal.Value)<=80*80))continue;
            float distance=Distance(z,position);
            float weight=z.Margin>0?Math.Clamp(1-distance/z.Margin,0,1):distance<=.0001f?1:0;
            costs[kind]=Math.Min(cap,costs[kind]+z.Cost*weight);
            if(costs[kind]>=cap)kindMask&=~(1<<kind);
            if(kindMask==0 || costs[(int)EnvironmentKind.Web]>=MaximumWebDelay)break;
        }
        float other=Math.Min(2,costs[0]+costs[2]+costs[3]+costs[4]);
        return Math.Min(MaximumWebDelay,other+costs[(int)EnvironmentKind.Web]);
    }

    // LimitVelocity applies a mass-scaled braking force above its velocity
    // threshold. Estimate travel time at peak drag, independent of the current
    // fluctuation phase. Weak webs still retain the original soft preference.
    internal static float WebCost(PhysicsModel model,float deceleration,float threshold)
    {
        const float minimum=.6f;
        float speed=model.MaximumHorizontalSpeed;
        if(!float.IsFinite(speed)||speed<=0||!float.IsFinite(deceleration)||deceleration<=0||
            !float.IsFinite(threshold))return minimum;
        float reserve=Math.Max(0,model.HorizontalForce/model.Mass-deceleration);
        float through=Math.Max(Math.Abs(threshold),MathF.Sqrt(reserve/model.DragX));
        return through>0?Math.Clamp(speed/through-1,minimum,MaximumWebDelay):MaximumWebDelay;
    }

    private static Vector2 Extent(EnvironmentHazard z)
    {
        if(z.Shape==EnvironmentShape.Circle)return new(z.Radius);
        float c=Math.Abs(MathF.Cos(z.Rotation)),s=Math.Abs(MathF.Sin(z.Rotation));
        if(z.Shape==EnvironmentShape.Capsule)return new(s*z.HalfSize.Y+z.Radius,c*z.HalfSize.Y+z.Radius);
        return new(c*z.HalfSize.X+s*z.HalfSize.Y,s*z.HalfSize.X+c*z.HalfSize.Y);
    }

    private float Distance(EnvironmentHazard z,Vector2 position)
    {
        // Work in zone coordinates, preserving actual body rotation.
        float c=MathF.Cos(z.Rotation),s=MathF.Sin(z.Rotation);
        Vector2 Local(Vector2 p){var d=p+position-z.Center;return new(c*d.X+s*d.Y,-s*d.X+c*d.Y);}
        bool Inside(Vector2 point)
        {
            bool inside=false;var a=Local(hull[^1]);
            foreach(var vertex in hull)
            {
                var b=Local(vertex);
                if((a.Y>point.Y)!=(b.Y>point.Y) && point.X<(b.X-a.X)*(point.Y-a.Y)/(b.Y-a.Y)+a.X)inside=!inside;
                a=b;
            }
            return inside;
        }
        if(Inside(Vector2.Zero))return 0;
        Vector2 cap=new(0,z.HalfSize.Y);
        if(z.Shape==EnvironmentShape.Capsule && (Inside(cap)||Inside(-cap)))return 0;
        float best=float.PositiveInfinity;var previous=Local(hull[^1]);
        foreach(var vertex in hull)
        {
            var next=Local(vertex);
            if(z.Shape==EnvironmentShape.Circle)best=Math.Min(best,PointSegmentSquared(Vector2.Zero,previous,next));
            else if(z.Shape==EnvironmentShape.Capsule)best=Math.Min(best,SegmentSquared(-cap,cap,previous,next));
            else
            {
                var h=z.HalfSize;
                if(Math.Abs(next.X)<=h.X && Math.Abs(next.Y)<=h.Y)return 0;
                Vector2 a=new(-h.X,-h.Y),b=new(h.X,-h.Y),d=new(-h.X,h.Y),e=new(h.X,h.Y);
                best=Math.Min(best,Math.Min(Math.Min(SegmentSquared(previous,next,a,b),SegmentSquared(previous,next,b,e)),
                    Math.Min(SegmentSquared(previous,next,e,d),SegmentSquared(previous,next,d,a))));
            }
            previous=next;
        }
        return Math.Max(0,MathF.Sqrt(best)-(z.Shape==EnvironmentShape.Box?0:z.Radius));
    }

    private static bool Clip(float a,float b,float min,float max,ref float low,ref float high)
    {
        float d=b-a;if(Math.Abs(d)<.000001f)return a>=min && a<=max;
        float x=(min-a)/d,y=(max-a)/d;if(x>y)(x,y)=(y,x);
        low=Math.Max(low,x);high=Math.Min(high,y);return low<=high;
    }
    private static float PointSegmentSquared(Vector2 p,Vector2 a,Vector2 b)
    {var d=b-a;float length=d.LengthSquared();return Vector2.DistanceSquared(p,a+d*(length>0?Math.Clamp(Vector2.Dot(p-a,d)/length,0,1):0));}
    private static float Cross(Vector2 a,Vector2 b)=>a.X*b.Y-a.Y*b.X;
    private static float SegmentSquared(Vector2 a,Vector2 b,Vector2 c,Vector2 d)
    {
        float denominator=Cross(b-a,d-c);
        if(Math.Abs(denominator)>.000001f)
        {float t=Cross(c-a,d-c)/denominator,u=Cross(c-a,b-a)/denominator;if(t>=0 && t<=1 && u>=0 && u<=1)return 0;}
        return Math.Min(Math.Min(PointSegmentSquared(a,c,d),PointSegmentSquared(b,c,d)),
            Math.Min(PointSegmentSquared(c,a,b),PointSegmentSquared(d,a,b)));
    }
    private static bool Finite(Vector2 p)=>float.IsFinite(p.X) && float.IsFinite(p.Y);

    // Compare force to a conservative usable counter-acceleration. Pump lag reduces
    // short-term vertical reserve; ordinary broad currents with enough authority cost0.
    internal static float ForceCost(PhysicsModel model,Vector2 acceleration)
    {
        if(model==null || !Finite(acceleration))return 0;
        float counter=model.ForceFor(-acceleration.X);
        float horizontal=model.Mass>0 && float.IsFinite(model.Mass) && float.IsFinite(counter)?Math.Max(0,counter/model.Mass):0;
        float vertical=0;
        if(model.TotalHullVolume>0 && float.IsFinite(model.TotalHullVolume) && model.BallastVolume>0 && float.IsFinite(model.BallastVolume) &&
            model.PumpFlowPerSecond>0 && float.IsFinite(model.PumpFlowPerSecond) && float.IsFinite(model.FixedWaterVolume))
        {
            float limit=acceleration.Y>0 ? model.MaximumBallastTarget : model.MinimumBallastTarget;
            float endpoint=PhysicsPredictor.Buoyancy(model,model.FixedWaterVolume+model.BallastVolume*limit);
            vertical=(acceleration.Y>0?-endpoint:endpoint)*Math.Clamp(5*model.PumpFlowPerSecond/model.BallastVolume,0,1);
        }
        else if(model.TotalHullVolume>0 && model.DirectVertical)
        {
            float drift=PhysicsPredictor.Buoyancy(model,model.FixedWaterVolume);
            vertical=acceleration.Y>0?-drift:drift;
        }
        // A flow-linked thruster cannot sustain a force when the pumps stop.
        if(model.Mass>0 && !model.LiftFollowsFlow)
            vertical+=(acceleration.Y>0?model.DownForce:model.UpForce)/model.Mass;
        if(!float.IsFinite(vertical))vertical=0;
        static float Lack(float force,float authority)=>Math.Abs(force)<.05f?0:Math.Clamp((Math.Abs(force)*1.25f-authority)/(Math.Abs(force)*1.25f),0,1);
        return Math.Max(Lack(acceleration.X,horizontal),Lack(acceleration.Y,vertical));
    }
}
