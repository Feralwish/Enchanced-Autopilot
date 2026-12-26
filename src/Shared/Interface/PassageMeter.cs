using Barotrauma;
using Barotrauma.Items.Components;
using XVector=Microsoft.Xna.Framework.Vector2;
using System.Numerics;
using Context=EnhancedAutopilot.Prototype.PrototypeRuntime.Context;

namespace EnhancedAutopilot.Prototype;

// Observe the active leg. Never ask the path finder to construct a route for an estimate.
internal sealed class PassageMeter
{
    private sealed class StopIdentity {internal readonly uint Id=++sequence;}
    private static uint sequence;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,StopIdentity> identities=new();
    private double next;
    private readonly PassageEstimate estimate=new();
    private int endDistance=-1;
    internal void ResetLeg() => estimate.Reset();
    internal LegReading LastReading => estimate.Read(true);
    private StopInfo[] stops=[];
    private uint revision,catalogue;
    private bool initialized;
    private int? current;
    private static int Distance(XVector from,XVector? to)
    {
        if(to is not {} target)return -1;
        float metres=XVector.Distance(from,target)*Physics.DisplayToRealWorldRatio;
        return float.IsFinite(metres)?(int)Math.Clamp(MathF.Round(metres),0,10000000):-1;
    }

    internal PassageView Read(Steering helm,Submarine sub,Context c,bool mission,bool active)
    {
        var m=c.Missions;
        int? target=mission?m.Current?.Id:null;
        uint version=MissionCatalogue.Revision();
        double now=Timing.TotalTime;
        var level=Level.Loaded!;
        var end=level.EndOutpost?.WorldPosition ?? level.EndExitPosition;
        if(!initialized || now>=next || now<next-1 || m.PlanRevision!=revision || catalogue!=version || current!=target)
        {
            initialized=true;current=target;revision=m.PlanRevision;catalogue=version;next=now+.5;
            var rows=new List<StopInfo>();
            void Add(int id,int difficulty,object instance,string? prefab=null,string? label=null)
            {
                StopState flags=m.ValidStop(id)?StopState.Available:0;
                if(m.IsIncluded(id))flags|=StopState.Included;
                if(m.IsNew(id))flags|=StopState.New;
                if(m.IsPending(id))flags|=StopState.Pending;
                if(target==id)flags|=StopState.Current;
                if(m.IsDelivery(id))flags|=StopState.Delivery;
                rows.Add(new(id,flags,Distance(sub.WorldPosition,m.Marker(id)),Math.Clamp(difficulty,0,255))
                    { Instance=identities.GetOrCreateValue(instance).Id, Prefab=prefab, Label=label });
            }
            int index=0;
            if(GameMain.GameSession is {} session)
                foreach(var entry in session.Missions)
                {
                    Add(index,entry.Difficulty is int d?d:0,entry,entry.Prefab?.Identifier.Value,
                        index>=31 ? entry.Name.Value : null);
                    index++;
                }
            if(m.ExtraBeacon && level.BeaconStation is {} beacon)Add(PassageView.Beacon,0,beacon);
            stops=rows.ToArray();
            endDistance=Distance(sub.WorldPosition,end);
        }
        bool owner=active && c.Owner==helm;
        var extension=owner && !mission?Api.V1.TaskFor(c):null;
        bool waypointReached=extension is {Behavior:"waypoint"} && c.Route.HoldAnchor is {} point &&
            TerminalPresentation.AtAnchor(sub,point);
        bool temporaryHold=extension is {Behavior:"hold"} || waypointReached;
        if(owner)
        {
            bool final=mission && m.AllConfirmed && !m.FinishedHold;
            // The catalogue can move an existing mission to another index or
            // replace it without changing its index. Neither the row nor the
            // translated title is the identity of a voyage leg.
            if(extension!=null)estimate.Bind(3,c);
            else if(mission && !final)
                estimate.Bind(1,(object?)m.ActiveStop.Mission ?? m.ActiveStop.Beacon);
            else if(c.Return is {} home)estimate.Bind(2,home.Carrier);
            else estimate.Bind(0,level);
            bool arrived=waypointReached || mission && !final && target.HasValue &&
                (c.MissionSettled && c.ObjectiveId==target || c.Docking.MissionSecured && c.AtSelectedSite ||
                 m.Current?.AwaitingConfirmation==true);
            bool hold=arrived || temporaryHold || c.EmergencyStopped || c.Suspended || c.PowerHold || c.Descent.Confirmed ||
                mission && (m.FinishedHold || m.WaitingForSelection);
            bool conditional=c.Route.ClearanceGuide!=null;
            if(estimate.Due(now,hold,conditional))
            {
                bool site=mission && !final;
                XVector? destination=site ? m.Current?.PositionWorld : extension?.Destination ?? c.Return?.Carrier.WorldPosition ?? end;
                float left=waypointReached?0:destination is {} goal ? XVector.Distance(sub.WorldPosition,goal)*Physics.DisplayToRealWorldRatio : -1;
                // MissionNodes also contains the final reachable staging point outside a cave.
                // Do not add a fictitious trip through rock to the raw mission marker.
                var path=site ? c.MissionNodes : c.Route.ArrivalNodes;
                Vector2[]? measuredPath=null;
                if(!waypointReached && left>=0 && path is {Length:>0} && !c.Suspended && (!site || c.ObjectiveId==target))
                {
                    var from=GameVector.Num(FarseerPhysics.ConvertUnits.ToSimUnits(sub.WorldPosition));
                    int cursor=Math.Clamp(c.Route.Progress.GeometryIndex,0,path.Length-1);
                    float along=Vector2.Distance(from,path[cursor]);
                    for(int j=cursor+1;j<path.Length;j++)along+=Vector2.Distance(path[j-1],path[j]);
                    if(float.IsFinite(along)){left=along;measuredPath=path;}
                }
                estimate.Sample(now,left,sub.Velocity.Length(),hold,arrived,measuredPath,conditional);
            }
        }
        var reading=estimate.Read(owner);
        var boot=TerminalChecks.State(helm);
        return new(version,revision,mission && m.Single,temporaryHold || mission && m.FinishedHold,reading.Metres,reading.Seconds,reading.Percent,
            active && c.LastPlannerMode is {} mode?(byte)((int)mode+1):(byte)0,stops,endDistance,boot.Ms,boot.Health);
    }
}
