using System.Numerics;
using EnhancedAutopilot.Prototype;
int count=0;
void Check(bool value,string text){if(!value)throw new Exception(text);count++;}
Vector2 command=new(100,-100);
var previous=command;
for(int i=0;i<30;i++)
{
 command=CommandSmoother.Advance(command,new(-100,100),1f/60);
 Check(Math.Abs(command.X-previous.X)<=400f/60+.0001f && Math.Abs(command.Y-previous.Y)<=500f/60+.0001f,"Native tick cannot jump across rate bound");previous=command;
}
Check(Vector2.Distance(command,new(-100,100))<.001,"Full reversal completes rapidly without overshoot");
Check(CommandSmoother.Advance(new(1,2),new(3,4),0)==new Vector2(1,2),"No elapsed time means no hidden ramp");
var smoother=new CommandSmoother();smoother.Reset(new(-100,100));
Check(smoother.Value==new Vector2(-100,100) && !smoother.Running,"Emergency reset bypasses lag immediately");
var model=new PhysicsModel{Mass=100,HorizontalForce=400,TotalHullVolume=10000,BallastVolume=2000,PumpFlowPerSecond=500,NeutralBallastLevel=.35f};
var snapshot=new PhysicsSnapshot(model,new(Vector2.Zero,Vector2.Zero,700));
Vector2[] hull=[new(-3,-2),new(3,-2),new(3,2),new(-3,2)];
Check(CommandSmoother.Safe(snapshot,hull,[],[],Vector2.Zero,new(100,0)),"Open-water slew has a safe braking tail");
Check(!CommandSmoother.Safe(snapshot,hull,[new(new(3.1f,-100),new(3.1f,100),Vector2.Zero)],[],new(100,0),new(100,0)),"Slew cannot enter a nearby wall before braking");
Check(CommandSmoother.Safe(snapshot,hull,[],[new(Vector2.Zero,Vector2.Zero,7,1)],Vector2.Zero,Vector2.Zero),"Overlapping fish does not reject smoothing of a solid-safe command");
Check(!smoother.Prepare(snapshot,hull,[],[],Vector2.Zero,false) && smoother.Value==Vector2.Zero,"An authoritative safety override is never delayed");
var running=snapshot with {State=snapshot.State with {Velocity=new(2,0)}};
var brake=PhysicsPredictor.BrakeCommand(running.Model,running.State);
var overrideCommand=new Vector2(100,100);
Check(CommandSmoother.ValidateDetour(running,hull,[],false,brake,overrideCommand)==brake,
    "a truncated scene cannot replace a safety stop with a silent detour");
Check(CommandSmoother.ValidateDetour(running,hull,[new(new(3.2f,-20),new(3.2f,20),Vector2.Zero)],true,brake,overrideCommand)==brake,
    "a silent deviation into a wall cannot override braking");
Check(CommandSmoother.ValidateDetour(running,hull,[],true,brake,new(float.NaN,0))==brake,"bad detour retains original plan");
foreach(int side in new[]{1,-1})
{
    var ship=new PhysicsModel{Mass=23472.51f,HorizontalForce=8414.507f,
        TotalHullVolume=1927680, BallastVolume=271872, PumpFlowPerSecond=71150.47f, NeutralBallastLevel=.4963f};
    var frame=new PhysicsSnapshot(ship,new(Vector2.Zero,new(0,-4),135000));
    Vector2[] outline=[new(-12,-4),new(12,-4),new(12,4),new(-12,4)];
    ObstacleEdge[] walls=[new(new(side*15,10),new(side*15,-90),default)];
    RouteFlow current=new(new(0,-8),6,new(side*5,0));
    foreach(bool detour in new[]{false,true})
    {
        bool Safe(RouteFlow[] fields)=>CommandSmoother.Safe(frame,outline,walls,[],Vector2.Zero,new(0,-60),
            detourPulse:detour,coastDeadline:long.MaxValue,currents:fields);
        Check(Safe([]) && !Safe([current]) && Safe([current,current with{Acceleration=-current.Acceleration}]),
            "a current encountered during the stopping tail rules out the slew or detour only while unopposed");
    }
}
{
    // Recorded travel demands while the helm's power budget changed. Replay
    // both headings in virtual units, with the cap applied once at publication.
    var ship=new PhysicsModel{Mass=52813.29f,HorizontalForce=21361.416f,TotalHullVolume=4382046,
        FixedWaterVolume=10137.8125f,BallastVolume=418048,PumpFlowPerSecond=141351.64f,NeutralBallastLevel=.706f};
    foreach(int sign in new[]{1,-1})
    {
        var moving=new PhysicsSnapshot(ship,new(Vector2.Zero,new(sign*3.66f,.098f),299238.9f,sign*.24f));
        float output=sign*16.7f;
        foreach(var (demand,cap,distance) in new[]{(90.5f,.905f,36.8f),(-8.42f,.853f,36.1f),
            (90.25f,.903f,35.3f),(-32.3f,.84f,34.6f),(56.48f,.89f,33.9f)})
        {
            smoother.Reset(new(output/cap,0));
            var limited=smoother.CruiseDemand(moving,hull,[],new(sign*demand/cap,17),sign*distance,.2f);
            Check(limited.X*sign>0 && limited.Y==17 && Math.Abs(limited.X)<=100,"Brief supply dips cannot reverse travel or change ballast");
            Check(Math.Abs(limited.X*cap-output)<35,"Consecutive demands do not swing between opposite extremes");
            output=limited.X*cap;
        }
        smoother.Reset(new(sign*100,0));
        var reverse=new Vector2(-sign*100,13);
        var distant=sign*100;
        var dip=new PhysicsSnapshot(ship with {HorizontalForce=ship.HorizontalForce*.42f},
            moving.State with {Velocity=new(sign*3.76f,0),EngineFraction=sign*.71f/.42f});
        Check(smoother.CruiseDemand(dip,hull,[],reverse,distant,.217f).X*sign>0,"A one-tick full reversal can be rejected on a verified open leg");
        var weak=moving with {Model=ship with {ForwardForce=ship.HorizontalForce*(sign<0?.4f:1),ReverseForce=ship.HorizontalForce*(sign>0?.4f:1)}};
        Check(smoother.CruiseDemand(weak,hull,[],reverse,sign*18,.2f)==reverse,"The braking tail must stop before the intended position");
        Check(smoother.CruiseDemand(moving,hull,[],reverse,sign*4,.2f)==reverse,"Final approach retains the requested brake");
        Check(smoother.CruiseDemand(moving,hull,[],reverse,-distant,.2f)==reverse,"A true course reversal is immediate");
        Check(smoother.CruiseDemand(moving,hull,[new(new(sign*5,-20),new(sign*5,20),Vector2.Zero)],reverse,distant,.2f)==reverse,
            "An obstructed braking tail rejects the travel filter");
        smoother.Reset(reverse);
        Check(!smoother.ConfirmAcceleration(sign*1.1f,sign*100,false),"An isolated accelerating ice preview cannot cancel an ongoing brake");
        Check(smoother.ConfirmAcceleration(sign*1.1f,sign*100,true),"Repeated live passage enables acceleration");
        Check(smoother.ConfirmAcceleration(sign*1.1f,-sign*100,false),"An emergency reverse is never deferred");
        Check(smoother.ConfirmAcceleration(0,sign*100,false),"A stopped vessel can leave immediately");
        Check(!smoother.ConfirmAcceleration(sign*.08f,sign*100,false,escaping:true) &&
            !smoother.ConfirmAcceleration(0,sign*100,false,escaping:true),
            "An isolated forward corridor cannot interrupt a lateral escape from the same moving body");
        Check(smoother.ConfirmAcceleration(sign*.08f,sign*100,true,escaping:true) &&
            smoother.ConfirmAcceleration(sign*.08f,sign*100,false,escaping:false),
            "A repeated preview or a different body can release the lateral escape");
        Check(smoother.ConfirmAcceleration(sign*.08f,-sign*100,false,escaping:true) &&
            smoother.ConfirmAcceleration(sign*.08f,0,false,escaping:true),
            "Brake and neutral remain available during an escape");
        Check(smoother.CruiseDemand(snapshot,hull,[],new(sign*100,0),distant,.2f).X==sign*100,"No loss of starting thrust");
        for(int i=0;i<12;i++)
            smoother.Reset(smoother.CruiseDemand(moving,hull,[],new(sign*100,0),distant,.2f));
        Check(smoother.Value.X==sign*100,"Sustained acceleration recovers full thrust");
        for(int i=0;i<12;i++)
            smoother.Reset(smoother.CruiseDemand(moving,hull,[],reverse,distant,.2f));
        Check(smoother.Value==reverse,"A persistent deceleration request is never discarded");
    }
}
{
    // The verified constant demand stops short of the target. Keeping the old
    // thrust during a native ramp would cross it on this asymmetric drive.
    foreach(int sign in new[]{1,-1})
    {
        const float force=14784.359f;
        var m=new PhysicsModel{Mass=27213.158f,HorizontalForce=force*.4f,TotalHullVolume=2290432,
            ForwardForce=force*(sign>0?2.5f:.4f),ReverseForce=force*(sign<0?2.5f:.4f),
            BallastVolume=419328,PumpFlowPerSecond=36000,NeutralBallastLevel=.3824f};
        var moving=new PhysicsSnapshot(m,new(Vector2.Zero,new(sign*1.5f,0),m.TotalHullVolume*.07f,sign*.9f));
        float target=sign*7.11f;
        var planned=new Vector2(-sign*62.48f,PhysicsPredictor.VerticalCommand(m,0));
        var start=new Vector2(sign*100,planned.Y);
        smoother.Reset(start);
        var filtered=smoother.CruiseDemand(moving,hull,[],planned,target,.2f);
        Check(filtered!=planned && CommandSmoother.Safe(moving,hull,[],[],filtered,filtered,stopBeforeX:target),
            "The verified travel pulse fits before the target in either direction");
        Check(!smoother.Prepare(moving,hull,[],[],filtered,true,target) && smoother.Step(1f/60)==filtered,
            "A slower ramp cannot spend the verified braking reserve");
        smoother.Reset(start);
        Check(smoother.Prepare(moving,hull,[],[],filtered,true,sign*10),"A ramp with enough room remains enabled");
    }
}
{
    // Recorded 379.92 s reversal, mirrored in both travel directions.
    var ship=new PhysicsModel{Mass=52813.29f,HorizontalForce=17475.506f,TotalHullVolume=4382046,
        FixedWaterVolume=10138,BallastVolume=418048,PumpFlowPerSecond=107211.28f,NeutralBallastLevel=.706f};
    foreach(int sign in new[]{1,-1})
    {
        var moving=new PhysicsSnapshot(ship,new(Vector2.Zero,new(sign*5.56f,2.23f),227052,sign));
        Vector2 start=new(sign*100,18.94f),turn=new(-sign*19.83f,-100);
        float offset=sign*84.79f;
        var travel=new CommandSmoother();
        travel.Reset(start);
        var held=travel.CruiseDemand(moving,hull,[],turn,offset,.2f,detour:true);
        Check(held.X*sign>0 && held.Y==start.Y,"A one-frame mode change preserves the proven side of the detour");
        travel.Prepare(moving,hull,[],[],held,false);
        Check(travel.CruiseDemand(moving,hull,[],turn,offset,.2f,detour:true)==turn,
            "A repeated change of side is not held indefinitely");
        travel.Reset(start);
        var stop=PhysicsPredictor.BrakeCommand(ship,moving.State);
        Check(travel.CruiseDemand(moving,hull,[],stop,offset,.2f,detour:true)==stop,
            "A physical emergency brake remains immediate");
        Check(travel.CruiseDemand(moving,hull,[new(new(sign*10,-100),new(sign*10,100),Vector2.Zero)],turn,offset,.2f,detour:true)==turn,
            "A failed terrain sweep preserves the original evasive command");
        travel.Reset();
        Check(!travel.ConfirmAcceleration(sign*4,sign*100,false) && travel.ConfirmAcceleration(sign*4,sign*100,true),
            "A coasting frame between braking and an optional lane still needs a second acceleration proof");
        var release=travel.CruiseDemand(moving,hull,[],start,offset,.2f);
        Check(release.X*sign>0 && release.X*sign<100,"Thrust resumes progressively from coast while travelling");
    }
}
{
    // At 71.92 s the supply cap fell from 50% to 12%. The entire braking
    // tail fits before the next waypoint, although it exceeds 25 seconds.
    var ship=new PhysicsModel{Mass=52813.29f,HorizontalForce=1783.4515f,TotalHullVolume=4382046,
        FixedWaterVolume=10137.75f,BallastVolume=418048,PumpFlowPerSecond=81795.81f,NeutralBallastLevel=.706f,
        EngineDeadzone=.0833333f};
    foreach(int sign in new[]{1,-1})
    {
        var moving=new PhysicsSnapshot(ship,new(Vector2.Zero,new(sign*3.026299f,-1.98721f),401254.38f,sign*3.470927f));
        Vector2 demand=new(-sign*100,24.9743f),coast=new(0,demand.Y),leg=new(sign*137.18317f,-84.90433f);
        Vector2 next=leg*1.5f;
        bool Can(PhysicsSnapshot p,Vector2 command,Vector2 route,Vector2 waypoint,ObstacleEdge[] edges)=>
            CommandSmoother.CanCoast(p,hull,edges,command,route,[waypoint]);
        Check(!CommandSmoother.Safe(moving,hull,[],[],coast,coast,stopBeforeX:leg.X),
            "The normal short control horizon cannot prove this low-power stop");
        Check(Can(moving,demand,leg,next,[]),"A verified extended stop permits coasting without changing the thrust cap");
        var delayed=new DelayedSurvey();
        Check(CommandSmoother.CanCoast(moving,hull,delayed,demand,leg,[next]) && delayed.Reads>0,
            "A scheduling delay cannot invalidate completed coast checks in clear water");
        Check(!CommandSmoother.CanCoast(moving,hull,new DelayedSurvey(new ObstacleEdge(
            new(sign*62,-100),new(sign*62,100),Vector2.Zero)),demand,leg,[next]),
            "An incomplete geometry check never authorizes coast");
        Check(!Can(moving,demand,leg,leg,[]) && !Can(moving,demand,leg,next+new Vector2(0,10),[]),
            "A stop or a turn is not a straight through leg");
        Check(!Can(moving,demand,leg*.4f,next,[]),"The ship still has to stop short of the current steering target");
        Check(!Can(moving,demand,leg,next,[new(new(sign*62,-100),new(sign*62,100),Vector2.Zero)]),
            "A wall late in the braking tail cannot be ignored");
        Check(!Can(moving,demand,-leg,-next,[]) && !Can(moving,PhysicsPredictor.BrakeCommand(ship,moving.State),leg,next,[]),
            "Reversing course and immediate braking always win");
        Check(!Can(moving with {Model=ship with {HorizontalForce=16000}},demand,leg,next,[]),
            "Thruster demand is preserved when the current speed remains attainable");
        var weak=ship with {ForwardForce=sign<0?300:ship.HorizontalForce,ReverseForce=sign>0?300:ship.HorizontalForce};
        Check(!Can(moving with {Model=weak},demand,leg,next,[]),"No coast without a complete stop on an asymmetric drive");
    }
}
{
    var heavy=new PhysicsModel{Mass=23472.51f,HorizontalForce=8084.6426f,TotalHullVolume=1927680,
        FixedWaterVolume=133767.08f,BallastVolume=271872,PumpFlowPerSecond=64876.137f,NeutralBallastLevel=.4963f};
    var wet=new PhysicsSnapshot(heavy,new(Vector2.Zero,new(3.1298048f,-1.5981461f),394794.6f,.7688558f));
    Vector2 dive=new(73.71315f,-100),drain=new(dive.X,PhysicsPredictor.VerticalCommand(heavy,0));
    Check(CommandSmoother.ValidateDetour(wet,hull,[],true,dive,drain)==dive,"Ordinary detours keep their original horizon");
    Check(CommandSmoother.ValidateDetour(wet,hull,[],true,dive,drain,ballastRecovery:true)==drain,
        "A flooded hull can still verify its complete stop beyond 25 seconds");
    Check(CommandSmoother.ValidateDetour(wet,hull,[new(new(-100,-18),new(100,-18),Vector2.Zero)],
        true,dive,drain,ballastRecovery:true)==dive,"Ballast recovery cannot waive an obstructed stopping path");
}
PrototypeRuntime.CheckHelmRecovery(Check);
var posts=new HelmOwnership<object>();
object a=new(),b=new();
object? owner=null;
int transfers=0;
for(int frame=0;frame<60;frame++)
{
    foreach(object post in new[]{a,b})
    {
        if(posts.Grant(owner,post,false,false,frame) && post!=owner){owner=post;transfers++;}
        posts.Observe(post,true,false);
    }
}
Check(transfers==1 && owner==a,"two simultaneously selected consoles acquire once across 120 updates");
Check(!posts.Changed(b,false) && posts.Changed(b,true) && !posts.Changed(b,true),"ignore repeated native path request");
Check(!posts.Grant(owner,b,false,true,61),"observing another terminal does not clear an emergency");
Check(posts.Grant(owner,b,true,false,62) && !posts.Grant(b,a,true,false,62),"one transfer per authority tick");
Check(posts.Grant(b,a,true,false,63),"explicit handover on later input");
Check(new HelmOwnership<object>().Grant(null,b,false,false,62),"another vessel has independent ownership");
var arbitration=new HelmOwnership<object>();
Check(arbitration.Grant(null,b,true,false,0) && !arbitration.Grant(b,a,true,false,0),"first operator reserves the tick");
var autoPost=new HelmOwnership<object>();
Check(autoPost.Grant(null,b,false,false,0) && autoPost.Grant(b,a,true,false,0),"explicit selection overrides incidental startup");
Check(autoPost.Grant(a,a,true,false,1) && !autoPost.Grant(a,b,true,false,1),"explicit re-selection reserves the tick");
Check(posts.PollAlerts(a,0,true) && !posts.PollAlerts(a,.02,true) && posts.PollAlerts(b,.02,true),
    "poll cadence is independent per post");
Check(posts.PollAlerts(a,.03,false) && posts.PollAlerts(a,.04,true) && posts.PollAlerts(a,.15,true),
    "power edges bypass alert throttle");
var call=new OperatorCallState();
call.Update(1,1,0,true,false);Check(call.Sequence==1 && call.Kind==1,"First unattended request signals immediately");
call.Update(1,1,14.99,true,false);Check(call.Sequence==1,"No repeat before fifteen seconds");
call.Update(1,1,15,true,false);Check(call.Sequence==2,"Pending request repeats at fifteen seconds");
call.Update(1,1,16,true,true);Check(call.Kind==0,"An operator cancels current call");
call.Update(1,1,17,true,false);Check(call.Sequence==3,"Unattended pending request calls again");
call.Update(2,2,18,true,false);Check(call.Sequence==4 && call.Kind==2,"New ice identity starts a new call");
call.Update(2,2,19,false,false);Check(call.Kind==0,"Power loss or muted settings cancel call");
call.Update(2,2,20,true,false);Check(call.Sequence==5,"Restored enabled request starts a fresh call");
call.Update(0,0,21,true,false);Check(call.Kind==0,"Resolved request has no call");
call.Update(2,3,22,true,false);Check(call.Kind==0,"Unknown request kind cannot call");
Console.WriteLine($"Command slew and operator-call policy: {count}/{count}");

sealed class DelayedSurvey(params ObstacleEdge[] edges):IReadOnlyList<ObstacleEdge>
{
    public int Reads {get;private set;}
    public int Count=>edges.Length;
    public ObstacleEdge this[int i]=>edges[i];
    public IEnumerator<ObstacleEdge> GetEnumerator()
    {
        if(++Reads==1)System.Threading.Thread.Sleep(6);
        return ((IEnumerable<ObstacleEdge>)edges).GetEnumerator();
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator();
}
