using System.Numerics;
using System.Runtime.InteropServices;

namespace EnhancedAutopilot.Prototype;

// Immutable scene snapshots. Static buckets are shared when only dynamic bodies
// move; each snapshot owns its query scratch. No candidate count truncation.
internal sealed class GeometryIndex
{
    private const float CellSize=32;
    private const int MaximumEdgeCells=256,MaximumQueryCells=4096;
    [ThreadStatic] private static List<GeometryIndex>? recent;
    private static int generation;
    // Terrain precedes moving bodies and the four sensor walls in the common
    // case. Keep the immutable prefix and copy only from the first nonstatic
    // edge onwards. Interleaved static edges in the tail are verified as well.
    private readonly ObstacleEdge[] terrain,tail;
    private ObstacleEdge[]? all;
    private readonly Grid grid;
    private readonly Grid? motionGrid;
    private const float MotionHorizon=60;
    private readonly int[] moving,invalid,marks,ids;
    private ObstacleEdge[] selected=[];
    private int stamp,count;
    internal int LastCandidates=>count;
    internal int StaticGeneration=>grid.Generation;
    internal int Count=>terrain.Length+tail.Length;

    // Clip the peer's entire relative path against the same square that
    // bounds our survey. A crossing may start and finish outside it.
    internal static bool EntersSurvey(Vector2 offset,Vector2 velocity,float reach)
    {
        if(!GeometrySweep.Finite(offset)||!GeometrySweep.Finite(velocity)||!float.IsFinite(reach))return true;
        if(Math.Abs(offset.X)<=reach && Math.Abs(offset.Y)<=reach)return true;
        double x=offset.X,y=offset.Y,vx=velocity.X,vy=velocity.Y;
        if(x>reach && x+vx*MotionHorizon>reach || x< -reach && x+vx*MotionHorizon< -reach ||
           y>reach && y+vy*MotionHorizon>reach || y< -reach && y+vy*MotionHorizon< -reach)return false;
        // The remaining separating axis is perpendicular to the segment.
        return Math.Abs(x*vy-y*vx)<=reach*(Math.Abs(vx)+Math.Abs(vy));
    }

    private sealed class Grid
    {
        internal readonly int Generation=System.Threading.Interlocked.Increment(ref generation);
        internal readonly Dictionary<(int,int),List<int>> Cells=new();
        internal readonly List<int> Wide=new();
    }
    internal static GeometryIndex Get(ReadOnlySpan<ObstacleEdge> source)
    {
        recent??=[];
        foreach(var scene in recent)
            if(source.Length==scene.Count && Equal(source[scene.terrain.Length..],scene.tail) &&
                Equal(source[..scene.terrain.Length],scene.terrain))return scene;
        GeometryIndex? reuse=null;
        foreach(var scene in recent)if(scene.SameStatics(source)){reuse=scene;break;}
        var result=new GeometryIndex(source,reuse);
        recent.Insert(0,result);if(recent.Count>4)recent.RemoveAt(4);
        return result;
    }
    // A byte match proves every field is identical. Different struct padding
    // or a signed zero can still represent equal edges, so compare by value
    // before treating such a difference as a change. Never rely on a hash.
    private static bool Equal(ReadOnlySpan<ObstacleEdge> a,ReadOnlySpan<ObstacleEdge> b) =>
        MemoryMarshal.AsBytes(a).SequenceEqual(MemoryMarshal.AsBytes(b)) || a.SequenceEqual(b);
    private ObstacleEdge Edge(int index) => index<terrain.Length?terrain[index]:tail[index-terrain.Length];
    private static int Kind(ObstacleEdge e)=>!GeometrySweep.Finite(e.A)||!GeometrySweep.Finite(e.B)||!GeometrySweep.Finite(e.Velocity)?2:
        e.QueryBoundary||e.Velocity!=Vector2.Zero?1:0;
    private bool SameStatics(ReadOnlySpan<ObstacleEdge> source)
    {
        if(source.Length!=Count || !Equal(source[..terrain.Length],terrain))return false;
        source=source[terrain.Length..];
        for(int i=0;i<source.Length;i++)
        {
            int kind=Kind(source[i]);
            if(kind!=Kind(tail[i]) || kind==0 && source[i]!=tail[i])return false;
        }
        return true;
    }
    private GeometryIndex(ReadOnlySpan<ObstacleEdge> source,GeometryIndex? reuse)
    {
        marks=new int[source.Length];ids=new int[source.Length];
        if(reuse!=null)
        {
            grid=reuse.grid;terrain=reuse.terrain;
            moving=reuse.moving;invalid=reuse.invalid;
        }
        else
        {
            grid=new();
            var dynamicIds=new List<int>();var invalidIds=new List<int>();
            int prefix=source.Length;
            for(int i=0;i<source.Length;i++)
            {
                int kind=Kind(source[i]);
                if(kind!=0)
                {
                    prefix=Math.Min(prefix,i);
                    (kind==2?invalidIds:dynamicIds).Add(i);
                    continue;
                }
                var low=Vector2.Min(source[i].A,source[i].B);var high=Vector2.Max(source[i].A,source[i].B);
                if(!Cells(low,high,out int x0,out int y0,out int x1,out int y1) ||
                    (double)((long)x1-x0+1)*((long)y1-y0+1)>MaximumEdgeCells){grid.Wide.Add(i);continue;}
                for(long y=y0;y<=y1;y++)for(long x=x0;x<=x1;x++)
                {
                    var key=((int)x,(int)y);
                    if(!grid.Cells.TryGetValue(key,out var bucket))grid.Cells[key]=bucket=[];
                    bucket.Add(i);
                }
            }
            moving=dynamicIds.ToArray();invalid=invalidIds.ToArray();
            terrain=source[..prefix].ToArray();
        }
        tail=source[terrain.Length..].ToArray();
        if(moving.Length>8)
        {
            motionGrid=new();
            foreach(int i in moving)
            {
                var e=Edge(i);var shift=e.Velocity*MotionHorizon;
                var low=Vector2.Min(Vector2.Min(e.A,e.B),Vector2.Min(e.A+shift,e.B+shift));
                var high=Vector2.Max(Vector2.Max(e.A,e.B),Vector2.Max(e.A+shift,e.B+shift));
                if(!Cells(low,high,out int x0,out int y0,out int x1,out int y1) ||
                    (double)((long)x1-x0+1)*((long)y1-y0+1)>MaximumEdgeCells){motionGrid.Wide.Add(i);continue;}
                for(long y=y0;y<=y1;y++)for(long x=x0;x<=x1;x++)
                {
                    var key=((int)x,(int)y);
                    if(!motionGrid.Cells.TryGetValue(key,out var bucket))motionGrid.Cells[key]=bucket=[];
                    bucket.Add(i);
                }
            }
        }
    }
    private static bool Cells(Vector2 lo,Vector2 hi,out int x0,out int y0,out int x1,out int y1)
    {
        static bool Cell(float p,out int value)
        {double n=Math.Floor(p/CellSize);value=0;if(!double.IsFinite(n)||n<int.MinValue||n>int.MaxValue)return false;value=(int)n;return true;}
        x0=y0=x1=y1=0;
        return Cell(lo.X,out x0)&&Cell(lo.Y,out y0)&&Cell(hi.X,out x1)&&Cell(hi.Y,out y1);
    }
    internal ReadOnlySpan<ObstacleEdge> Query(ReadOnlySpan<Vector2> hull,Vector2 from,Vector2 to,
        float time=0,float duration=0,float clearance=0)
    {
        Vector2 low=new(float.PositiveInfinity),high=new(float.NegativeInfinity);
        foreach(var p in hull){low=Vector2.Min(low,p);high=Vector2.Max(high,p);}
        low+=Vector2.Min(from,to)-new Vector2(clearance);high+=Vector2.Max(from,to)+new Vector2(clearance);
        if(hull.Length<3||!GeometrySweep.Finite(low)||!GeometrySweep.Finite(high)||!float.IsFinite(time)||
            !float.IsFinite(duration)||duration<0||!float.IsFinite(clearance)||clearance<0)
        {count=Count;return all??=tail.Length==0?terrain:terrain.Length==0?tail:[..terrain,..tail];}
        if(++stamp==int.MaxValue){Array.Clear(marks);stamp=1;}count=0;
        bool Near(int i)
        {
            var e=Edge(i);
            if(e.Velocity==Vector2.Zero)
            {
                var min=Vector2.Min(e.A,e.B);var max=Vector2.Max(e.A,e.B);
                return !(max.X<low.X||min.X>high.X||max.Y<low.Y||min.Y>high.Y);
            }
            var a=e.A+e.Velocity*time;var b=e.B+e.Velocity*time;var shift=e.Velocity*duration;
            var lo=Vector2.Min(Vector2.Min(a,b),Vector2.Min(a+shift,b+shift));
            var hi=Vector2.Max(Vector2.Max(a,b),Vector2.Max(a+shift,b+shift));
            return !GeometrySweep.Finite(lo)||!GeometrySweep.Finite(hi)||!(hi.X<low.X||lo.X>high.X||hi.Y<low.Y||lo.Y>high.Y);
        }
        void Add(int i){if(marks[i]==stamp)return;marks[i]=stamp;if(Near(i))ids[count++]=i;}
        bool boundedQuery=Cells(low,high,out int x0,out int y0,out int x1,out int y1)&&
            (double)((long)x1-x0+1)*((long)y1-y0+1)<=MaximumQueryCells;
        if(boundedQuery)
        {
            for(long y=y0;y<=y1;y++)for(long x=x0;x<=x1;x++)
                if(grid.Cells.TryGetValue(((int)x,(int)y),out var bucket))foreach(int i in bucket)Add(i);
            foreach(int i in grid.Wide)Add(i);
        }
        else for(int i=0;i<Count;i++)if(i<terrain.Length||Kind(Edge(i))==0)Add(i);
        if(motionGrid!=null&&boundedQuery&&time>=0&&time+duration<=MotionHorizon)
        {
            for(long y=y0;y<=y1;y++)for(long x=x0;x<=x1;x++)
                if(motionGrid.Cells.TryGetValue(((int)x,(int)y),out var bucket))foreach(int i in bucket)Add(i);
            foreach(int i in motionGrid.Wide)Add(i);
        }
        else foreach(int i in moving)Add(i);
        foreach(int i in invalid){marks[i]=stamp;ids[count++]=i;}
        Array.Sort(ids,0,count); // Preserve native order among actual candidates.
        if(selected.Length<count)
            selected=new ObstacleEdge[Math.Min(Count,Math.Max(count,Math.Max(8,selected.Length*2)))];
        for(int i=0;i<count;i++)selected[i]=Edge(ids[i]);
        return selected.AsSpan(0,count);
    }
}
