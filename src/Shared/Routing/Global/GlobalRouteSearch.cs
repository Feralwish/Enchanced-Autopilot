using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

/// <summary>
/// Incremental configuration-space navigation over static world geometry, independent of
/// native waypoints. Coordinates and velocities are simulation units. Inputs must remain
/// unchanged until completion. Live obstacles and braking remain the motion controller's job.
/// </summary>
public sealed class GlobalRouteSearch
{
    // The full-size hull uses its original margin. A diver carries a
    // different shape and the same margin as the local swimming checks.
    internal float Clearance { get; init; } = .75f;
    private const int MaximumVisited = 180000, MaximumGoals = 128, MaximumMemberships = 2000000;
    private readonly Vector2 start, minimum, maximum;
    private readonly Vector2[] goals, hull;
    private readonly IReadOnlyList<ObstacleEdge> inputEdges;
    private readonly IReadOnlyList<Vector2[]> solids;
    private IReadOnlySet<Vector2[]>? omittedSolids;
    private bool destinationsChecked;
    private readonly IReadOnlyList<float>? goalCosts;
    internal RouteMetric Travel { get; init; }
    internal Vector2 InitialVelocity { get; init; }
    private readonly GridTravel grid=new();
    private float lattice;
    internal int AlternateArrivals {get;private set;}
    private float Junction(Vector2 incoming,Vector2 outgoing,bool first) =>
        first ? Travel.Entry(InitialVelocity,outgoing) : Travel.Turn(incoming,outgoing);
    private readonly float preferredClearance;
    private readonly HashSet<(int,int)> checkedCells = new();
    private readonly Func<Vector2, Vector2, float>? routePenalty;
    private readonly Dictionary<Vector2, float> roomPenalties = new();
    // Generic costs retain the original cap. Native drag estimates can opt
    // into a higher finite bound when they predict a much slower transit.
    internal float MaximumRoutePenalty { get; init; } = 2;
    private float segmentCost, pointPenalty;
    private readonly List<ObstacleEdge> edges = new();
    private readonly Dictionary<(int, int), List<int>> edgeCells = new(), solidCells = new();
    private readonly HashSet<int> edgeSeen = new();
    private readonly List<Vector2> validGoals = new();
    private readonly Dictionary<Vector2,float> goalPenalties = new();
    private readonly IEnumerator<int> work;
    private Vector2 hullMin, hullMax, allowedMin, allowedMax;
    private float cellSize;
    private bool clear, resourceLimit, blockedByInterior, visitedLimit;
    private Vector2[]? verifiedCandidate;
    // A chain of short links cannot erase the momentum at departure.
    // Preserve the unobstructed cost floor even across grid subdivisions.
    private float DepartureFloor(Vector2 destination)
    {
        var delta=destination-start;
        return Travel.Seconds(delta)+Travel.Entry(InitialVelocity,delta);
    }
    // A translated hull vertex cannot cross a fixed edge. If its straight
    // path intersects the segment, every feasible course has to go around
    // one of its ends. The cheaper endpoint gives a lower bound, not a waypoint.
    private readonly record struct Barrier(Vector2 A,Vector2 B,float ViaA,float ViaB)
    {
        private static float Side(Vector2 a,Vector2 b,Vector2 p)=>
            (b.X-a.X)*(p.Y-a.Y)-(b.Y-a.Y)*(p.X-a.X);
        internal bool Separates(Vector2 a,Vector2 b)=>
            Side(A,B,a)*Side(A,B,b)<0 && Side(a,b,A)*Side(a,b,B)<0;
    }
    private Barrier[] barriers=Array.Empty<Barrier>();
    private int blockingEdge=-1;
    private float Bound(int index,Vector2 from,Vector2 goal,float estimate)
    {
        if(barriers.Length==0)return estimate;
        var wall=barriers[index];
        if(wall.A==wall.B || !wall.Separates(from,goal))return estimate;
        if(lattice==0)return Math.Max(estimate,Math.Min(Cost(from,wall.A)+wall.ViaA,Cost(from,wall.B)+wall.ViaB));
        // Grid travel is a convex, direction-dependent norm. The terminal
        // allowance accounts for the single off-grid finish, even if it
        // crosses the extension of this wall.
        float viaA=grid.Octile(wall.A-from,lattice)+grid.Octile(goal-wall.A,lattice);
        float viaB=grid.Octile(wall.B-from,lattice)+grid.Octile(goal-wall.B,lattice);
        return Math.Max(estimate,Math.Min(viaA,viaB)-grid.TerminalAllowance);
    }
    private int memberships, workUnits;
    public bool Finished { get; private set; }
    public bool Success { get; private set; }
    // Distinguishes a bounded/incomplete search from a proved absence of a path.
    public bool BudgetLimited { get; private set; }
    public Vector2[] Route { get; private set; } = Array.Empty<Vector2>();
    public int Progress { get; private set; }
    internal int GridAttempts { get; private set; }
    internal int CorridorLinks { get; private set; }
    internal float CorridorSaving { get; private set; }
    public string Stage { get; private set; } = "RouteSearch";
    public int EdgeChecks { get; private set; }

    // Keep the original public constructor signature for already compiled consumers.
    public GlobalRouteSearch(Vector2 start, Vector2[] goals, Vector2[] hull,
        IReadOnlyList<ObstacleEdge> edges, IReadOnlyList<Vector2[]> solids,
        Vector2 min, Vector2 max, float horizontalSpeed, float verticalSpeed, IReadOnlyList<float>? goalCosts = null)
        : this(start, goals, hull, edges, solids, min, max, horizontalSpeed, verticalSpeed, goalCosts, 0, null)
    {
    }

    /// <param name="preferredClearance">Soft hull-to-wall margin in sim units (0 disables; maximum 32).</param>
    /// <param name="routePenalty">Immutable, bounded-work segment exposure, as a dimensionless
    /// travel-time surcharge. Default limit is 2. Non-finite values use the configured limit.</param>
    public GlobalRouteSearch(Vector2 start, Vector2[] goals, Vector2[] hull,
        IReadOnlyList<ObstacleEdge> edges, IReadOnlyList<Vector2[]> solids,
        Vector2 min, Vector2 max, float horizontalSpeed, float verticalSpeed, IReadOnlyList<float>? goalCosts,
        float preferredClearance, Func<Vector2, Vector2, float>? routePenalty)
    {
        this.start = start; this.goals = goals; this.hull = hull;
        inputEdges = edges; this.solids = solids; minimum = min; maximum = max;
        Travel = new(horizontalSpeed,horizontalSpeed,verticalSpeed,verticalSpeed);
        this.goalCosts = goalCosts; this.preferredClearance = preferredClearance; this.routePenalty = routePenalty;
        // Construction does not walk world geometry or perform any collision work.
        // A live search is a single cursor. A diagnostic reader must never
        // be able to enumerate it again against the same spatial index.
        work = Run();
    }

    // A second, hypothetical survey can provide a heading towards an obstruction.
    // Reuse only destinations whose full hull already fitted in the original scene.
    // No collision index, world geometry or original search result is mutated.
    internal GlobalRouteSearch? TryPlanAfterRemoval(IReadOnlySet<Vector2[]> removable)
    {
        if (!Finished || Success || BudgetLimited || !destinationsChecked ||
            omittedSolids != null || removable.Count == 0) return null;
        return new(start, validGoals.ToArray(), hull, inputEdges, solids, minimum, maximum,
            Travel.Forward, Travel.Rise, validGoals.Select(g => goalPenalties[g]).ToArray(),
            preferredClearance, routePenalty)
        {
            Travel = Travel, InitialVelocity = InitialVelocity, Clearance = Clearance,
            MaximumRoutePenalty = MaximumRoutePenalty, omittedSolids = removable
        };
    }

    public void Step(double milliseconds = 2)
    {
        if (Finished || !double.IsFinite(milliseconds) || milliseconds <= 0) return;
        long until = Stopwatch.GetTimestamp() + (long)(Math.Min(milliseconds, 50) * Stopwatch.Frequency / 1000);
        do
        {
            bool hardLimit=++workUnits>30000000 || resourceLimit;
            bool advanced=!hardLimit && work.MoveNext();
            if (hardLimit || !advanced || resourceLimit)
            {
                Finished = true; Progress = 100;
                BudgetLimited=hardLimit || resourceLimit || visitedLimit;
                // Every segment of this candidate was already checked against the
                // captured hull and solids. The live controller still checks its
                // actual command against current geometry and moving obstacles.
                if (!Success && BudgetLimited && verifiedCandidate is { Length: > 0 })
                { Route=verifiedCandidate; Success=true; Stage="RouteReady"; }
                if (!Success) { Stage = "RouteFailed"; Route = Array.Empty<Vector2>(); }
                work.Dispose();
                return;
            }
        } while (Stopwatch.GetTimestamp() < until);
    }

    private bool InsideBounds(Vector2 p) => GeometrySweep.Finite(p) && p.X >= allowedMin.X &&
        p.Y >= allowedMin.Y && p.X <= allowedMax.X && p.Y <= allowedMax.Y;
    private (int, int) Cell(Vector2 p) => ((int)MathF.Floor((p.X - minimum.X) / cellSize),
        (int)MathF.Floor((p.Y - minimum.Y) / cellSize));
    private void Add(Dictionary<(int, int), List<int>> index, (int, int) cell, int value)
    {
        if (++memberships > MaximumMemberships) { resourceLimit = true; return; }
        if (!index.TryGetValue(cell, out var list)) index[cell] = list = new List<int>();
        list.Add(value);
    }
    private IEnumerable<int> IndexEdge(ObstacleEdge edge)
    {
        if (edges.Count >= 250000) { resourceLimit = true; yield break; }
        var clippedMin = Vector2.Max(minimum, Vector2.Min(edge.A, edge.B));
        var clippedMax = Vector2.Min(maximum, Vector2.Max(edge.A, edge.B));
        if (clippedMin.X > clippedMax.X || clippedMin.Y > clippedMax.Y) yield break;
        int id = edges.Count; edges.Add(edge);
        var low = Cell(clippedMin); var high = Cell(clippedMax);
        for (int y = low.Item2; y <= high.Item2; y++)
            for (int x = low.Item1; x <= high.Item1; x++)
            { Add(edgeCells, (x, y), id); yield return 0; if (resourceLimit) yield break; }
    }

    private IEnumerator<int> Run()
    {
        if (hull == null || hull.Length < 3 || hull.Length > 128 || goals == null || goals.Length == 0 ||
            goals.Length > MaximumGoals || goalCosts != null && goalCosts.Count != goals.Length ||
            inputEdges == null || solids == null || inputEdges.Count > 250000 || solids.Count > 50000 ||
            !GeometrySweep.Finite(start) || !GeometrySweep.Finite(InitialVelocity) || !GeometrySweep.Finite(minimum) || !GeometrySweep.Finite(maximum) ||
            minimum.X >= maximum.X || minimum.Y >= maximum.Y || !Travel.Valid ||
            !float.IsFinite(Clearance) || Clearance<0 ||
            !float.IsFinite(preferredClearance) || preferredClearance < 0 || preferredClearance > 32) yield break;
        hullMin = new Vector2(float.PositiveInfinity); hullMax = new Vector2(float.NegativeInfinity);
        foreach (var p in hull)
        {
            if (!GeometrySweep.Finite(p)) yield break;
            hullMin = Vector2.Min(hullMin, p); hullMax = Vector2.Max(hullMax, p);
        }
        allowedMin = minimum - hullMin + new Vector2(Clearance);
        allowedMax = maximum - hullMax - new Vector2(Clearance);
        if (!InsideBounds(start)) yield break;
        cellSize = Math.Max(8, Math.Max((maximum.X - minimum.X) / 96, (maximum.Y - minimum.Y) / 96));
        Stage = "RouteGeometry";
        for (int i = 0; i < inputEdges.Count; i++)
        {
            var edge = inputEdges[i];
            if (!GeometrySweep.Finite(edge.A) || !GeometrySweep.Finite(edge.B) ||
                !GeometrySweep.Finite(edge.Velocity)) yield break;
            // This search captures static geometry only. Moving bodies require live forecasts.
            if (edge.Velocity.LengthSquared() < .000001f)
                foreach (int tick in IndexEdge(new ObstacleEdge(edge.A, edge.B, Vector2.Zero))) yield return tick;
            Progress = Math.Max(Progress, (int)(12L * (i + 1) / Math.Max(1, inputEdges.Count)));
            yield return 0;
        }
        for (int i = 0; i < solids.Count; i++)
        {
            var polygon = solids[i];
            if (omittedSolids?.Contains(polygon) == true) { yield return 0; continue; }
            if (polygon == null || polygon.Length < 3 || polygon.Length > 8192) yield break;
            var low = new Vector2(float.PositiveInfinity); var high = new Vector2(float.NegativeInfinity);
            foreach (var p in polygon)
            {
                if (!GeometrySweep.Finite(p)) yield break;
                low = Vector2.Min(low, p); high = Vector2.Max(high, p); yield return 0;
            }
            low = Vector2.Max(minimum, low); high = Vector2.Min(maximum, high);
            if (low.X > high.X || low.Y > high.Y) continue;
            var first = Cell(low); var last = Cell(high);
            for (int y = first.Item2; y <= last.Item2; y++)
                for (int x = first.Item1; x <= last.Item1; x++)
                { Add(solidCells, (x, y), i); yield return 0; if (resourceLimit) yield break; }
            // Polygons are authoritative even when callers provide no separate edge list.
            for (int j = 0; j < polygon.Length; j++)
                foreach (int tick in IndexEdge(new ObstacleEdge(polygon[j], polygon[(j + 1) % polygon.Length], Vector2.Zero)))
                    yield return tick;
            Progress = Math.Max(Progress, 12 + (int)(8L * (i + 1) / Math.Max(1, solids.Count)));
        }
        Stage = "RouteValidate";
        foreach (int tick in Check(start, start)) yield return tick;
        // An adjacent hull/contact margin may already overlap the starting envelope.
        // First links can retreat strictly outward; a centre inside solid matter cannot.
        if (!clear && blockedByInterior) yield break;
        bool boundFromStart=clear;
        for(int i=0;i<goals.Length;i++)
        {
            var goal=goals[i]; float penalty=goalCosts?[i]??0;
            if(!float.IsFinite(penalty) || penalty<0)yield break;
            if(goalPenalties.TryGetValue(goal,out float prior))
            {
                goalPenalties[goal]=Math.Min(prior,penalty);
                continue;
            }
            foreach (int tick in Check(goal, goal)) yield return tick;
            if (clear)
            {
                validGoals.Add(goal);
                goalPenalties[goal]=penalty;
            }
        }
        if (validGoals.Count == 0) yield break;
        destinationsChecked = true;
        Vector2[]? best = null; float bestCost = float.PositiveInfinity;
        for(int i=0;i<validGoals.Count;i++)
        {
            var goal=validGoals[i];
            foreach (int tick in Check(start, goal)) yield return tick;
            if(!clear)
            {
                if(boundFromStart && blockingEdge>=0)
                {
                    var edge=edges[blockingEdge];
                    float lower=Cost(start,goal);
                    foreach(var vertex in hull)
                    {
                        Vector2 a=edge.A-vertex,b=edge.B-vertex;
                        var wall=new Barrier(a,b,Cost(a,goal),Cost(b,goal));
                        if(!wall.Separates(start,goal))continue;
                        float estimate=Math.Min(Cost(start,a)+wall.ViaA,Cost(start,b)+wall.ViaB);
                        if(estimate<=lower)continue;
                        if(barriers.Length==0)barriers=new Barrier[validGoals.Count];
                        barriers[i]=wall;lower=estimate;
                    }
                }
                continue;
            }
            foreach (int tick in MeasureCost(start, goal)) yield return tick;
            float cost = segmentCost + Travel.Entry(InitialVelocity,goal-start) + goalPenalties[goal];
            if (cost < bestCost) { best = new[] { start, goal }; bestCost = cost; verifiedCandidate=best; }
        }
        Progress = Math.Max(Progress, 25);
        // Only a straight line without extra cost attains the base-time lower bound.
        float gridStep=0;
        float lowerBound=DepartureBound();
        bool challengingDetour=false;
        if (best == null || bestCost > lowerBound + .0001f)
        {
            float initialSpacing = Math.Clamp(Math.Min(hullMax.X - hullMin.X, hullMax.Y - hullMin.Y) * .5f, 2, 12);
            float previousSpacing=float.PositiveInfinity;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Stage = "RouteSearch";
                float spacing = Math.Max(initialSpacing / (1 << attempt),
                    MathF.Sqrt((allowedMax.X - allowedMin.X) * (allowedMax.Y - allowedMin.Y) / 350000f));
                if (!float.IsFinite(spacing) || spacing <= 0) yield break;
                // The area floor only increases the requested spacing. Once clamped,
                // all remaining refinements would visit the same cells on this snapshot.
                if(spacing==previousSpacing)break;
                previousSpacing=spacing;
                if(best==null || gridStep==0)gridStep=spacing;
                GridAttempts++;
                int width = (int)MathF.Floor((allowedMax.X - allowedMin.X) / spacing) + 1;
                int height = (int)MathF.Floor((allowedMax.Y - allowedMin.Y) / spacing) + 1;
                if (width < 1 || height < 1 || (long)width * height > 1000000) yield break;
                lattice=spacing;grid.Set(Travel,spacing);
                int stride=grid.Directional ? GridTravel.Directions : 1;
                var nodes = new Dictionary<int, Node>();
                const int pageSize=512;
                var pages=new CellInfo[(width*height+pageSize-1)/pageSize][];
                int touched=0;
                CellInfo[] Page(int id)=>pages[id/pageSize]??=new CellInfo[pageSize];
                void Remember(int id,int direction,float cost,float estimate)
                {
                    if(!grid.Directional)return;
                    ref var info=ref Page(id)[id%pageSize];
                    if(info.Heading==0)touched++;
                    else if(cost>=info.Cost)return;
                    info.Cost=cost; info.Estimate=estimate; info.Heading=(byte)(direction+1);
                }
                var open = new PriorityQueue<(int Id, float Cost), (float Cost, long Serial)>();
                long serial = 0;
                Vector2 Point(int id) => allowedMin + new Vector2(id % width, id / width) * spacing;
                void Offer(int id,int direction,float cost,int parent,float estimate)
                {
                    int key=id*stride+direction;
                    Remember(id,direction,cost,estimate);
                    nodes[key]=new Node(cost,parent);
                    open.Enqueue((key,cost),(cost+estimate,serial++));
                }
                int sx = (int)MathF.Floor((start.X - allowedMin.X) / spacing);
                int sy = (int)MathF.Floor((start.Y - allowedMin.Y) / spacing);
                for (int y = sy - 1; y <= sy + 2; y++)
                    for (int x = sx - 1; x <= sx + 2; x++)
                    {
                        if (x < 0 || y < 0 || x >= width || y >= height) continue;
                        int id = y * width + x; var p = Point(id);
                        foreach (int tick in Check(start, p)) yield return tick;
                        if (clear)
                        {
                            foreach (int tick in MeasureCost(start, p)) yield return tick;
                            if (grid.Directional && Vector2.DistanceSquared(p,start)<1e-8f)continue;
                            Offer(id, grid.Directional?GridTravel.Entry:0, segmentCost+Travel.Entry(InitialVelocity,p-start), -1,Heuristic(p));
                        }
                    }
                int expanded = 0;
                while (open.TryDequeue(out var entry, out var priority))
                {
                    if (priority.Cost >= bestCost - .00001f) break;
                    var node = nodes[entry.Id];
                    if (node.Closed || entry.Cost > node.Cost + .00001f) { yield return 0; continue; }
                    node.Closed = true; nodes[entry.Id] = node; expanded++;
                    int cell=entry.Id/stride;
                    int direction=entry.Id%stride;
                    Vector2 p = Point(cell);
                    Vector2 incoming = p - (node.Parent < 0 ? start : Point(node.Parent/stride));
                    var page=grid.Directional?Page(cell):null;
                    if(page!=null && node.Cost>page[cell%pageSize].Cost)
                    {
                        var cheapest=page[cell%pageSize];
                        if(grid.Dominated(cheapest.Heading-1,direction,node.Cost-cheapest.Cost) && !NearGoal(p,spacing))continue;
                        AlternateArrivals++;
                    }
                    foreach (var goal in validGoals)
                    {
                        if (Vector2.DistanceSquared(p, goal) > spacing * spacing * 5) continue;
                        float total = node.Cost + Cost(p, goal)+goalPenalties[goal];
                        if (total >= bestCost) continue;
                        foreach (int tick in Check(p, goal)) yield return tick;
                        if (!clear) continue;
                        foreach (int tick in MeasureCost(p, goal)) yield return tick;
                        total = Math.Max(DepartureFloor(goal),node.Cost+segmentCost+Travel.Turn(incoming,goal-p))+goalPenalties[goal];
                        if (total >= bestCost) continue;
                        var reverse = new List<Vector2> { goal, p };
                        for (int at = node.Parent; at >= 0; at = nodes[at].Parent)
                        { reverse.Add(Point(at/stride)); yield return 0; }
                        reverse.Add(start); reverse.Reverse(); best = reverse.ToArray(); bestCost = total; verifiedCandidate=best;gridStep=spacing;
                    }
                    int px = cell % width, py = cell / width;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int x = px + dx, y = py + dy;
                            if (dx == 0 && dy == 0 || x < 0 || x >= width || y < 0 || y >= height) continue;
                            int id = y * width + x; Vector2 target = Point(id);
                            int d=GridTravel.Heading(dx,dy),next=grid.Directional?d:0;
                            float cost=node.Cost+grid.Time[d];
                            int key=id*stride+next;
                            float estimate=-1;
                            if(page!=null)
                            {
                                if((page[cell%pageSize].Blocked & (1<<d))!=0)continue;
                                cost+=direction==GridTravel.Entry ? Travel.Turn(incoming,target-p) :
                                    grid.Bend[direction*GridTravel.Directions+d];
                                var previous=Page(id)[id%pageSize];
                                if(previous.Heading!=0)estimate=previous.Estimate;
                                if(previous.Heading!=0 && grid.Dominated(previous.Heading-1,d,cost-previous.Cost) &&
                                    !NearGoal(target,spacing))continue;
                            }
                            bool known=nodes.TryGetValue(key,out var old);
                            if(known && (old.Closed || cost>=old.Cost-.00001f))continue;
                            if(estimate<0)estimate=Heuristic(target);
                            if (best != null && cost + estimate >= bestCost) continue;
                            // Grid endpoints already lie within the allowed world bounds.
                            // No surface in the entire swept box means zero collision work.
                            bool empty = EmptyStrip(p,target,Math.Max(Clearance,preferredClearance));
                            int bit=1<<d;
                            if (!empty && (page==null || (page[cell%pageSize].Free & bit)==0))
                            {
                                foreach (int tick in Check(p, target)) yield return tick;
                                if (!clear)
                                {
                                    if(page!=null)page[cell%pageSize].Blocked|=(ushort)(1<<d);
                                    continue;
                                }
                                if(page!=null)page[cell%pageSize].Free|=(ushort)bit;
                            }
                            if (preferredClearance > 0 && (!empty || NearBorder(p) || NearBorder(target)))
                            {
                                foreach (int tick in MeasureCost(p, target)) yield return tick;
                                cost += segmentCost - Cost(p,target);
                            }
                            else if (routePenalty != null)
                            {
                                cost += Cost(p,target) * RouteMetric.Environment(routePenalty(p,target),MaximumRoutePenalty);
                                yield return 0;
                            }
                            if(InitialVelocity.LengthSquared()>.0001f)cost=Math.Max(cost,DepartureFloor(target));
                            if (!known || cost<old.Cost-.00001f)Offer(id,next,cost,entry.Id,estimate);
                        }
                    Progress = Math.Max(Progress, Math.Min(84, 25 + attempt * 18 + expanded / 250));
                    yield return 0;
                    if (nodes.Count >= MaximumVisited * (grid.Directional?3:1) || touched>=MaximumVisited) { visitedLimit=true; break; }
                }
                // A valid but very long detour can hide an off-grid throat.
                // Recheck significant detours on a finer lattice with the old
                // route as a strict cost bound and an interruptible fallback.
                if (best!=null)
                {
                    float twoLinks=2*Travel.Seconds(new Vector2(spacing));
                    // Separate grid discretisation overhead from a true bypass.
                    float gridBound=Math.Max(lowerBound,Heuristic(start));
                    if(visitedLimit || challengingDetour || bestCost-gridBound<=Math.Max(twoLinks,gridBound*.15f))break;
                    challengingDetour=true;
                }
            }
        }
        if (best == null) yield break;
        Stage = "RouteSmooth"; Progress = Math.Max(Progress, 85);
        // A shortcut must preserve the objective that selected the roomy corridor.
        var cumulative = new float[best.Length];
        for (int i = 1; i < best.Length; i++)
        {
            foreach (int tick in MeasureCost(best[i - 1], best[i])) yield return tick;
            cumulative[i] = cumulative[i - 1] + segmentCost;
            cumulative[i] += Junction(i==1?default:best[i-1]-best[i-2],best[i]-best[i-1],i==1);
        }
        var smooth = new List<Vector2> { best[0] };
        int cursor = 0;
        while (cursor < best.Length - 1)
        {
            int next = cursor + 1;
            // Farthest safe successor whose integrated cost does not undo the detour.
            for (int i = best.Length - 1; i > cursor + 1; i--)
            {
                foreach (int tick in Check(best[cursor], best[i])) yield return tick;
                if (!clear) continue;
                foreach (int tick in MeasureCost(best[cursor], best[i])) yield return tick;
                // Account for both junctions changed by this shortcut. The
                // previous accepted leg can differ from the original grid leg.
                Vector2 incoming = smooth.Count < 2 ? default : smooth[^1] - smooth[^2];
                Vector2 straight = best[i]-best[cursor];
                Vector2 first = best[cursor+1]-best[cursor];
                Vector2 outgoing = i+1 == best.Length ? default : best[i+1]-best[i];
                float retained = cumulative[i]-cumulative[cursor] + Travel.Turn(best[i]-best[i-1],outgoing)
                    + Junction(incoming,first,cursor==0);
                retained -= Junction(cursor==0?default:best[cursor]-best[cursor-1],first,cursor==0);
                float shortcut = segmentCost + Junction(incoming,straight,cursor==0) + Travel.Turn(straight,outgoing);
                if (shortcut <= retained + .0001f) { next = i; break; }
            }
            smooth.Add(best[next]); cursor = next; yield return 0;
        }
        // Preserve the verified centre line even if refinement runs out of budget.
        verifiedCandidate = smooth.ToArray();
        if (smooth.Count > 2 && Travel.Directional)
        {
            Progress = Math.Max(Progress, 90);
            foreach (int tick in RefineCorridor(smooth, gridStep)) yield return tick;
        }
        Stage = "RouteValidate"; Progress = Math.Max(Progress, 95);
        for (int i = 1; i < smooth.Count; i++)
        {
            foreach (int tick in Check(smooth[i - 1], smooth[i])) yield return tick;
            if (!clear) yield break;
        }
        Route = CorridorSaving > 0 ? smooth.ToArray() : verifiedCandidate; Success = true; Stage = "RouteReady";
    }

    // Refine just the bends, not every square of the map. A gate is a cross
    // section of the coarse passage. Each successive layer is connected only
    // by continuous, verified sweeps of this vessel. Keeping the original path
    // separately makes this optional refinement monotone even with turn costs.
    private IEnumerable<int> RefineCorridor(List<Vector2> spine, float gridStep)
    {
        const int width = 5;
        // A state is a pair of successive samples. Retain the cost for every
        // incoming direction until its outgoing turn has been priced. Each
        // geometric link is still swept only once, regardless of arrivals.
        const int stride=width*width;
        var gates=new Vector2[spine.Count*width];
        var parents=new byte[spine.Count*stride];
        var prior=new float[stride];var next=new float[stride];
        Array.Fill(prior,float.PositiveInfinity);prior[0]=0;
        gates[0]=spine[0];
        float baseline = 0;
        for (int i = 1; i < spine.Count; i++)
        {
            bool last = i == spine.Count-1;
            var incoming = spine[i] - spine[i-1];
            var tangent = last ? incoming : spine[i+1] - spine[i-1];
            float extent = last ? 0 : Math.Min(gridStep,
                .4f * Math.Min(incoming.Length(), Vector2.Distance(spine[i],spine[i+1])));
            var step = extent > .01f && tangent.LengthSquared() > .0001f
                ? new Vector2(-tangent.Y,tangent.X) * (.5f * extent / tangent.Length()) : Vector2.Zero;
            int first = i * width;
            Array.Fill(next,float.PositiveInfinity);
            for (int j=0;j<(step==Vector2.Zero?1:width);j++)
            {
                int shift=j%2==0?j/2:-(j+1)/2;
                var point=gates[first+j]=spine[i]+step*shift;
                for(int k=0;k<width;k++)
                {
                    var previous=gates[first-width+k];
                    float best=float.PositiveInfinity;
                    int parent=0;
                    for(int h=0;h<width;h++)
                    {
                        float cost=prior[h*width+k];
                        if(!float.IsFinite(cost))continue;
                        var before=i==1?default:previous-gates[first-2*width+h];
                        cost+=Junction(before,point-previous,i==1);
                        if(cost<best){best=cost;parent=h;}
                    }
                    if(!float.IsFinite(best))continue;
                    bool centre=j==0 && k==0;
                    if(!centre)
                    {
                        foreach(int tick in Check(previous,point))yield return tick;
                        if(!clear)continue;
                    }
                    CorridorLinks++;
                    foreach(int tick in MeasureCost(previous,point))yield return tick;
                    if(centre)
                        baseline+=segmentCost+Junction(i==1?default:spine[i-1]-spine[i-2],incoming,i==1);
                    next[k*width+j]=best+segmentCost;
                    parents[i*stride+k*width+j]=(byte)parent;
                }
            }
            (prior,next)=(next,prior);
        }
        int at=0;
        for(int i=width;i<stride;i+=width)if(prior[i]<prior[at])at=i;
        if(!(prior[at]+.001f<baseline))yield break;
        CorridorSaving=baseline-prior[at];
        for(int i=spine.Count-1;i>0;i--)
        {
            spine[i]=gates[i*width+at%width];
            at=parents[i*stride+at]*width+at/width;
            yield return 0;
        }
    }

    private bool NearBorder(Vector2 point) =>
        point.X+hullMin.X-minimum.X < preferredClearance || maximum.X-point.X-hullMax.X < preferredClearance ||
        point.Y+hullMin.Y-minimum.Y < preferredClearance || maximum.Y-point.Y-hullMax.Y < preferredClearance;

    // Exact fast path for empty indexed space. The endpoint solid test is
    // required even when a large polygon has no edge in the local cells.
    private bool EmptyStrip(Vector2 a,Vector2 b,float margin)
    {
        if (!InsideBounds(b) || solidCells.ContainsKey(Cell(a)) || solidCells.ContainsKey(Cell(b))) return false;
        var low = Cell(Vector2.Min(a,b)+hullMin-new Vector2(margin));
        var high = Cell(Vector2.Max(a,b)+hullMax+new Vector2(margin));
        if (high.Item1-low.Item1 > 3 || high.Item2-low.Item2 > 3) return false;
        for(int y=low.Item2;y<=high.Item2;y++)
            for(int x=low.Item1;x<=high.Item1;x++)
                if(edgeCells.ContainsKey((x,y))) return false;
        return true;
    }

    // Visit a thin swept strip rather than the entire diagonal's bounding rectangle.
    // Every candidate edge is still checked with the original continuous SAT proof.
    private IEnumerable<(int, int)> CorridorCells(Vector2 a, Vector2 b)
    {
        int count = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(a, b) / cellSize));
        var seen = checkedCells; seen.Clear();
        for (int step = 0; step < count; step++)
        {
            var from = Vector2.Lerp(a, b, (float)step / count);
            var to = Vector2.Lerp(a, b, (float)(step + 1) / count);
            var low = Cell(Vector2.Min(from, to) + hullMin - new Vector2(Clearance));
            var high = Cell(Vector2.Max(from, to) + hullMax + new Vector2(Clearance));
            for (int y = low.Item2; y <= high.Item2; y++)
                for (int x = low.Item1; x <= high.Item1; x++)
                    if (seen.Add((x, y))) yield return (x, y);
        }
    }

    // The preference is a bounded travel-time surcharge, never an exclusion. The
    // base-time heuristic therefore remains a lower bound even through narrow gaps.
    // Sampling is only for soft cost; hard collision checks remain continuous.
    private IEnumerable<int> MeasureCost(Vector2 a, Vector2 b)
    {
        float baseTime = Cost(a, b);
        float room = 0;
        if (preferredClearance > 0 && baseTime > 0)
        {
            int count = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(a, b) / 4));
            for (int i = 0; i <= count; i++)
            {
                var p = Vector2.Lerp(a, b, (float)i / count);
                foreach (int tick in MeasureRoom(p)) yield return tick;
                room += pointPenalty * (i == 0 || i == count ? .5f : 1);
                yield return 0;
            }
            room /= count;
        }
        float environment = routePenalty?.Invoke(a, b) ?? 0;
        segmentCost = RouteMetric.Weighted(baseTime, room, RouteMetric.Environment(environment, MaximumRoutePenalty));
        yield return 0;
    }

    private IEnumerable<int> MeasureRoom(Vector2 p)
    {
        if (roomPenalties.TryGetValue(p, out pointPenalty)) yield break;
        float gap = Math.Min(Math.Min(p.X + hullMin.X - minimum.X, maximum.X - p.X - hullMax.X),
            Math.Min(p.Y + hullMin.Y - minimum.Y, maximum.Y - p.Y - hullMax.Y));
        gap = Math.Min(gap, preferredClearance);
        var low = Cell(p + hullMin - new Vector2(preferredClearance));
        var high = Cell(p + hullMax + new Vector2(preferredClearance));
        var seen = edgeSeen; seen.Clear();
        for (int y = low.Item2; y <= high.Item2; y++)
            for (int x = low.Item1; x <= high.Item1; x++)
            {
                if (edgeCells.TryGetValue((x, y), out var ids))
                    foreach (int id in ids)
                    {
                        if (seen.Add(id))
                        {
                            var edge = edges[id];
                            // Most edges sharing a large map bucket lie outside
                            // the hull plus the smallest margin seen so far.
                            var lo = p + hullMin - new Vector2(gap);
                            var hi = p + hullMax + new Vector2(gap);
                            if (Math.Max(edge.A.X,edge.B.X) < lo.X || Math.Min(edge.A.X,edge.B.X) > hi.X ||
                                Math.Max(edge.A.Y,edge.B.Y) < lo.Y || Math.Min(edge.A.Y,edge.B.Y) > hi.Y)
                            { yield return 0; continue; }
                            for (int i = 0; i < hull.Length; i++)
                            {
                                Vector2 u = p + hull[i], v = p + hull[(i + 1) % hull.Length];
                                float distance = Math.Min(Math.Min(PointDistanceSquared(u, edge.A, edge.B),
                                    PointDistanceSquared(v, edge.A, edge.B)),
                                    Math.Min(PointDistanceSquared(edge.A, u, v), PointDistanceSquared(edge.B, u, v)));
                                gap = Math.Min(gap, MathF.Sqrt(distance));
                                yield return 0;
                            }
                        }
                        yield return 0;
                    }
                yield return 0;
            }
        pointPenalty = RouteMetric.Room(gap, preferredClearance);
        // Caching is an optimization, not a precondition for completion.
        if (roomPenalties.Count < MaximumVisited * 2) roomPenalties[p] = pointPenalty;
    }

    private static float PointDistanceSquared(Vector2 p, Vector2 a, Vector2 b)
    {
        var d = b - a;
        float along = d.LengthSquared() < 1e-12f ? 0 : Math.Clamp(Vector2.Dot(p - a, d) / d.LengthSquared(), 0, 1);
        return Vector2.DistanceSquared(p, a + d * along);
    }

    private float Cost(Vector2 a, Vector2 b)
    {
        return Travel.Seconds(b - a);
    }
    private bool NearGoal(Vector2 p,float spacing)
    {
        foreach(var goal in validGoals)
            if(Vector2.DistanceSquared(p,goal)<=spacing*spacing*5)return true;
        return false;
    }

    private float DepartureBound()
    {
        float lower=float.PositiveInfinity;
        for(int i=0;i<validGoals.Count;i++)
        {
            var goal=validGoals[i];
            lower=Math.Min(lower,Bound(i,start,goal,DepartureFloor(goal))+goalPenalties[goal]);
        }
        return lower;
    }

    private float Heuristic(Vector2 p)
    {
        float result = float.PositiveInfinity;
        for(int i=0;i<validGoals.Count;i++)
        {
            var goal=validGoals[i];
            float seconds=Cost(p,goal);
            if(lattice>0)seconds=grid.LowerBound(goal-p,lattice,seconds);
            result=Math.Min(result,Bound(i,p,goal,seconds)+goalPenalties[goal]);
        }
        return result;
    }
    // Alternative incoming directions share a cell's cheapest arrival and
    // blocked exits. Pages keep allocation proportional to the explored area.
    private struct CellInfo
    {
        internal float Cost,Estimate;
        internal ushort Blocked,Free;
        internal byte Heading;
    }

    private struct Node
    {
        internal readonly float Cost; internal readonly int Parent; internal bool Closed;
        internal Node(float cost, int parent) { Cost = cost; Parent = parent; Closed = false; }
    }

    // Iterator yields inside geometry loops: even a large obstacle bucket or polygon
    // cannot consume an entire search frame. A single SAT operation is the minimum unit.
    private IEnumerable<int> Check(Vector2 a, Vector2 b)
    {
        clear = false;blockedByInterior=false;blockingEdge=-1;
        if (!InsideBounds(a) || !InsideBounds(b)) yield break;
        for(int endpoint=0;endpoint<(a==b?1:2);endpoint++)
        {
            var point=endpoint==0?a:b;
            if (!solidCells.TryGetValue(Cell(point), out var ids)) continue;
            foreach (int id in ids)
            {
                // Each point must be tested independently against a solid.
                var polygon = solids[id]; bool inside = false;
                for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
                {
                    var p = polygon[i]; var q = polygon[j];
                    if ((p.Y > point.Y) != (q.Y > point.Y) &&
                        point.X < (q.X - p.X) * (point.Y - p.Y) / (q.Y - p.Y) + p.X) inside = !inside;
                    yield return 0;
                }
                if (inside) {blockedByInterior=true;yield break;}
            }
        }
        edgeSeen.Clear();
        foreach (var cell in CorridorCells(a, b))
        {
            if (edgeCells.TryGetValue(cell, out var ids))
                foreach (int id in ids)
                {
                    if (!edgeSeen.Add(id)) { yield return 0; continue; }
                    EdgeChecks++;
                    bool collision = a==start && b!=start ?
                        !GeometrySweep.SafeMotion(hull,a,b,edges[id],0,0,Clearance):
                        GeometrySweep.Intersects(hull, a, b, edges[id], 0, 0, Clearance);
                    yield return 0;
                    if (collision){blockingEdge=id;yield break;}
                }
            yield return 0;
        }
        clear = true;
    }
}
