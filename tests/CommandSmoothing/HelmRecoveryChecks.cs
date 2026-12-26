using Barotrauma;
using Barotrauma.Items.Components;
using System.Numerics;

namespace Barotrauma
{
    internal static class Timing {internal static double TotalTime=>5;internal const double Step=1d/60;}
    internal sealed class Submarine { internal bool Grounded; internal Vector2 WorldPosition {get;set;} }
    internal sealed record Order(string Identifier,string Option,object? TargetItemComponent,object? TargetEntity);
    internal sealed class Character
    {
        internal static readonly List<Character> CharacterList=new();
        internal List<Order> CurrentOrders {get;init;}=new();
        internal bool IsBot {get;init;}
        internal bool Removed {get;init;}
        internal bool IsDead {get;init;}
        internal object? SelectedItem,SelectedSecondaryItem;
    }
    namespace Items.Components
    {
        internal sealed class Steering(Submarine vessel)
        {
            internal Submarine? ControlledSub=vessel;
            internal Character? user;
            internal bool AutoPilot=true,MaintainPos,HasPower=true;
            internal bool navigateTactically;
            internal bool DisableControls {get;set;}
            internal float AIRamTimer;
            internal bool LevelStartSelected,LevelEndSelected=true,unsentChanges;
            internal Vector2? PosToMaintain;
            internal void SetDestinationLevelStart(){LevelStartSelected=true;LevelEndSelected=MaintainPos=false;}
            internal void SetDestinationLevelEnd(){LevelEndSelected=true;LevelStartSelected=MaintainPos=false;}
            internal void SetMaintainPosition(){MaintainPos=true;LevelStartSelected=LevelEndSelected=false;}
            internal readonly Item Item=new();
        }
        internal sealed class Item { internal bool Removed {get;set;} internal Submarine? Submarine {get;set;} }
    }
}

namespace EnhancedAutopilot.Prototype
{
    internal static class HelmControl
    {
        internal static bool CanOperate(Steering helm,Character? actor) =>
            actor is {Removed:false,IsDead:false} && (actor.SelectedItem==helm.Item || actor.SelectedSecondaryItem==helm.Item);
    }
    internal static class PrototypeNetwork
    {
        internal static void InvalidateModeRequests(Submarine vessel,Steering terminal){}
#if SERVER
        internal static Action<Steering>? Pending;
        internal static void PairProtectedMode(Steering terminal)=>Pending?.Invoke(terminal);
#endif
    }
    internal static class EmergencyController
    {
        internal static bool HasGroundSupport(Submarine vessel)=>vessel.Grounded;
    }
    internal sealed class MissionNavigation
    {
        internal bool CrewWaiting;
        internal bool CanDepart(Submarine vessel)=>!CrewWaiting;
        internal static bool CanReleaseEmergency(bool fresh,Submarine vessel,Func<Submarine,bool> supported)=>
            fresh && !supported(vessel);
    }

    // Use Core's actual poll and ownership decisions. Replace only the game
    // endpoints and side effects of releasing equipment and cached motion.
    internal static partial class PrototypeRuntime
    {
        internal sealed class Context
        {
            internal readonly DescentMonitor Descent=new();
            internal readonly MissionNavigation Missions=new();
            internal readonly HelmOwnership<Steering> Posts=new();
            internal readonly OutputState Output=new();
            internal FlightRecorder? Recorder;
            internal sealed class OutputState
            {
                internal int Clears;
                internal void ClearCommand()=>Clears++;
            }
            internal bool? MissionMode;
            internal double LastUpdate;
            internal Vector2 LastHelmPosition;
            internal double SelectorObservedAt=double.NegativeInfinity;
            internal Vector2 SelectorOrigin;
            internal Steering? Owner;
            internal NavigationDirector Director;
            internal Vector2? DescentAnchor;
            internal object? Return;
            internal bool PowerHold,Suspended,EmergencyStopped;
            internal int Suspensions,Resets;
        }
        private static void ResetNavigation(Context c)=>c.Resets++;
        private static bool Selected(Steering helm)=>helm.AutoPilot && !helm.MaintainPos && (helm.LevelStartSelected || helm.LevelEndSelected);
        private static bool MissionSelected(Steering helm)=>Selected(helm) && helm.LevelStartSelected;
        private static void TransferNavigation(Context c,Steering terminal,HandoffReason cause=HandoffReason.Selector)=>c.Owner=terminal;
        private static void SuspendControlCore(Context c,bool power)
        {
            c.Suspensions++;
            c.Suspended=true;
            c.Director.Decide(power?c.Director.Order:NavigationOrder.None,false,false,PropulsionState.NoPower,false);
            c.Descent.Interrupt();
            c.DescentAnchor=null;
        }

        internal static void CheckHelmRecovery(Action<bool,string> check)
        {
            var failures=new List<string>();
            void Expect(bool ok,string name)
            {
                if(!ok)failures.Add(name);
                else check(ok,name);
            }
            var vessel=new Submarine();
            var helm=new Steering(vessel);
            var other=new Steering(vessel);
            var live=new Context{Owner=helm,MissionMode=false,LastUpdate=Timing.TotalTime-Timing.Step};
            live.Director.Decide(NavigationOrder.Passage,false,false,PropulsionState.Ready,false);
            helm.PosToMaintain=vessel.WorldPosition;
            Expect(CanDiscardIdleAnchor(live,helm,vessel),"A phantom hold stole an active passage");
            foreach(var velocity in new[]{new Vector2(6.141f,.972f),new Vector2(12,0)})
            {
                live.LastHelmPosition=vessel.WorldPosition-velocity*(100f/60);
                helm.PosToMaintain=live.LastHelmPosition;
                Expect(CanDiscardIdleAnchor(live,helm,vessel),"A one-step anchor overrode the route at speed");
                helm.PosToMaintain=live.LastHelmPosition+Vector2.UnitX;
                Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A nearby waypoint was treated as a native snapshot");
            }
            live.LastUpdate-=1;
            helm.PosToMaintain=live.LastHelmPosition;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A past owner observation could reclaim a later order");
            helm.Item.Submarine=new(){WorldPosition=new(333,555)};
            helm.PosToMaintain=null;
            ObserveOwnedSelector(live,helm,true);
            helm.PosToMaintain=helm.Item.Submarine.WorldPosition;
            helm.Item.Submarine.WorldPosition+=Vector2.One;
            Expect(CanDiscardIdleAnchor(live,helm,vessel),"A missing motion tick hid a fresh native console anchor");
            ObserveOwnedSelector(live,helm,false);
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A stale selector restored an interrupted order");
            helm.Item.Submarine=vessel;
            live.LastUpdate=Timing.TotalTime;
            helm.PosToMaintain=vessel.WorldPosition;
            Expect(!CanDiscardIdleAnchor(live,other,vessel) && !CanDiscardIdleAnchor(live,helm,new()),
                "A secondary helm or a different vessel inherited route restoration");
            helm.PosToMaintain=new Vector2(100,50);
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A deliberate waypoint was discarded");
            helm.PosToMaintain=default(Vector2);
            helm.MaintainPos=true;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"An explicit hold was discarded");
            helm.MaintainPos=false;
            helm.AutoPilot=false;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"Manual helm was reclaimed");
            helm.AutoPilot=true;
            helm.navigateTactically=true;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"Tactical order was discarded");
            helm.navigateTactically=false;
            helm.AIRamTimer=1;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A ram was interrupted");
            helm.AIRamTimer=0;
            helm.user=new(){IsBot=true,SelectedItem=helm.Item};
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A pilot bot was overridden");
            helm.user.SelectedItem=other.Item;
            Expect(CanDiscardIdleAnchor(live,helm,vessel),"A former bot at a different station blocked the active route");
            helm.user.SelectedSecondaryItem=helm.Item;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"Secondary control by the pilot was overridden");
            helm.user=null;
            var pilot=new Character{IsBot=true};
            Character.CharacterList.Add(new(){IsBot=true,CurrentOrders=null!});
            Character.CharacterList.Add(pilot);
            pilot.CurrentOrders.Add(new("steer","maintainposition",null,helm.Item));
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A pending crew hold lost its anchor");
            var crewHold=new Context{Owner=helm,Director=live.Director,Recorder=new()};
            PollInactiveOwner(crewHold,helm,vessel,false);
            Expect(double.IsNaN(crewHold.Recorder.IncidentAt),"A pending crew hold was labelled a release fault");
            pilot.CurrentOrders[0]=new("steer","maintainposition",other,null);
            Expect(CanDiscardIdleAnchor(live,helm,vessel),"Unrelated helm orders affected this vessel");
            Character.CharacterList.Clear();
            helm.HasPower=false;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"An unpowered helm was rearmed");
            helm.HasPower=true;
            helm.SetDestinationLevelStart();
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"A destination change inherited the old route");
            live.MissionMode=true;
            live.Director.Decide(NavigationOrder.Mission,false,false,PropulsionState.Ready,false);
            Expect(CanDiscardIdleAnchor(live,helm,vessel),"A stale anchor still overrode mission mode");
            live.EmergencyStopped=true;
            Expect(!CanDiscardIdleAnchor(live,helm,vessel),"An emergency hold was discarded");
            live.EmergencyStopped=false;
            live.Recorder=new();
            PollInactiveOwner(live,helm,vessel,false);
            Expect(live.Recorder.IncidentAt==Timing.TotalTime,"The unexpected suspension did not preserve the incident");
            helm.SetDestinationLevelEnd();
            helm.PosToMaintain=null;
            var posts=new HelmOwnership<Steering>();
            Expect(!posts.Grant(helm,helm,false,true,1),"Repeated native update on the stopped owner released an emergency");
            Expect(!posts.Grant(null,other,false,true,2),"Unattended post acquired a stopped vessel");
            Expect(posts.Grant(helm,other,true,true,3),"Explicit transfer after recovery was rejected");
            var stopped=new Context{EmergencyStopped=true,Owner=helm};
            vessel.Grounded=true;
            Expect(!CanTakeControl(stopped,vessel,true,false) && !CanTakeControl(stopped,vessel,false,false),
                "A mission or analysis at another post must not release a grounded stop");
            Expect(CanTakeControl(stopped,vessel,false,true),"A manual stop must always be possible");
            var hold=new Context{EmergencyStopped=true,Owner=helm};
            Expect(ClaimPost(hold,helm,vessel,false,true) && hold.EmergencyStopped,
                "A local manual hold cleared the grounding interlock");
            Expect(!ClaimPost(hold,helm,vessel,true,false) && !ClaimPost(hold,helm,vessel,false,false),
                "Manual hold enabled direct or mission mode while still grounded");
            vessel.Grounded=false;
            Expect(ClaimPost(hold,helm,vessel,false,false) && !hold.EmergencyStopped,
                "An explicit new order after refloating could not release the grounding interlock");
            Expect(CanTakeControl(stopped,vessel,false,false),"Explicit restart after refloating was refused");
            foreach(var operatorAtHelm in new Character?[]{null,new(),new()})
            {
                helm.user=operatorAtHelm;
                Expect(!CanRefreshSelector(stopped,helm),"Changing operator released a stale native emergency order");
            }
            helm.user=new(){IsBot=true};
            Expect(!CanRefreshSelector(stopped,helm),"A former pilot cannot release an emergency hold");
            helm.user.SelectedItem=helm.Item;
            Expect(CanRefreshSelector(stopped,helm) && posts.Grant(helm,helm,false,true,4,bot:true),
                "The active pilot bot lost authority over its own helm");
            other.user=new(){IsBot=true,SelectedItem=other.Item};
            Expect(!CanRefreshSelector(stopped,other) && !posts.Grant(helm,other,false,true,4,bot:true),
                "A bot at a standby post could replace the emergency owner through a native refresh");
            other.user=null;
            helm.user=null;

            var model=new PhysicsModel{Mass=1000,HorizontalForce=1000,TotalHullVolume=100000,
                BallastVolume=14000,PumpFlowPerSecond=4000};
            var safe=new PhysicsSnapshot(model with {FixedWaterVolume=1000},new(default,default,7000));
            var sinking=new PhysicsSnapshot(model with {FixedWaterVolume=9000},new(default,new(0,-1),9000));
            var c=new Context{Return=new()};
            var home=c.Return;
            c.Director.Decide(NavigationOrder.Carrier,false,false,PropulsionState.Ready,false);
            helm.HasPower=false;
            PollInactiveOwner(c,helm,vessel,true);
            PollInactiveOwner(c,helm,vessel,true);
            Expect(!CanRefreshSelector(c,helm) && !CanRefreshSelector(c,other),
                "Neither the powerless owner nor a powered standby selector may replace the order");
            Expect(c.PowerHold && c.Suspensions==1 && c.Return==home && !c.Descent.Confirmed &&
                c.Director.Phase==NavigationPhase.PowerRecovery,"An outage alone must preserve the order once");
            PollInactiveOwner(c,helm,vessel,false);
            Expect(c.PowerHold && c.Return==home && c.Resets==0 && c.Director.Order==NavigationOrder.Carrier,
                "A missing selector during a brownout discarded the carrier return");
            helm.HasPower=true;
            Expect(c.Director.Decide(c.Director.Order,false,false,PropulsionState.Ready,false,c.Descent.Confirmed)
                ==NavigationPhase.Carrier,"Ordinary power recovery cannot require an operator resume");
            c.Owner=helm;c.MissionMode=false;
            helm.MaintainPos=true;
            PollInactiveOwner(c,helm,vessel,false);
            Expect(c.PowerHold && c.Suspensions==1 && c.Return==home,
                "Power arrived one frame before the selector and lost the protected order");
            helm.SetDestinationLevelStart();
            Expect(TryReadOrder(c,helm,vessel,out bool mission) && !mission && c.Return==home &&
                c.Resets==0 && helm.LevelEndSelected && !helm.LevelStartSelected && helm.unsentChanges,
                "Stale native mission selector overwrote the carrier order during power recovery");
            c.PowerHold=false;
            Expect(TryReadOrder(c,helm,vessel,out mission) && !mission && c.Return==home && c.Resets==0,
                "The carrier order survived only the first frame after power returned");
            helm.SetDestinationLevelStart();
            Expect(TryReadOrder(c,helm,vessel,out mission) && mission && c.Return==null && c.Resets==1,
                "A later ordinary selector change failed to replace the recovered order");
            Expect(c.Output.Clears==1,"An old wire command survived a change of destination");
            var crew=new Context{Owner=helm,PowerHold=true,Suspended=true,MissionMode=true};
            crew.Missions.CrewWaiting=true;
            helm.SetDestinationLevelEnd();
            Expect(TryReadOrder(crew,helm,vessel,out mission) && mission && !helm.MaintainPos && helm.LevelStartSelected,
                "Stale departure selector forced a recovering mission into native hold");
            crew.Missions.CrewWaiting=false;
            Expect(AcceptProtectedOrder(crew,false) && TryReadOrder(crew,helm,vessel,out mission) &&
                !mission && helm.LevelEndSelected && !helm.LevelStartSelected,
                "An accepted direct passage during recovery was mistaken for a replay");
#if SERVER
            PrototypeNetwork.Pending=post=>AcceptProtectedOrder(crew,post.LevelStartSelected);
            helm.SetDestinationLevelStart();
            Expect(TryReadOrder(crew,helm,vessel,out mission) && mission && crew.MissionMode==true &&
                helm.LevelStartSelected && !helm.LevelEndSelected,
                "The old selector overwrote the newly paired request before the first server publication");
            PrototypeNetwork.Pending=null;
#endif

            c=new Context{Return=home};
            for(int i=0;i<12;i++)c.Descent.Observe(sinking,.2f,true,true);
            for(int i=0;i<12;i++)c.Descent.Observe(safe,.2f,false,true);
            Expect(c.Descent.Confirmed && c.Descent.Ready,"Expected confirmed and stabilised flood hold");
            c.Director.Decide(NavigationOrder.Carrier,false,false,PropulsionState.Ready,false,true);
            helm.HasPower=false;
            PollInactiveOwner(c,helm,vessel,true);
            Expect(c.Descent.Confirmed && !c.Descent.Ready,"An interrupted observation must revoke only the resume offer");
            var recoveryHelm=new Steering(vessel){MaintainPos=true};
            var recovery=new Context{Owner=recoveryHelm,Suspended=true};
            for(int i=0;i<12;i++)recovery.Descent.Observe(sinking,.2f,true,true);
            Expect(CanRearmDescent(recovery,recoveryHelm) && !CanRearmDescent(recovery,other),
                "Only the previous post can re-arm a suspended native hold");
            recoveryHelm.AutoPilot=false;recoveryHelm.navigateTactically=true;
            Expect(CanRearmDescent(recovery,recoveryHelm),"A leftover tactical flag blocked manual recovery");
            recovery.Owner=null;
            Expect(CanRearmDescent(recovery,other) && recovery.Descent.Confirmed,
                "A replacement helm can re-arm stabilization without releasing the emergency");
            recovery.Suspended=false;
            Expect(!CanRearmDescent(recovery,other),"An active descent accepted a replacement route");
            helm.HasPower=true;
            helm.MaintainPos=true;
            PollInactiveOwner(c,helm,vessel,false);
            Expect(c.Descent.Confirmed && c.Return==home && c.Resets==0,
                "A passive native hold after restoration cancelled the confirmed pause or its destination");
            c.Owner=helm;c.MissionMode=false;
            c.PowerHold=false;
            helm.SetDestinationLevelStart();
            Expect(TryReadOrder(c,helm,vessel,out mission) && !mission && c.Return==home && c.Resets==0 &&
                c.Descent.Confirmed && helm.LevelEndSelected && !helm.LevelStartSelected,
                "Stale native mission selector discarded the carrier while a descent was confirmed");
            Expect(!CanRefreshSelector(c,other) && posts.Grant(helm,helm,false,false,5,c.Descent.Confirmed) &&
                !posts.Grant(null,other,false,false,5,c.Descent.Confirmed) &&
                posts.Grant(null,other,true,false,6,c.Descent.Confirmed),
                "The owner must keep stabilising until explicit takeover, even if its item disappears");
            for(int i=0;i<12;i++)c.Descent.Observe(safe,.2f,false,true);
            Expect(c.Descent.Confirmed && c.Descent.Ready && c.Director.Decide(NavigationOrder.Carrier,
                false,false,PropulsionState.Ready,false,c.Descent.Confirmed)==NavigationPhase.DescentHold,
                "Stabilisation after power return cannot release a confirmed pause");
            helm.AutoPilot=false;
            helm.MaintainPos=false;
            PollInactiveOwner(c,helm,vessel,false);
            Expect(c.Descent.Confirmed && c.Return==home,"Switching to manual steering erased a confirmed pause");
            helm.AutoPilot=true;
            c.Return=null;
            Expect(AcceptProtectedOrder(c,true) && TryReadOrder(c,helm,vessel,out mission) && mission &&
                helm.LevelStartSelected && c.Descent.Confirmed,
                "An approved mission must replace the saved destination without releasing a confirmed pause");
            helm.AutoPilot=false;
            var manual=new Context{Return=home};
            PollInactiveOwner(manual,helm,vessel,false);
            Expect(manual.Return==null && manual.Resets==1 && manual.Suspended,
                "Direct steering outside emergency hold did not release an ordinary carrier return");
            if(failures.Count>0)
            {
                Console.Error.WriteLine(string.Join(Environment.NewLine,failures));
                Environment.Exit(1);
            }
        }
    }
}
