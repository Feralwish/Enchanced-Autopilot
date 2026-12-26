using System.Numerics;
using EnhancedAutopilot.Prototype;
int checks=0;
void Check(bool value,string name){if(!value)throw new InvalidOperationException(name);checks++;}
var model=new PhysicsModel{Mass=100,HorizontalForce=80,TotalHullVolume=10000,BallastVolume=2000,PumpFlowPerSecond=500,NeutralBallastLevel=.35f};
var state=new PhysicsState(Vector2.Zero,new(2,0),700);
var snapshot=new PhysicsSnapshot(model,state);
Vector2[] hull={new(-3,-2),new(3,-2),new(3,2),new(-3,2)};
var route=new Vector2(80,0);var planned=new Vector2(100,0);
AcousticSource[] quiet={new(1,Vector2.Zero,1)};
AcousticSource[] loud={new(1,Vector2.Zero,20)};
AcousticListener[] ahead={new(1,new(24,0),Vector2.Zero,1,-1,false)};
float Risk(AcousticSource[] sources,AcousticListener[]? listeners=null,float time=0)=>SilentRoutePolicy.Risk(Vector2.Zero,time,sources,listeners??ahead);
Check(Risk(quiet)==0,"current quiet source range leaves distant listener outside native hearing");
Check(Risk(loud,ahead)<Risk(loud,new[]{ahead[0] with {Hearing=2}}),"actual hearing multiplier changes acoustic exposure");
Check(Risk(loud,new[]{ahead[0] with {Hearing=2,MaximumDistance=10}})==0,"native maximum perception cap limits hearing distance");
Check(Risk(new[]{new AcousticSource(1,new(15,0),10)})>Risk(new[]{new AcousticSource(1,new(-15,0),10)}),"sources use individual current positions instead of vessel centre");
Check(Risk(loud.Concat(loud).ToArray())==Risk(loud),"two identical SoundRange radii are not added as decibels");
Check(Risk(loud,new[]{ahead[0] with {Velocity=new(-2,0)}},5)>Risk(loud,ahead,5),"listener movement is included in future hearing risk");
Check(Risk(loud,new[]{ahead[0] with {Attacking=true}})==0,"actual attacker is excluded from concealment optimization");
Check(Risk(new[]{new AcousticSource(-1,Vector2.Zero,10,15)},new[]{ahead[0] with {Position=new(16,0),Hearing=.2f}})>0,
    "overflow source spatial spread remains conservative for weak-hearing creatures");
var policy=new SilentRoutePolicy();
SilentRouteDecision Plan(AcousticSource[] sources,AcousticListener[]? listeners=null,ObstacleEdge[]? edges=null,CreatureThreat[]? creatures=null,float budget=float.PositiveInfinity)
    =>policy.Plan(snapshot,hull,edges??[],creatures??[],sources,listeners??ahead,route,planned,.2f,budget);
var decision=Plan(quiet);
Check(decision.Mode==SilentRouteMode.Direct&&decision.CommandVirtual==planned,"quiet current equipment keeps existing direct command");
decision=Plan(loud,new[]{ahead[0] with {Position=new(20,0)}});
Check(decision.Mode is SilentRouteMode.Wait or SilentRouteMode.DetourAbove or SilentRouteMode.DetourBelow,"risky loud direct route selects a safe detour or wait");
decision=Plan(quiet);
Check(decision.Mode==SilentRouteMode.Direct&&decision.CommandVirtual==planned,"manually reduced native sound range immediately affects route choice");
decision=Plan(new[]{new AcousticSource(1,Vector2.Zero,0)});
Check(decision.Mode==SilentRouteMode.Direct&&decision.CommandVirtual==planned,"zero current source noise releases acoustic waiting rather than retaining an old hold");
decision=Plan(loud,new[]{ahead[0] with {Hearing=.01f}});
Check(decision.Mode==SilentRouteMode.Direct&&decision.CommandVirtual==planned,"weak native hearing permits a physically safe direct route");
decision=Plan(Array.Empty<AcousticSource>());
Check(decision.Mode==SilentRouteMode.Direct&&decision.CommandVirtual==planned,"removing current ship sources cannot leave a stale acoustic holding state");
decision=Plan(loud,new[]{ahead[0] with {Attacking=true}});
Check(decision.Mode==SilentRouteMode.Defense&&decision.CommandVirtual==planned,"pursuit is left to existing defensive planner rather than stealth waiting");
decision=Plan(loud,budget:0);
Check(decision.CommandVirtual==planned&&decision.BudgetLimited,"budget exhaustion cannot introduce an unverified alternative");
var overhead=new ObstacleEdge(new(-100,4),new(100,4),Vector2.Zero);
var under=new ObstacleEdge(new(-100,-4),new(100,-4),Vector2.Zero);
policy.Reset();
decision=Plan(loud,new[]{ahead[0] with {Position=new(20,0)}},new[]{overhead,under});
Check(decision.Mode is SilentRouteMode.Wait or SilentRouteMode.Direct,"noise optimization cannot turn into cave ceiling/floor");
var listenersBelow=new[]{ahead[0] with {Position=new(10,-8)}};
policy.Reset();
AcousticSource[] localNoise={new(5,Vector2.Zero,12)};
var nearListener=new[]{ahead[0] with {Position=new(14,0)}};
var selected=policy.Plan(snapshot,hull,[],[],localNoise,nearListener,route,planned,.2f,float.PositiveInfinity);
Check(selected.Mode is SilentRouteMode.DetourAbove or SilentRouteMode.DetourBelow,"quiet lateral-first maneuver is preferred over indefinite waiting when physically available");
for(int i=0;i<8;i++)
{
    var jitter=new[]{nearListener[0] with {Position=nearListener[0].Position+new Vector2(0,i%2==0?.05f:-.05f)}};
    decision=policy.Plan(snapshot,hull,[],[],localNoise,jitter,route,planned,.2f,float.PositiveInfinity);
    Check(!(selected.Mode==SilentRouteMode.DetourAbove&&decision.Mode==SilentRouteMode.DetourBelow)&&
        !(selected.Mode==SilentRouteMode.DetourBelow&&decision.Mode==SilentRouteMode.DetourAbove),"small acoustic fluctuations do not invert a chosen passing side");
    selected=decision;
}
var denseSources=Enumerable.Range(0,64).Select(i=>new AcousticSource(i,new((i%8-4)*.5f,(i/8-4)*.5f),12+i%4)).ToArray();
var denseListeners=Enumerable.Range(0,16).Select(i=>new AcousticListener(i,new(20+i*2,(i%2==0?1:-1)*8),new(.1f,0),1,-1,false)).ToArray();
var denseTerrain=Enumerable.Range(0,512).Select(i=>new ObstacleEdge(new(-100+i%64*5,i<256?-60:60),new(-96+i%64*5,i<256?-60:60),Vector2.Zero)).ToArray();
for(int i=0;i<10;i++)new SilentRoutePolicy().Plan(snapshot,hull,denseTerrain,[],denseSources,denseListeners,route,planned,.2f,2);
// Compare the optimized query with the original full scan including
// source spread, individual hearing caps, vessel offsets and movement.
var random=new Random(781);
for(int test=0;test<1000;test++)
{
    var location=new Vector2(random.Next(-60,61),random.Next(-40,41));
    float time=random.NextSingle()*10;
    var src=denseSources.Append(new AcousticSource(99,new(0,20),9,7)).ToArray();
    var actors=denseListeners.Select(l=>l with {Hearing=random.NextSingle()*2, MaximumDistance=random.Next(-1,35)}).ToArray();
    float reference=0;
    foreach(var l in actors)foreach(var s in src)
    {
        float r=s.SoundRange*l.Hearing;
        if(l.MaximumDistance>=0)r=Math.Min(r,l.MaximumDistance);
        r+=s.Spread;
        if(r<=0 || l.Hearing<=0)continue;
        float d=Vector2.Distance(location+s.Offset,l.Position+l.Velocity*time);
        reference=Math.Max(reference,Math.Clamp((r*1.1f-d)/(r*.4f),0,1));
    }
    Check(reference==SilentRoutePolicy.Risk(location,time,src,actors),"bounded hearing equals exhaustive scan");
}
var timings=new double[40];int limited=0;
for(int i=0;i<timings.Length;i++)
{
    long started=System.Diagnostics.Stopwatch.GetTimestamp();
    var measured=new SilentRoutePolicy().Plan(snapshot,hull,denseTerrain,[],denseSources,denseListeners,route,planned,.2f,2);
    timings[i]=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    if(measured.BudgetLimited)limited++;
}
Array.Sort(timings);
Console.WriteLine($"Silent route CPU64sources/16listeners/512edges: mean={timings.Average():0.000}ms p95={timings[37]:0.000}ms max={timings[^1]:0.000}ms limited={limited}/40");
Console.WriteLine($"Silent route: {checks}/{checks}");
