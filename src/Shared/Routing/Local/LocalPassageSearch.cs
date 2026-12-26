using System.Diagnostics;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Incremental search for one local displacement. A label includes the
// direction of entry, and, for traffic, the delay relative to a direct leg.
// LocalRoute owns commitment, reuse and verification against the live frame.
internal sealed class LocalPassageSearch
{
    private const int Directions=GridTravel.Directions;
    private readonly PriorityQueue<int,float> open=new();
    private readonly GridTravel grid=new();
    private struct Arrival
    {
        internal float Cost,Time;
        internal int Parent;
        internal bool Closed;
    }
    private struct Cell
    {
        internal float Best,Room,Direct;
        internal int Incoming;
        internal ushort Tested,Clear;
    }
    private Arrival[] labels=[];
    private Cell[] cells=[];
    private ObstacleEdge[] terrain=[];
    private GeometryIndex geometry=GeometryIndex.Get([]);
    private Vector2[] shape=[];
    private Vector2 origin,velocity,goal,aim,exit;
    private bool rolling,passing;
    private int width,centre,stride;
    private float step,comfort,finalCost;
    private int finish;
    private RouteMetric metric;
    private RouteTrafficForecast? traffic;
    private Func<Vector2,Vector2,float>? penalty;
    internal bool Pending {get;private set;}
    internal bool ReachedBoundary {get;private set;}

    internal void Reset()
    {
        open.Clear();Pending=ReachedBoundary=false;
        traffic=null;penalty=null;
    }

    internal void Begin(PhysicsState state,ReadOnlySpan<Vector2> hull,ReadOnlySpan<ObstacleEdge> edges,
        Vector2 target,int radius,float spacing,float clearance,RouteMetric travel,
        RouteTrafficForecast? forecast,Func<Vector2,Vector2,float>? exposure,Vector2? continuation)
    {
        Reset();
        origin=state.Position;velocity=state.Velocity;goal=target;
        rolling=continuation.HasValue;
        aim=continuation??target;
        centre=radius;width=2*centre+1;step=spacing;comfort=clearance;
        metric=travel;traffic=forecast;penalty=exposure;
        grid.Set(metric,step);
        int fixedCount=0;
        foreach(var edge in edges)if(edge.Velocity.LengthSquared()<.000001f)fixedCount++;
        if(terrain.Length!=fixedCount)terrain=new ObstacleEdge[fixedCount];
        int write=0;
        foreach(var edge in edges)if(edge.Velocity.LengthSquared()<.000001f)terrain[write++]=edge;
        geometry=GeometryIndex.Get(terrain);
        // When the direct static corridor is open, a transient crossing does
        // not justify backing up and circling to spend time. The short-term
        // controller still owns evasive braking and yielding.
        passing=traffic!=null && LocalRoute.Clear(hull,geometry,origin,goal)
            && RouteMetric.Environment(penalty?.Invoke(origin,goal)??0)<.05f
            && traffic.Conflicts(hull,origin,goal,0,metric.Entry(velocity,goal-origin));
        if(shape.Length!=hull.Length)shape=new Vector2[hull.Length];
        hull.CopyTo(shape);
        stride=traffic==null?Directions:3*Directions;
        int count=width*width;
        if(cells.Length<count)cells=new Cell[count];
        if(labels.Length<count*stride)labels=new Arrival[count*stride];
        Array.Fill(cells,new Cell{Best=float.PositiveInfinity,Room=float.NaN,Direct=-1},0,count);
        Array.Fill(labels,new Arrival{Cost=float.PositiveInfinity,Parent=-1},0,count*stride);
        int start=(centre*width+centre)*stride+GridTravel.Entry;
        labels[start].Cost=0;finish=-1;finalCost=float.PositiveInfinity;
        open.Enqueue(start,metric.Seconds(aim-origin));Pending=true;
    }

    private Vector2 Point(int id)=>origin+new Vector2(id%width-centre,id/width-centre)*step;

    private float Room(int cell,Vector2 p)
    {
        if(float.IsNaN(cells[cell].Room))cells[cell].Room=RoomPenalty(p);
        return cells[cell].Room;
    }

    private float RoomPenalty(Vector2 point)
    {
        if(comfort>0)return RouteComfort.PointPenalty(shape,terrain,point,comfort,geometry);
        foreach(var edge in geometry.Query(shape,point,point,clearance:4))
            if(GeometrySweep.Intersects(shape,point,point,edge,0,0,4))return .3f;
        return 0;
    }

    private bool Passable(int id,int d,Vector2 from,Vector2 to)
    {
        int mask=1<<d;
        ref var cell=ref cells[id];
        if((cell.Tested&mask)==0)
        {
            if(LocalRoute.Clear(shape,geometry,from,to))cell.Clear|=(ushort)mask;
            cell.Tested|=(ushort)mask;
        }
        return (cell.Clear&mask)!=0;
    }

    private int Window(int cell,Vector2 point,float seconds)
    {
        if(traffic==null)return 0;
        if(cells[cell].Direct<0)cells[cell].Direct=traffic.Seconds(point-origin);
        float delay=seconds-cells[cell].Direct;
        // Beyond the prediction window arrival time no longer changes cost.
        if(seconds>=traffic.Horizon)return 2;
        return delay<1?0:delay<4?1:2;
    }

    private bool Revisits(int node,int dest)
    {
        // Never burn time in a loop to evade a forecast.
        for(int i=node;i>=0;i=labels[i].Parent)if(i/stride==dest)return true;
        return false;
    }

    private float Cost(int node,Vector2 from,Vector2 to,float travel,float turn,float room)
    {
        float risk=traffic?.Conflicts(shape,from,to,labels[node].Time,turn)==true?1:0;
        float exposure=RouteMetric.Environment(penalty?.Invoke(from,to)??0);
        float cost=labels[node].Cost+turn+RouteMetric.Weighted(travel,room,exposure,risk);
        if(velocity.LengthSquared()<.0001f)return cost;
        return Math.Max(cost,metric.Seconds(to-origin)+metric.Entry(velocity,to-origin));
    }

    private float Estimate(Vector2 point)=>rolling ? metric.Seconds(aim-point)
        : grid.LowerBound(goal-point,step,metric.Seconds(goal-point));

    // A clipped endpoint marks progress, not an instruction to return to the
    // old bearing. Score continuation but publish only the verified prefix.
    private void Consider(int node,Vector2 point,Vector2 incoming,float cost)
    {
        if(rolling)
        {
            var tail=aim-point;
            float seconds=metric.Seconds(tail);
            cost+=seconds+metric.Turn(incoming,tail);
            if(cost>=finalCost)return;
            var glimpse=point+tail*Math.Min(1,2*step/Math.Max(.001f,tail.Length()));
            cost+=metric.Seconds(glimpse-point)*RouteComfort.Penalty(shape,terrain,point,glimpse,comfort,penalty,geometry);
        }
        if(cost<finalCost){finalCost=cost;finish=node;exit=point;}
    }

    internal List<Vector2>? Step(long deadline)
    {
        while(open.TryPeek(out int node,out float bound) && bound<finalCost)
        {
            if(Stopwatch.GetTimestamp()>deadline)return null;
            open.Dequeue();
            ref var arrival=ref labels[node];
            if(arrival.Closed)continue;
            arrival.Closed=true;
            int cell=node/stride,incoming=node%Directions;
            int x=cell%width,y=cell/width;
            if(x==0 || y==0 || x==width-1 || y==width-1)ReachedBoundary=true;
            var point=Point(cell);
            var last=goal-point;
            if(rolling && Vector2.Dot(point-goal,goal-origin)>=-.001f)
            {
                Consider(node,point,GridTravel.Delta(incoming)*step,arrival.Cost);
                continue;
            }
            if(last.LengthSquared()<step*step*2.1f && LocalRoute.Clear(shape,geometry,point,goal))
            {
                float turn=incoming==GridTravel.Entry?metric.Entry(velocity,last):metric.Turn(GridTravel.Delta(incoming)*step,last);
                float candidate=Cost(node,point,goal,metric.Seconds(last),turn,(Room(cell,point)+RoomPenalty(goal))*.5f);
                Consider(node,goal,last,candidate);
            }
            if(last.LengthSquared()<.0001f)continue;
            for(int d=0;d<Directions;d++)
            {
                if(d==GridTravel.Entry)continue;
                int nx=x+d%3-1,ny=y+d/3-1;
                if(nx<0 || nx>=width || ny<0 || ny>=width)continue;
                int id=ny*width+nx;
                var to=Point(id);
                if(passing && Vector2.Dot(to-point,goal-origin)<-.001f)continue;
                float turn=incoming==GridTravel.Entry?metric.Entry(velocity,to-point):grid.Bend[incoming*Directions+d];
                float lower=arrival.Cost+turn+grid.Time[d];
                ref var dest=ref cells[id];
                if(traffic==null && lower>=dest.Best && grid.Dominated(dest.Incoming,d,lower-dest.Best)
                    && Vector2.DistanceSquared(to,goal)>=step*step*2.1f
                    && (!rolling || Vector2.Dot(to-goal,goal-origin)<-.001f))continue;
                float seconds=arrival.Time+turn+(traffic?.Seconds(to-point)??grid.Time[d]);
                int key=id*stride+Window(id,to,seconds)*Directions+d;
                if(labels[key].Closed || lower>=labels[key].Cost)continue;
                float estimate=Estimate(to);
                if(lower+estimate>=finalCost || !Passable(cell,d,point,to))continue;
                if((id==centre*width+centre || float.IsFinite(dest.Best)) && Revisits(node,id))continue;
                float cost=Cost(node,point,to,grid.Time[d],turn,(Room(cell,point)+Room(id,to))*.5f);
                if(cost>=labels[key].Cost || cost+estimate>=finalCost)continue;
                if(cost<dest.Best){dest.Best=cost;dest.Incoming=d;}
                labels[key]=new Arrival{Cost=cost,Time=seconds,Parent=node};
                open.Enqueue(key,cost+estimate);
            }
        }
        Pending=false;
        if(finish<0)return null;
        var path=new List<Vector2>{exit};
        for(int i=finish;labels[i].Parent>=0;i=labels[i].Parent)
        {
            var p=Point(i/stride);
            if(Vector2.DistanceSquared(p,path[^1])>.0001f)path.Add(p);
        }
        path.Reverse();
        return path;
    }
}
