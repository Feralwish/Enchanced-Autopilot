using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

/// <summary>Bounded local search, not an optimal free-space diver planner. All geometry is world SIM units.</summary>
internal static class MissionApproach
{
    private static Level? level;
    private static PathFinder? diverFinder;
    private static WayPoint[] subscribedPoints=Array.Empty<WayPoint>();
    private static readonly NVector[] DiverHull=StandingGeometry.DiverHull;
    private static NVector Num(XVector p)=>new(p.X,p.Y);
    private static XVector Xna(NVector p)=>new(p.X,p.Y);
    internal static void Reset()
    {
        // PathFinder has no Dispose. Remove exactly the delegates its constructor installed.
        if(diverFinder!=null)
            foreach(var point in subscribedPoints)point.OnLinksChanged-=diverFinder.WaypointLinksChanged;
        subscribedPoints=Array.Empty<WayPoint>();diverFinder=null;level=null;
    }

    // Compatibility probe: a single tick may prepare/pause, and must never report that as a failed attempt.
    internal static bool TryChoose(Steering terminal,Submarine vessel,MissionObjective objective,
        NVector[] hull,List<ObstacleEdge> edges,out NVector anchor,out NVector[] route,
        out SteeringPath? nativeRoute,out string detail)
    {
        var search=new Search();
        var result=search.Step(terminal,vessel,objective,hull,edges,Timing.TotalTime);
        anchor=search.Anchor;route=search.Route;nativeRoute=search.NativeRoute;detail=search.Detail;
        return result==ApproachSearchResult.Found;
    }

    internal sealed class Search
    {
        private readonly record struct HatchAccess(MissionAccessPoint Access,NVector Exit,NVector Normal,int DoorId);
        internal readonly MissionApproachCycle Cycle=new();
        internal string Status=>found?"ТОЧКА ОСТАНОВКИ ОПРЕДЕЛЕНА":Cycle.Status;
        internal bool HadFailure=>Cycle.HadFailure;
        internal float RequestedRadius=>initialized || ReviewingShore?Math.Max(surveyRadius,Cycle.Radius):0;
        internal bool Applied {get;set;}
        internal bool NeedsRefinement {get;private set;}
        internal double FoundAt {get;private set;}
        internal NVector Anchor {get;private set;}
        internal NVector[] Route {get;private set;}=Array.Empty<NVector>();
        internal SteeringPath? NativeRoute {get;private set;}
        internal string Detail {get;private set;}="Preparing native mission access and physical standing candidates";
        internal PhysicsSnapshot? Snapshot {get;set;}
        private bool initialized,found;
        private Door[] doors=Array.Empty<Door>();
        private Submarine[] connected=Array.Empty<Submarine>();
        private MissionAccessPoint[] accesses=Array.Empty<MissionAccessPoint>();
        internal MissionAccessPoint[] Accesses=>accesses;
        private readonly StandingOptions<HatchAccess> options=new();
        private readonly StandingOptions<HatchAccess> nearSide=new();
        private bool refineShore,localOnly;
        private readonly Queue<(StandingCandidate Stand,HatchAccess Hatch)> indirect=new();
        private (StandingCandidate Stand,HatchAccess Hatch)? hint,retry;
        private readonly MissionSurveyProgress progress=new();
        private readonly Dictionary<MissionAccessPoint,bool> water=new();
        private float surveyRadius,hullRadius;
        private int generationIndex,stage,validationIndex,forecastIndex,examined,validChoices;
        private HatchAccess option,bestOption;
        private StandingCandidate standing,bestStanding;
        private NVector candidate,previous;
        private NVector[] candidateNodes=Array.Empty<NVector>(),diverNodes=Array.Empty<NVector>(),bestNodes=Array.Empty<NVector>();
        private SteeringPath? candidatePath,bestPath;
        private float remainingLength,bestScore=float.PositiveInfinity;
        private PhysicsState forecast;
        private bool directAccess;
        private GlobalRouteSearch? swim;
        private NVector[] confirmedSwim=[];
        private MissionAccess.IceProbe? iceProbe;
        internal void SetIceProbe(IEnumerable<DestructibleLevelWall> walls)
        {
            Reset();
            iceProbe=new(walls);
        }
        private bool FreeWater(NVector point)=>iceProbe?.FreeWater(point)??MissionAccess.FreeWater(point);
        internal bool AccessBlockedBy(ReadOnlySpan<ObstacleEdge> edges,float clearance=.25f)=>
            found && !NeedsRefinement && StandingGeometry.AccessBlockedBy(
                Anchor+bestOption.Exit-bestOption.Normal*1.5f,confirmedSwim,bestOption.Access.Inward,edges,clearance);
        private double nextIceCheck;
        internal MissionNavigation.CrewAccess? CaptureAccess(NVector berth)=>
            Applied && found && !NeedsRefinement && berth==Anchor && confirmedSwim.Length>=2
                ? new(Anchor+bestOption.Exit-bestOption.Normal*1.5f,bestOption.Access.Position,
                    bestOption.Access.Inward,confirmedSwim.AsMemory()) : null;
        internal StandbyGeometry.BlockedLeg IceRestriction {get;private set;}
        internal void ObserveIce(NVector[] hull,NVector from,IEnumerable<(NVector A,NVector B)> edges,
            MissionNavigation.CrewAccess? held=null,NVector? berth=null)
        {
            if(Timing.TotalTime<nextIceCheck || held==null && (!Applied || NeedsRefinement))return;
            nextIceCheck=Timing.TotalTime+.5;
            var path=held==null?confirmedSwim.AsSpan():held.Path.Span;
            var exit=held==null?Anchor+bestOption.Exit:path[0];
            var access=held?.Entrance??bestOption.Access.Position;
            var inward=held?.Inward??bestOption.Access.Inward;
            IceRestriction=StandbyGeometry.BlockedLeg.None;
            foreach(var edge in edges)
                IceRestriction|=StandbyGeometry.Restriction(hull,from,berth??Anchor,exit,access,
                    inward,path,new(edge.A,edge.B,default));
        }
        internal bool ReviewingShore {get;private set;}
        internal NVector? SurveyStop {get;set;}
        internal void Reset()
        {
            Cycle.Reset();initialized=found=Applied=NeedsRefinement=false;FoundAt=0;
            ReviewingShore=false;swim=null;SurveyStop=null;
            iceProbe=null;confirmedSwim=[];IceRestriction=StandbyGeometry.BlockedLeg.None;nextIceCheck=0;
            accesses=Array.Empty<MissionAccessPoint>();
            progress.Reset();indirect.Clear();hint=retry=null;refineShore=false;nearSide.Clear();
            generationIndex=stage=validationIndex=forecastIndex=examined=validChoices=0;
            NativeRoute=null;Route=Array.Empty<NVector>();options.Clear();water.Clear();bestScore=float.PositiveInfinity;
            Detail="Preparing native mission access and physical standing candidates";
        }
        internal void RestartLeg(bool refine=false){Reset();refineShore=refine;}
        internal void RecheckOpening(Search proposal)
        {
            RestartLeg(refine:true);
            // Only reuse the location. A route computed without ice can
            // never be applied directly, even if a blocker just vanished.
            if(proposal.found && !proposal.NeedsRefinement && !proposal.bestStanding.Current)
                hint=(proposal.bestStanding,proposal.bestOption);
        }
        internal ApproachSearchResult Step(Steering terminal,Submarine vessel,MissionObjective objective,NVector[] hull,List<ObstacleEdge> edges,double now)
        {
            if(found)
            {
                var access=bestOption.Access;
                bool entranceBlocked=Applied && !NeedsRefinement && access is {Entrance:true,Host:null} &&
                    !OpenNow(access,edges,null);
                if(Moved(access) || entranceBlocked || Applied && !Safe(hull,Anchor,Anchor,edges,.5f))
                {Reset();Detail="Selected standing position became obstructed; searching again";return ApproachSearchResult.Searching;}
                return ApproachSearchResult.Found;
            }
            if(Cycle.Unavailable)return ApproachSearchResult.Unavailable;
            if(!Cycle.Ready(now))return Cycle.Unavailable?ApproachSearchResult.Unavailable:ApproachSearchResult.Searching;
            var current=Num(ConvertUnits.ToSimUnits(vessel.WorldPosition));
            if(!initialized)
            {
                if(Level.Loaded==null || hull.Length<3){Fail(now,"Mission geometry unavailable");return ApproachSearchResult.Searching;}
                // Native graphs are expensive and unused on a clear approach.
                accesses=MissionAccess.Capture(objective,vessel);
                if(accesses.Length==1 && accesses[0] is {Entrance:true,Host:null} mouth &&
                    mouth.Inward!=NVector.Zero && !MouthClear(mouth,edges,null) &&
                    StandingGeometry.TryMouthLane(mouth.Signal,mouth.Inward,DiverHull,CollectionsMarshal.AsSpan(edges),out var lane) &&
                    FreeWater(lane) && FreeWater(lane+mouth.Inward*3))
                    accesses[0]=mouth with {Position=lane};
                hullRadius=hull.Max(p=>p.Length());
                surveyRadius=accesses.Length==0?100:ApproachPlacement.SurveyRadius(
                    accesses.Min(a=>NVector.Distance(current,a.Position)),hullRadius);
                CaptureExits(vessel);
                initialized=true;return ApproachSearchResult.Searching;
            }
            if(stage==0 && (accesses.Length==0 || doors.Length==0))
            {
                Cycle.UseOrdinaryStand();
                Detail="No verified access point or exterior hatch; using the ordinary mission stand";
                return ApproachSearchResult.Unavailable;
            }
            if(objective.PositionWorld is {} marker && progress.Exhausted(now,RemainingToAccess(current,marker)))
            {
                Cycle.UseOrdinaryStand();
                Detail="No closer verified berth while the vessel stopped progressing";
                return ApproachSearchResult.Unavailable;
            }

            // Share one frame budget across cheap stages instead of sleeping one
            // planner tick after every 0.75 seconds of simulated braking/holding.
            long stop=Stopwatch.GetTimestamp()+(long)(Stopwatch.Frequency*.002);
            var scene=edges.Count>32?GeometryIndex.Get(CollectionsMarshal.AsSpan(edges)):null;
            bool usedGraph=false;
            do
            {
                int before=stage;
                if(before is 2 or 7)
                {
                    if(usedGraph || float.IsFinite(bestScore))break;
                    usedGraph=true;
                }
                var result=Advance(terminal,vessel,current,hull,edges,scene,now,stop);
                if(result!=ApproachSearchResult.Searching)return result;
                // Give a long, multi-node route its own validation slice.
                if(stage==before || stage==0 || before==3 && stage==4 && candidateNodes.Length>1)break;
            }
            while(Stopwatch.GetTimestamp()<stop);
            // Never strand a verified choice across a change in the local scene.
            return float.IsFinite(bestScore)?Publish(now,current,hull,edges,scene):ApproachSearchResult.Searching;
        }
        private void CaptureExits(Submarine vessel)
        {
            connected=vessel.GetConnectedSubs().Append(vessel).Where(s=>!s.Removed && !s.Info.IsOutpost).Distinct().ToArray();
            var exitVessels=connected.Where(s=>s==vessel || AutopilotScope.Allows(s)).ToHashSet();
            doors=Door.DoorList.Where(d=>!d.Item.Removed && d.Item.Submarine is {} owner && exitVessels.Contains(owner) &&
                d.LinkedGap is {} g && !g.IsRoomToRoom && g.linkedTo.OfType<Hull>().Count()==1 && g.Size>=50).ToArray();
        }
        private static bool TryExit(Door door,Submarine vessel,out NVector exit,out NVector normal)
        {
            exit=normal=default;
            if(door.Item.Removed || door.LinkedGap is not {} gap || gap.linkedTo.OfType<Hull>().FirstOrDefault() is not {} room ||
                door.IsStuck && !door.IsOpen && gap.Open*gap.Size<50)return false;
            var inside=Num(ConvertUnits.ToSimUnits(room.WorldPosition-door.Item.WorldPosition));
            normal=gap.IsHorizontal?new(-Math.Sign(inside.X),0):new(0,-Math.Sign(inside.Y));
            exit=Num(ConvertUnits.ToSimUnits(door.Item.WorldPosition-vessel.WorldPosition))+normal*2;
            return normal.LengthSquared()>=.5f;
        }

        // A selected stop on the rim is already reachable by the submarine.
        // Verify the remaining journey separately without moving the stop.
        internal void ReviewShore(NVector berth,float radius)
        {
            Anchor=berth;surveyRadius=radius;ReviewingShore=true;
        }
        internal void CheckShore(Submarine vessel,MissionObjective objective,NVector[] hull,List<ObstacleEdge> edges)
        {
            if(!initialized)
            {
                CaptureExits(vessel);
                accesses=MissionAccess.Capture(objective,vessel).Where(a=>!a.Entrance && a.Host==null &&
                    NVector.Distance(Anchor,a.Position)<RequestedRadius-3 && OpenNow(a,edges,null)).ToArray();
                initialized=true;
            }
            if(accesses.Length==0 || generationIndex>=doors.Length){Reset();return;}
            var door=doors[generationIndex];
            var scene=GeometryIndex.Get(CollectionsMarshal.AsSpan(edges));
            if(!TryExit(door,vessel,out var offset,out var normal) ||
                !Safe(hull,Anchor,Anchor,edges,1,scene) ||
                GeometrySweep.Intersects(hull,Anchor,Anchor,new(Anchor+offset,Anchor+offset,default),0,0,1.4f) ||
                !ExitClear(vessel,hull,Anchor,new(default,offset,normal,door.Item.ID),edges,scene))
            {swim=null;generationIndex++;return;}
            var exit=Anchor+offset;
            swim??=StandbyGeometry.SwimRoute(hull,Anchor,exit,accesses.Select(a=>a.Position).ToArray(),edges);
            swim.Step(1.5);
            if(!swim.Finished)return;
            var route=swim.Route;
            swim=null;generationIndex++;
            if(!StandbyGeometry.VerifiedSwim(hull,Anchor,exit,route,CollectionsMarshal.AsSpan(edges)))return;
            var access=accesses.First(a=>a.Position==route[^1]);
            if(!OpenNow(access,edges,scene))return;
            bestOption=new(access,offset,normal,door.Item.ID);Route=[Anchor];FoundAt=Timing.TotalTime;
            confirmedSwim=route;
            ReviewingShore=false;found=Applied=true;
            float length=0;
            for(int i=1;i<route.Length;i++)length+=NVector.Distance(route[i-1],route[i]);
            Detail=$"Physical standing: door={door.Item.ID}; access={access.Source}; swim={length:F1} m; accessConfirmed=True";
        }
        private bool ExitClear(Submarine vessel,NVector[] hull,NVector berth,HatchAccess hatch,List<ObstacleEdge> edges,GeometryIndex? scene)
        {
            var exit=berth+hatch.Exit;
            var start=exit-hatch.Normal*1.5f;
            return Safe(DiverHull,start,exit,edges,.25f,scene,swimming:true) &&
                (!GeometrySweep.Intersects(hull,berth,berth,new(start,exit,NVector.Zero),0,0,0) ||
                VesselHullGeometry.ClearConnectedExit(vessel,connected,hatch.DoorId,start-berth,exit-berth));
        }
        private static bool Moved(MissionAccessPoint access)=>access.Host is {} host &&
            (host.Removed || NVector.DistanceSquared(Num(ConvertUnits.ToSimUnits(host.WorldPosition)),access.HostOrigin)>9);
        private float RemainingToAccess(NVector current,XVector marker)
        {
            // Going around the site to an exterior door can briefly take us
            // farther from the item inside. Measure the actual approach.
            float closest=float.PositiveInfinity;
            foreach(var access in accesses)
                if(access.Entrance && (!water.TryGetValue(access,out bool usable) || usable))
                    closest=Math.Min(closest,NVector.DistanceSquared(current,access.Position));
            return float.IsFinite(closest)?MathF.Sqrt(closest):NVector.Distance(current,Num(ConvertUnits.ToSimUnits(marker)));
        }
        private ApproachSearchResult Advance(Steering terminal,Submarine vessel,NVector current,NVector[] hull,
            List<ObstacleEdge> edges,GeometryIndex? scene,double now,long stop)
        {
            if(stage==0)
            {
                int total=accesses.Length*doors.Length;
                while(generationIndex<total && Stopwatch.GetTimestamp()<=stop)
                {
                    int index=generationIndex++;var door=doors[index/accesses.Length];var access=accesses[index%accesses.Length];
                    if(!TryExit(door,vessel,out var exit,out var normal))continue;
                    // If the endpoint itself is sealed, no combination of
                    // hatches and berths can make this a verified exit.
                    if(access.Entrance && NVector.Distance(current,access.Position)<=RequestedRadius-3 &&
                        !WaterAt(access,edges,scene))continue;
                    var positions=StandingGeometry.Generate(current,access.Position,exit,normal,hullRadius,RequestedRadius,Cycle.Attempt,Cycle.Sector>0,Cycle.Fallback);
                    var hatch=new HatchAccess(access,exit,normal,door.Item.ID);
                    if(hint is {} prior && prior.Hatch.DoorId==door.Item.ID && prior.Hatch.Access==access &&
                        NVector.Distance(current,prior.Stand.Position)<=RequestedRadius-hullRadius-2 &&
                        NVector.DistanceSquared(current,prior.Stand.Position)>=1 &&
                        NVector.Distance(prior.Stand.Position+exit,access.Position)<NVector.Distance(current+exit,access.Position))
                    {
                        positions.Insert(0,prior.Stand with {Score=-5});
                        hint=null;
                    }
                    options.Add(hatch,positions);
                    bool mouth=access.Entrance && access.Host==null;
                    if((refineShore || mouth) && Cycle.Attempt==1 && Cycle.Sector==0 && !Cycle.Fallback &&
                        !GeometrySweep.Intersects(hull,default,default,new(exit,exit,NVector.Zero),0,0,.75f))
                        nearSide.Add(hatch,StandingGeometry.NearSide(current,access.Position,exit,hullRadius,RequestedRadius,mouth));
                }
                if(generationIndex<total)return ApproachSearchResult.Searching;
                if(accesses.Length>0 && accesses.All(a=>a.Entrance && water.TryGetValue(a,out bool usable) && !usable))
                {
                    Cycle.UseOrdinaryStand();
                    Detail="No open water at the surveyed mission entrances";
                    return ApproachSearchResult.Unavailable;
                }
                hint=null;stage=1;return ApproachSearchResult.Searching;
            }
            if(stage==1)
            {
                if(validChoices>=2 || float.IsFinite(bestScore) && (examined>=6 || bestStanding.Current))
                    return Publish(now,current,hull,edges,scene);
                while(Stopwatch.GetTimestamp()<=stop)
                {
                    bool retrying=retry.HasValue;
                    if(retry is {} original){(standing,option)=original;retry=null;}
                    bool extra=!retrying && !options.TryNext(out standing,out option);
                    bool viaGraph=extra && !nearSide.TryNext(out standing,out option);
                    if(!retrying)localOnly=extra && !viaGraph;
                    if(viaGraph)
                    {
                        if(float.IsFinite(bestScore))return Publish(now,current,hull,edges,scene);
                        if(!indirect.TryDequeue(out var pair))
                        {
                            Fail(now,"All bounded physical standing/access candidates were rejected");
                            return ApproachSearchResult.Searching;
                        }
                        (standing,option)=pair;
                    }
                    // Generating all hatches can span several updates. A
                    // current-pose candidate must never steer back to a
                    // position the vessel has since passed.
                    if(standing.Current)standing=standing with {Position=current};
                    candidate=standing.Position;
                    if(Moved(option.Access))continue;
                    if(water.TryGetValue(option.Access,out bool knownFree) && !knownFree)continue;
                    if(standing.Current && !localOnly && NVector.Distance(current+option.Exit,option.Access.Position)>20)continue;
                    if(!Safe(hull,candidate,candidate,edges,1,scene) || !WorldSurvey.OutsideCaves(Level.Loaded!,hull,candidate))continue;
                    if(!standing.QueryLimited && !WaterAt(option.Access,edges,scene))continue;
                    examined++;
                    // First establish a full-hull approach. An unobstructed direct translation needs no bot graph.
                    if(Safe(hull,current,candidate,edges,1,scene))
                    {
                        if(!retrying && !standing.Current && !standing.QueryLimited)
                        {
                            var lo=NVector.Min(NVector.Min(current,candidate)+option.Exit,option.Access.Position);
                            var hi=NVector.Max(NVector.Max(current,candidate)+option.Exit,option.Access.Position);
                            ReadOnlySpan<ObstacleEdge> local=scene==null?CollectionsMarshal.AsSpan(edges):scene.Query(DiverHull,lo,hi,clearance:.25f);
                            if(StandingGeometry.TryExitAlongLeg(hull,current,candidate,option.Exit,option.Access.Position,DiverHull,local,out var nearer) &&
                                WorldSurvey.OutsideCaves(Level.Loaded!,hull,nearer) && Safe(hull,nearer,nearer,edges,1,scene))
                            {
                                retry=(standing,option);
                                standing=standing with {Position=nearer};
                                candidate=nearer;
                            }
                        }
                        candidatePath=new SteeringPath();candidateNodes=new[]{candidate};previous=current;validationIndex=0;stage=3;return ApproachSearchResult.Searching;
                    }
                    if(viaGraph){stage=2;return ApproachSearchResult.Searching;}
                    if(localOnly)continue;
                    indirect.Enqueue((standing,option));
                }
                return ApproachSearchResult.Searching;
            }
            if(stage==2)
            {
                terminal.pathFinder ??=new PathFinder(WayPoint.WayPointList,isCharacter:false){GetNodePenalty=terminal.GetNodePenalty};
                candidatePath=terminal.pathFinder!.FindPath(Xna(current),Xna(candidate),null,"EA physical standing approach");
                if(candidatePath.Unreachable || candidatePath.Nodes.Count==0){stage=1;return ApproachSearchResult.Searching;}
                candidateNodes=candidatePath.Nodes.Select(n=>Num(ConvertUnits.ToSimUnits(n.WorldPosition))).Append(candidate).ToArray();
                previous=current;validationIndex=0;stage=3;return ApproachSearchResult.Searching;
            }
            if(stage==3)
            {
                for(int work=0;validationIndex<candidateNodes.Length && work<8 && Stopwatch.GetTimestamp()<=stop;work++)
                {
                    var next=candidateNodes[validationIndex++];if(!Safe(hull,previous,next,edges,1,scene)){stage=1;return ApproachSearchResult.Searching;}previous=next;
                }
                if(validationIndex<candidateNodes.Length)return ApproachSearchResult.Searching;
                if(Snapshot is not {Model.CanPredict:true} snapshot){stage=1;Detail="Physical stopping/holding model unavailable";return ApproachSearchResult.Searching;}
                forecast=snapshot.State;forecastIndex=0;stage=4;return ApproachSearchResult.Searching;
            }
            if(stage==4 || stage==5)
            {
                if(Snapshot is not {} snapshot){stage=1;return ApproachSearchResult.Searching;}
                while(forecastIndex<12 && Stopwatch.GetTimestamp()<=stop)
                {
                    var command=stage==4?PhysicsPredictor.BrakeCommand(snapshot.Model,forecast):PositionKeeper.Command(snapshot.Model,forecast,candidate,approach:false);
                    var next=PhysicsPredictor.Step(snapshot.Model,forecast,command,.25f);
                    if(!next.IsFinite || !ForecastClear(hull,forecast.Position,next.Position,edges,scene,forecastIndex*.25f))
                    {stage=1;return ApproachSearchResult.Searching;}
                    forecast=next;forecastIndex++;
                }
                if(forecastIndex<12)return ApproachSearchResult.Searching;
                if(stage==4)
                {forecast=snapshot.State with{Position=candidate,Velocity=NVector.Zero,EngineFraction=0,VerticalEngineFraction=0};forecastIndex=0;stage=5;return ApproachSearchResult.Searching;}
                stage=6;return ApproachSearchResult.Searching;
            }
            if(stage==6)
            {
                var exit=candidate+option.Exit;
                if(!ExitClear(vessel,hull,candidate,option,edges,scene))
                {stage=1;return ApproachSearchResult.Searching;}
                if(standing.QueryLimited && NVector.Distance(exit,option.Access.Position)>25)
                {
                    // A surveyed approach leg is explicitly not confirmed access to the job.
                    if(NVector.Distance(current+option.Exit,option.Access.Position)-NVector.Distance(exit,option.Access.Position)<10)
                    {stage=1;return ApproachSearchResult.Searching;}
                    Accept(NVector.Distance(exit,option.Access.Position),verified:false);return ApproachSearchResult.Searching;
                }
                if(!WaterAt(option.Access,edges,scene)){stage=1;return ApproachSearchResult.Searching;}
                ReadOnlySpan<ObstacleEdge> straight=scene==null?CollectionsMarshal.AsSpan(edges):
                    scene.Query(DiverHull,exit,option.Access.Position,clearance:.25f);
                directAccess=StandingGeometry.DirectSwim(hull,candidate,exit,option.Access.Position,DiverHull,straight);
                if(directAccess){Accept(NVector.Distance(exit,option.Access.Position),verified:true);return ApproachSearchResult.Searching;}
                // Every route, including the native path in stage 8, starts at
                // this exit. A blocked first point cannot be fixed by graph search.
                if(GeometrySweep.Intersects(hull,candidate,candidate,new(exit,exit,NVector.Zero),0,0,.75f))
                {stage=1;return ApproachSearchResult.Searching;}
                // A ledge near surface ore can interrupt the last swim leg
                // just like a cave lip. Include its detour in the scene query.
                bool terrainDetour=option.Access.Host==null;
                var radius=new NVector(Math.Max(hullRadius+2,option.Exit.Length()));
                var low=NVector.Min(candidate-radius,option.Access.Position);
                var high=NVector.Max(candidate+radius,option.Access.Position);
                var span=new NVector(StandingGeometry.DetourRadius);
                if(terrainDetour){low-=span;high+=span;}
                ReadOnlySpan<ObstacleEdge> local=scene==null?CollectionsMarshal.AsSpan(edges):scene.Query(DiverHull,low,high,clearance:.25f);
                StandingGeometry.TrySwimAround(hull,candidate,exit,option.Normal,option.Access.Position,DiverHull,local,
                    out float swim,out var turns,terrainDetour);
                var minimum=NVector.Min(exit,option.Access.Position)-span;
                var maximum=NVector.Max(exit,option.Access.Position)+span;
                local=scene==null?CollectionsMarshal.AsSpan(edges):scene.Query(DiverHull,minimum,maximum,clearance:.25f);
                if(StandingGeometry.TrySwimDetour(hull,candidate,exit,option.Access.Position,DiverHull,local,
                    out float detour,out var shortTurns) && detour<swim)
                {swim=detour;turns=shortTurns;}
                if(float.IsFinite(swim)){Accept(swim,verified:true,turns);return ApproachSearchResult.Searching;}
                // Supplementary samples must not queue a fresh graph query
                // for every neighbouring point on the very same shelf.
                if(localOnly){stage=1;return ApproachSearchResult.Searching;}
                stage=7;return ApproachSearchResult.Searching;
            }
            if(stage==7)
            {
                if(level!=Level.Loaded || diverFinder==null)
                {
                    MissionApproach.Reset();level=Level.Loaded;subscribedPoints=WayPoint.WayPointList.ToArray();
                    diverFinder=new PathFinder(WayPoint.WayPointList,isCharacter:true);
                }
                var path=diverFinder!.FindPath(Xna(candidate+option.Exit),Xna(option.Access.Position),null,"EA verified standing access",
                    minGapSize:50,nodeFilter:n=>n.Waypoint.Submarine is not {} owner || !connected.Contains(owner));
                if(path.Unreachable || path.Nodes.Count==0){stage=1;return ApproachSearchResult.Searching;}
                diverNodes=path.Nodes.Select(n=>Num(ConvertUnits.ToSimUnits(n.WorldPosition))).Append(option.Access.Position).ToArray();
                previous=candidate+option.Exit;validationIndex=0;remainingLength=0;stage=8;return ApproachSearchResult.Searching;
            }
            if(stage==8)
            {
                var physical=DiverEdges(edges,vessel);
                for(int work=0;validationIndex<diverNodes.Length && work<8 && Stopwatch.GetTimestamp()<=stop;work++)
                {
                    var next=diverNodes[validationIndex++];
                    if(!Safe(DiverHull,previous,next,physical,.25f) || GeometrySweep.Intersects(hull,candidate,candidate,new(previous,next,NVector.Zero),0,0,.75f))
                    {stage=1;return ApproachSearchResult.Searching;}
                    remainingLength+=NVector.Distance(previous,next);previous=next;
                }
                if(validationIndex<diverNodes.Length)return ApproachSearchResult.Searching;
                Accept(remainingLength,verified:true);return ApproachSearchResult.Searching;
            }
            return ApproachSearchResult.Searching;
        }
        private bool MouthClear(MissionAccessPoint access,List<ObstacleEdge> edges,GeometryIndex? scene)
        {
            var (start,inside)=StandingGeometry.MouthSegment(access.Position,access.Inward);
            return Safe(DiverHull,start,inside,edges,.25f,scene,swimming:true) &&
                (access.Inward==NVector.Zero || FreeWater(inside));
        }
        private bool OpenNow(MissionAccessPoint access,List<ObstacleEdge> edges,GeometryIndex? scene)=>
            (access.Host!=null || MouthClear(access,edges,scene)) && FreeWater(access.Position);
        private bool WaterAt(MissionAccessPoint access,List<ObstacleEdge> edges,GeometryIndex? scene)
        {
            // Free water for a point is insufficient: the last swimming leg
            // must also fit a diver. Hosts use the physical entrance test in
            // stage 8 because the outer envelope can cover a real doorway.
            if(!water.TryGetValue(access,out bool free))water[access]=free=OpenNow(access,edges,scene);
            return free;
        }
        private void Accept(float accessLength,bool verified,StandingGeometry.SwimTurns turns=default)
        {
            // A straight line through the hull is not a competing swim route.
            // This exception is only for a physically verified cave entrance.
            bool mouth=verified && localOnly && option.Access.Entrance && option.Access.Host==null;
            if(localOnly && !StandingGeometry.UsefulLocal(accessLength,
                NVector.Distance(Snapshot!.Value.State.Position+option.Exit,option.Access.Position),mouth))
            {stage=1;return;}
            if(Moved(option.Access) || standing.Current && !mouth && !StandingGeometry.UsefulCurrent(accessLength,verified))
            {stage=1;return;}
            // A leg clipped to the survey boundary may already have reached
            // a verified usable entrance. Do not stop twice at the same site.
            if(verified && standing.QueryLimited && StandingGeometry.UsefulCurrent(accessLength,true))
                standing=standing with {QueryLimited=false};
            float score=StandingGeometry.Rank(accessLength,NVector.Distance(option.Access.Position,option.Access.Signal),
                NVector.Distance(candidate,Snapshot!.Value.State.Position),standing.Current);
            if(score<bestScore)
            {
                bestScore=score;bestOption=option;bestStanding=standing;bestNodes=candidateNodes;bestPath=candidatePath;
                confirmedSwim=!verified?[]:stage==8?[candidate+option.Exit,..diverNodes]:
                    turns.Route(candidate+option.Exit,option.Access.Position);
            }
            validChoices++;stage=1;
        }
        private ApproachSearchResult Publish(double now,NVector current,NVector[] hull,List<ObstacleEdge> edges,GeometryIndex? scene)
        {
            // The entrance survey is cached while testing berths. A drifting
            // wall may have closed it since then, even if the ship leg is clear.
            if(Moved(bestOption.Access) || !bestStanding.QueryLimited && !OpenNow(bestOption.Access,edges,scene))
            {
                water[bestOption.Access]=false;
                bestScore=float.PositiveInfinity;validChoices=0;
                Detail="Mission access changed during survey; checking remaining approaches";
                return ApproachSearchResult.Searching;
            }
            // Walking the diver graph can span several helm updates. The hull
            // may have coasted past the corner since stage 3 checked this leg.
            if(!Safe(hull,current,bestNodes[0],edges,1,scene))
            {
                if(bestNodes.Length==1)indirect.Enqueue((bestStanding,bestOption));
                bestScore=float.PositiveInfinity;validChoices=0;
                Detail="Approach corridor changed during survey; checking remaining routes";
                return ApproachSearchResult.Searching;
            }
            Anchor=bestStanding.Position;Route=bestNodes;NativeRoute=bestPath;NeedsRefinement=bestStanding.QueryLimited;
            options.Clear();nearSide.Clear();indirect.Clear();water.Clear();retry=null;
            FoundAt=now;found=true;
            Detail=$"Physical standing: door={bestOption.DoorId}; access={bestOption.Access.Source}; score={bestScore:F1}; queryLeg={NeedsRefinement}; accessConfirmed={!NeedsRefinement}";
            return ApproachSearchResult.Found;
        }
        private void Fail(double now,string detail)
        {
            Cycle.Failed(now);generationIndex=stage=validationIndex=examined=validChoices=0;
            options.Clear();nearSide.Clear();indirect.Clear();water.Clear();bestScore=float.PositiveInfinity;Detail=detail;hint=retry=null;
        }
        private static List<ObstacleEdge> DiverEdges(List<ObstacleEdge> edges,Submarine vessel)
        {
            var envelopes=new HashSet<(NVector,NVector)>();
            foreach(var other in Submarine.Loaded)
            {
                if(other==vessel || other.Removed || other.HullVertices is not {Count:>=3} vertices)continue;
                var origin=Num(ConvertUnits.ToSimUnits(other.WorldPosition));
                for(int i=0;i<vertices.Count;i++)envelopes.Add((VesselHullGeometry.WorldVertex(other,origin,vertices[i]),
                    VesselHullGeometry.WorldVertex(other,origin,vertices[(i+1)%vertices.Count])));
            }
            return edges.Where(e=>!e.QueryBoundary && !e.ShipOnly && !envelopes.Contains((e.A,e.B))).ToList();
        }
    }
    private static bool Safe(NVector[] shape,NVector start,NVector end,List<ObstacleEdge> edges,float clearance,
        GeometryIndex? scene=null,bool swimming=false)
    {
        ReadOnlySpan<ObstacleEdge> local=scene==null?CollectionsMarshal.AsSpan(edges):scene.Query(shape,start,end,clearance:clearance);
        foreach(var edge in local)
            if(!(swimming && (edge.ShipOnly || edge.QueryBoundary)) && GeometrySweep.Intersects(shape,start,end,edge,0,0,clearance))return false;
        return true;
    }

    private static bool ForecastClear(NVector[] hull,NVector from,NVector to,List<ObstacleEdge> edges,GeometryIndex? scene,float time)
    {
        ReadOnlySpan<ObstacleEdge> local=scene==null?CollectionsMarshal.AsSpan(edges):scene.Query(hull,from,to,time,.25f,.5f);
        foreach(var edge in local)
            if(!GeometrySweep.SafeMotion(hull,from,to,edge,time,.25f,.5f))return false;
        return true;
    }

    internal static float CombatStandOff(List<WeaponSector> weapons,NVector[] hull)
    {
        float radius=hull.Length>0?hull.Max(v=>v.Length()):15;
        var ready=weapons.Where(w=>w.Readiness>0 && float.IsFinite(w.Range) && w.Range>0).ToArray();
        return ready.Length>0?Math.Max(radius+10,ready.Max(w=>w.Range)*.75f):radius+20;
    }

    internal static bool CanSettle(PhysicsSnapshot snapshot,NVector[] hull,NVector stop,List<ObstacleEdge> edges,GeometryIndex scene)
    {
        var braking=snapshot.State;
        var holding=braking with{Position=stop,Velocity=NVector.Zero,EngineFraction=0,VerticalEngineFraction=0};
        for(int i=0;i<12;i++)
        {
            var brake=PhysicsPredictor.Step(snapshot.Model,braking,PhysicsPredictor.BrakeCommand(snapshot.Model,braking),.25f);
            var hold=PhysicsPredictor.Step(snapshot.Model,holding,PositionKeeper.Command(snapshot.Model,holding,stop),.25f);
            if(!brake.IsFinite || !hold.IsFinite ||
                !ForecastClear(hull,braking.Position,brake.Position,edges,scene,i*.25f) ||
                !ForecastClear(hull,holding.Position,hold.Position,edges,scene,i*.25f))return false;
            braking=brake;holding=hold;
        }
        return true;
    }

}


