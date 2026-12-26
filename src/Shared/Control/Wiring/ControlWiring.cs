using Barotrauma;
using Barotrauma.Items.Components;
namespace EnhancedAutopilot.Prototype;

// Keep verified identity paths separate from downstream actuators whose response has to be measured.
internal static partial class ControlWiring
{
    private sealed class Route
    {
        internal Connection[] Endpoints=[], Candidates=[], Live=[], Blocked=[];
        internal readonly HashSet<Connection> Nonstandard=new();
        internal readonly HashSet<Connection> Reachable=new();
        internal HashSet<Connection>? ExpiredOutputs;
        internal string Unsupported="", Status="";
        internal double CheckedAt;
        internal readonly List<Func<bool>> Structure=new(), Gates=new(), AuxiliaryGates=new();
        internal List<Func<bool>>? DriveRelays;
        internal readonly List<string> Issues=new();
        internal HashSet<Steering>? VectorReceivers;
        internal Steering? DepthController;
    }
    private sealed class Map
    {
        internal readonly Dictionary<string,Route> Routes=new();
        internal string Problem="",Detail="";
        internal int Rebuilds, TopologyRevision, SignalRevision, DriveRevision, DepthRevision;
        internal double SurveyAt;
    }
    private static readonly Dictionary<Steering,Map> Maps=new();
    private static Map MapFor(Steering helm)
    {if(!Maps.TryGetValue(helm,out var map))Maps[helm]=map=new();return map;}
    internal static void Reset()=>Maps.Clear();
    // Diagnostics only inspect the existing survey, even if a refresh would otherwise be due.
    internal static (string Status,Connection[] Candidates,Connection[] Live,Connection[] Blocked,double At)? Inspect(Steering helm,string output)
    {
        if(!Maps.TryGetValue(helm,out var map) || !map.Routes.TryGetValue(output,out var route))return null;
        return (route.Status,route.Candidates,route.Live,route.Blocked,route.CheckedAt);
    }
    internal static void Survey(Steering helm)
    {
        var map=MapFor(helm);if(Timing.TotalTime<map.SurveyAt)return;map.SurveyAt=Timing.TotalTime+.5;
        Recipients(helm,"velocity_x_out",out _);Recipients(helm,"velocity_y_out",out _);
        foreach(var old in Maps.Keys.Where(h=>h.Item.Removed).ToArray())Maps.Remove(old);
    }
    internal static void Report(Steering helm,string problem,string detail)
    {var map=MapFor(helm);map.Problem=problem;map.Detail=detail;}
    internal static string Problem(Steering helm)=>Maps.TryGetValue(helm,out var map)?map.Problem:"";
    internal static string Detail(Steering helm)=>Maps.TryGetValue(helm,out var map)?map.Detail:"";
    internal static int Rebuilds(Steering helm)=>MapFor(helm).Rebuilds;
    internal static int SignalRevision(Steering helm)=>MapFor(helm).SignalRevision;
    internal static int DriveRevision(Steering helm)=>MapFor(helm).DriveRevision;
    // Keep the original relay predicates across subsequent route rebuilds.
    // The monotonic revision alone cannot identify the return of a selector.
    internal static IReadOnlyList<Func<bool>> DriveRelays(Steering helm)=>
        GetRoute(helm,ControlPaths.Drive).DriveRelays ?? (IReadOnlyList<Func<bool>>)Array.Empty<Func<bool>>();
    internal static int DepthRevision(Steering helm)=>MapFor(helm).DepthRevision;
    internal static bool DriveSignalExpired(Steering helm,Connection pin)=>
        GetRoute(helm,ControlPaths.Drive).ExpiredOutputs?.Contains(pin)==true;
    internal static int TopologyRevision(Steering helm)=>MapFor(helm).TopologyRevision;
    internal static void Recheck(Steering helm)=>MapFor(helm).Routes.Clear();
    internal static string FirstIssue(Steering helm,string output)
        =>MapFor(helm).Routes.TryGetValue(output,out var route)?route.Issues.FirstOrDefault()??"":"";
    internal static string AnalysisIssues(Steering helm)
        =>string.Join("\n",MapFor(helm).Routes.Values.SelectMany(route=>route.Issues).Distinct());
    internal static string Unsupported(Steering helm,string output)
        =>MapFor(helm).Routes.TryGetValue(output,out var route)?route.Unsupported:"";

    private static Route GetRoute(Steering helm,string output,bool refresh=false)
    {
        var map=MapFor(helm);
        bool auxiliaryOnly=false;
        if(map.Routes.TryGetValue(output,out var route))
        {
            if(!refresh && route.CheckedAt==Timing.TotalTime)return route;
            route.CheckedAt=Timing.TotalTime;
            if(route.Structure.All(check=>check()))
            {
                if(route.Gates.All(check=>check()))
                {
                    if(route.AuxiliaryGates.All(check=>check()))return route;
                    auxiliaryOnly=true;
                }
            }
            else map.TopologyRevision++;
        }
        route=Build(helm,output);route.CheckedAt=Timing.TotalTime;map.Routes[output]=route;map.Rebuilds++;
        if(!auxiliaryOnly)
        {
            map.SignalRevision++;
            if(output==ControlPaths.Drive)map.DriveRevision++;
            if(output==ControlPaths.Depth)map.DepthRevision++;
        }
        return route;
    }
    internal static string LastRouteStatus(Steering helm,string output)=>GetRoute(helm,output).Status;
    internal static Steering? DepthController(Steering helm)=>GetRoute(helm,ControlPaths.Depth).DepthController;
    // A second steering component may apply its own neutral and speed feedback.
    // Report the observed wiring separately. It is not a measured actuator path.
    internal static IEnumerable<(Steering Controller,Connection Pump)> SecondaryBallast(Steering helm)
    {
        if(GetRoute(helm,ControlPaths.Depth).VectorReceivers is not {} receivers)yield break;
        foreach(var receiver in receivers)
        {
            var item=receiver.Item;
            if(item.Removed || item.Submarine==null || item.Submarine!=helm.Item.Submarine ||
               item.connections is not {} pins || !pins.TryGetValue(ControlPaths.Depth,out var output))continue;
            foreach(var input in output.Recipients)
                if(!input.IsOutput && !input.IsPower && input.Name=="set_targetlevel" &&
                   input.Item.Submarine==item.Submarine && !input.Item.Removed && input.Item.GetComponent<Pump>()!=null)
                    yield return (receiver,input);
        }
    }
    internal static Connection[] PotentialRecipients(Steering helm,string output)=>GetRoute(helm,output).Candidates;
    // Reachable includes transformed signals. A disconnected backup is still
    // part of the wiring fingerprint, but cannot take part in a live trial.
    internal static Connection[] LiveRecipients(Steering helm,string output)=>GetRoute(helm,output).Live;
    internal static bool HasNonstandard(Steering helm,string output,Connection pin)=>
        GetRoute(helm,output).Nonstandard.Contains(pin);
    internal static bool RotatingMount(Connection pin)=>
        pin.Name=="set_force" && pin.Item.GetComponent<Engine>() is {RotationAffectsThrustDirection:true,
            AllowBackwardsThrust:true,turret:null};
    internal static bool DirectRotatingMount(Steering helm,Connection pin)=>
        RotatingMount(pin) && GetRoute(helm,ControlPaths.Drive).Endpoints.Contains(pin);
    internal static bool Serviceable(Connection pin)
    {
        if(pin.Item.Removed || !(pin.Item.Condition>0))return false;
        // A demand-fed actuator may be cold until the first command.
        // Never exclude a device just because it has no voltage at rest.
        return pin.Name switch
        {
            "set_force"=>pin.Item.GetComponent<Engine>() is {IsActive:true,MaxForce:>0},
            "set_targetlevel" or "set_speed"=>pin.Item.CurrentHull!=null &&
                pin.Item.GetComponent<Pump>() is {IsActive:true,Disabled:false,Hijacked:false,MaxFlow:>0},
            _=>false
        };
    }
    internal static Connection[] TemporarilyUnavailableRecipients(Steering helm,string output)=>GetRoute(helm,output).Blocked;
    internal static bool CanReach(Steering helm,string output,IEnumerable<Connection> inputs)
    {
        var reachable=GetRoute(helm,output).Reachable;
        return inputs.All(reachable.Contains);
    }
    // A reconnect is safe for already measured actuators. A new endpoint
    // must not silently inherit another receiver's response curve.
    internal static bool HasNewActuator(Steering helm,HashSet<Submarine> owned,HashSet<Item> measured)
    {
        bool Extra(Connection[] candidates)
        {
            foreach(var pin in candidates)
                if(owned.Contains(pin.Item.Submarine) && !measured.Contains(pin.Item) &&
                    Serviceable(pin))return true;
            return false;
        }
        return Extra(LiveRecipients(helm,"velocity_x_out")) || Extra(LiveRecipients(helm,"velocity_y_out"));
    }

    internal static bool NeedsCalibration(Steering helm,string output,HashSet<Submarine> owned)
        =>GetRoute(helm,output).Nonstandard.Any(pin=>owned.Contains(pin.Item.Submarine) && Serviceable(pin));

    // Built on demand during calibration, independently of the live actuator route.
    private sealed class CalibrationGraph(HashSet<Submarine> owned,Route? live=null,bool selectors=false)
    {
        private readonly Dictionary<Connection,List<Connection>> internalSources=new(),downstream=new(),upstream=new();
        private readonly HashSet<CircuitBox> indexed=new();
        internal IEnumerable<Connection> Sources(Connection pin)
        {
            // A live direct path can share a motor with an expired correction.
            // Retain the physical branch for saved profiles only.
            if(live?.ExpiredOutputs?.Contains(pin)==true)return [];
            var item=pin.Item;
            if(item.GetComponent<CircuitBox>() is {} box && indexed.Add(box))
                foreach(var wire in box.Wires)
                {
                    if(!internalSources.TryGetValue(wire.To.Connection,out var drivers))
                        internalSources[wire.To.Connection]=drivers=new();
                    drivers.Add(wire.From.Connection);
                }
            if(internalSources.TryGetValue(pin,out var inside))return inside;
            if(!pin.IsOutput)return pin.Recipients.Where(p=>p.IsOutput && (selectors || owned.Contains(p.Item.Submarine)));
            if(item.connections==null || item.GetComponent<CircuitBox>()!=null || item.GetComponent<Steering>()!=null ||
                item.GetComponent<Door>()!=null || item.GetComponent<Pump>()!=null || item.GetComponent<Engine>()!=null ||
                item.GetComponent<WaterDetector>()!=null)return [];
            if(item.GetComponent<RelayComponent>() is {} relay)
            {
                if(live!=null && (!relay.IsOn || item.Condition<=0))return [];
                return item.connections.Values.Where(p=>!p.IsOutput && (p.Name.Replace("signal_in","signal_out")==pin.Name ||
                    selectors && p.Name is "set_state" or "toggle"));
            }
            return item.connections.Values.Where(p=>!p.IsOutput);
        }
        internal HashSet<Connection> Trace(IEnumerable<Connection> start,bool reverse,Connection? except=null)
        {
            var seen=new HashSet<Connection>();
            var pending=new Stack<Connection>(start);
            while(pending.TryPop(out var pin))
            {
                if(pin==except || !seen.Add(pin))continue;
                if(reverse && !upstream.ContainsKey(pin))
                {
                    var sources=upstream[pin]=Sources(pin).Where(p=>!p.IsPower && !p.Item.Removed).ToList();
                    foreach(var source in sources)
                    {
                        if(!downstream.TryGetValue(source,out var ports))downstream[source]=ports=new();
                        ports.Add(pin);
                    }
                }
                if((reverse?upstream:downstream).TryGetValue(pin,out var next))
                    foreach(var other in next)pending.Push(other);
            }
            return seen;
        }
    }

    // A speed feedback loop may subtract, limit or otherwise transform the
    // requested drive. Reachability only selects candidates for measurement.
    internal static HashSet<Engine> FeedbackEngines(Steering helm,HashSet<Submarine> owned,bool liveOnly=true)
    {
        var result=new HashSet<Engine>();
        if(helm.Item.connections==null || !helm.Item.connections.TryGetValue("velocity_x_out",out var command) ||
            !helm.Item.connections.TryGetValue("current_velocity_x",out var speed))return result;
        var route=GetRoute(helm,"velocity_x_out");
        var graph=new CalibrationGraph(owned,liveOnly?route:null);
        foreach(var force in liveOnly?route.Live:route.Candidates)
        {
            if(force.Name!="set_force" || force.Item.Removed || !owned.Contains(force.Item.Submarine) ||
                force.Item.GetComponent<Engine>() is not {} engine)continue;
            var branch=graph.Trace([force],true);
            if(branch.Contains(command) && branch.Contains(speed))result.Add(engine);
        }
        return result;
    }

    // This proves the shape of the signal path only. Calibration still needs
    // to confirm the actual gain, direction and neutral response of each engine.
    internal static HashSet<Engine> SpeedRegulatedEngines(Steering helm,HashSet<Submarine> owned)
    {
        var result=new HashSet<Engine>();
        const string output="velocity_x_out";
        if(helm.Item.connections==null || !helm.Item.connections.TryGetValue(output,out var command) ||
            !helm.Item.connections.TryGetValue("current_velocity_x",out var speed))return result;
        var graph=new CalibrationGraph(owned);
        foreach(var force in PotentialRecipients(helm,output))
        {
            if(force.Name!="set_force" || force.Item.Removed || !owned.Contains(force.Item.Submarine) ||
                force.Item.GetComponent<Engine>() is not {} engine)continue;
            var branch=graph.Trace([force],true);
            if(!branch.Contains(command) || !branch.Contains(speed))continue;
            foreach(var product in branch)
            {
                if(!product.IsOutput || product.Name!="signal_out" || product.Item.GetComponent<MultiplyComponent>()==null ||
                    !product.Item.connections.TryGetValue("signal_in1",out var first) ||
                    !product.Item.connections.TryGetValue("signal_in2",out var second))continue;
                var left=graph.Trace([first],true);
                var right=graph.Trace([second],true);
                if(left.Contains(command)==right.Contains(command) || left.Contains(speed)==right.Contains(speed) ||
                    left.Contains(command)==left.Contains(speed))continue;
                // A parallel unscaled control or a separate speed correction
                // cannot be explained by this single multiplier.
                var bypass=graph.Trace([force],true,product);
                if(bypass.Contains(command) || bypass.Contains(speed))continue;
                result.Add(engine);
                break;
            }
        }
        return result;
    }

    // A valve and a speed-controlled pump must share a signal downstream of BOTH
    // the helm command and feedback from this ballast tank.
    internal static Dictionary<Pump,Door[]> ValveControls(Steering helm,HashSet<Submarine> owned)
    {
        var result=new Dictionary<Pump,Door[]>();
        const string output="velocity_y_out";
        if(helm.Item.connections==null || !helm.Item.connections.TryGetValue(output,out var command))return result;
        var pumps=PotentialRecipients(helm,output).Where(p=>p.Name=="set_speed" && !p.Item.Removed &&
            p.Item.CurrentHull!=null && owned.Contains(p.Item.Submarine) && p.Item.GetComponent<Pump>()!=null).ToArray();
        if(pumps.Length==0)return result;
        var graph=new CalibrationGraph(owned);
        foreach(var speed in pumps)
        {
            var hull=speed.Item.CurrentHull!;
            var branch=graph.Trace([speed],true);
            if(!branch.Contains(command))continue;
            var sensors=branch.Where(p=>p.IsOutput && p.Name=="water_%" && p.Item.CurrentHull==hull &&
                p.Item.Submarine==speed.Item.Submarine && p.Item.GetComponent<WaterDetector>()!=null).ToArray();
            if(sensors.Length==0)continue;
            branch.IntersectWith(graph.Trace([command],false));
            branch.IntersectWith(graph.Trace(sensors,false));
            if(branch.Count==0)continue;
            var valves=new List<Door>();
            foreach(var door in Door.DoorList)
            {
                var item=door.Item;
                if(item.Removed || item.Submarine!=speed.Item.Submarine || item.connections==null ||
                    !item.connections.TryGetValue("set_state",out var state))continue;
                if(door.LinkedGap is {} gap ? !gap.linkedTo.Contains(hull) : item.CurrentHull!=hull)continue;
                if(graph.Trace([state],true).Overlaps(branch))valves.Add(door);
            }
            if(valves.Count>0)result[speed.Item.GetComponent<Pump>()!]=valves.OrderBy(d=>d.Item.ID).ToArray();
        }
        return result;
    }

    public static Connection[] Recipients(Steering helm,string output,out string status)
    {
        // A wire can be edited between two explicit snapshots in one game tick.
        // Other queries on this snapshot share its validated graph.
        var route=GetRoute(helm,output,refresh:true);status=route.Status;return route.Endpoints;
    }
    // Crew headsets can share the channel without having a connection panel.
    // Only physical signal outputs participate in the actuator graph and its cache key.
    private static IEnumerable<Connection> RadioOutputs(WifiComponent transmitter)
    {
        foreach(var receiver in transmitter.GetReceiversInRange())
            if(receiver.Item is {Removed:false,connections:{} pins} &&
               pins.TryGetValue("signal_out",out var output) && output.IsOutput && !output.IsPower)
                yield return output;
    }

    private static Route Build(Steering helm,string output)
    {
        var result=new Route();
        if(helm.Item.connections==null||!helm.Item.connections.TryGetValue(output,out var root))
        {
            result.Status="Missing output "+output;
            result.Structure.Add(()=>helm.Item.connections==null||!helm.Item.connections.ContainsKey(output));return result;
        }
        result.Structure.Add(()=>!helm.Item.Removed && helm.Item.connections is {} pins &&
            pins.TryGetValue(output,out var current) && ReferenceEquals(current,root));
        var pending=new Queue<(Connection Pin,Item? Unverified,bool Blocked)>();
        var visited=new HashSet<(Connection Pin,bool Unverified,bool Blocked)>();
        var peers=new Dictionary<Connection,Connection[]>();
        var boxes=new HashSet<CircuitBox>();
        var outgoing=new Dictionary<Connection,List<(Connection Target,bool External)>>();
        var incoming=new Dictionary<Connection,List<Connection>>();
        var silent=new Dictionary<Connection,bool>();
        var endpoints=result.Reachable;
        var blockedEndpoints=new HashSet<Connection>();
        var unknown=new Dictionary<Connection,Item>();
        int relays=0,closed=0,radios=0;
        Connection[] Peers(Connection pin)
        {
            if(peers.TryGetValue(pin,out var cached))return cached;
            peers[pin]=cached=pin.Recipients.ToArray();
            result.Structure.Add(()=>!pin.Item.Removed&&pin.Recipients.SequenceEqual(cached));
            return cached;
        }
        void Index(CircuitBox box)
        {
            if(!boxes.Add(box))return;
            var links=box.Wires.Select(w=>(w.From,w.To)).ToArray();
            result.Structure.Add(()=>!box.Item.Removed&&box.Wires.Select(w=>(w.From,w.To)).SequenceEqual(links));
            foreach(var (from,to) in links)
            {
                if(!outgoing.TryGetValue(from.Connection,out var next))outgoing[from.Connection]=next=new();
                next.Add((to.Connection,to is CircuitBoxOutputConnection));
                if(!incoming.TryGetValue(to.Connection,out var drivers))incoming[to.Connection]=drivers=new();
                drivers.Add(from.Connection);
            }
        }
        // Preserve each predecessor, even at a merge or behind a closed relay.
        // This graph exists only while rebuilding the survey.
        var parents=new Dictionary<Connection,List<Connection>>();
        var selectors=new List<(Connection Pin,Func<bool> Unchanged)>();
        var controls=new HashSet<Connection>();
        void DependsOn(Connection pin,Connection source)
        {
            if(!parents.TryGetValue(pin,out var prior))parents[pin]=prior=new();
            prior.Add(source);
        }
        void Visit(Connection from,Connection pin,Item? unverified,bool blocked)
        {
            if(pin.IsPower || pin.Item.Removed)return;
            DependsOn(pin,from);
            if(visited.Add((pin,unverified!=null,blocked)))pending.Enqueue((pin,unverified,blocked));
        }
        // Check the source both when it competes with a direct route and when
        // traversing that source itself. An adder can still emit a cached value
        // briefly after its other input's relay closes.
        var equivalent=new Dictionary<Connection,bool>();
        var isolated=new Dictionary<Connection,bool>();
        bool CannotEmit(Connection source)
        {
            if(silent.TryGetValue(source,out bool cached))return cached;
            bool Watch(Func<bool> test)
            {
                bool value=test();
                selectors.Add((source,()=>test()==value));
                return value;
            }
            if(source.Item.GetComponent<RelayComponent>()!=null)
                return silent[source]=Watch(()=>RelayOutputClosed(source));
            if(source.Name!="signal_out" || source.Item.GetComponent<ArithmeticComponent>() is not {} arithmetic)
                return silent[source]=false;
            bool blocked=false;
            for(int i=0;i<2;i++)
            {
                int index=i;
                if(!source.Item.connections.TryGetValue(i==0?"signal_in1":"signal_in2",out var input))continue;
                var drivers=incoming.TryGetValue(input,out var inside)
                    ?inside.ToArray():Peers(input).Where(p=>p.IsOutput).ToArray();
                // Silence must be proved through every transparent hop. The
                // arithmetic input can retain its value after the gate closes.
                bool isolatedInput=drivers.Length>0;
                foreach(var driver in drivers)isolatedInput&=KnownSources(source,driver,requireSilence:true);
                if(!isolatedInput)continue;
                blocked|=Watch(()=>arithmetic.timeSinceReceived[index]>arithmetic.TimeFrame);
            }
            if(blocked)(result.ExpiredOutputs??=new()).Add(source);
            return silent[source]=blocked;
        }
        // A parallel wire is not necessarily a second command. Trace each
        // competitor back through transparent pins only. A different sender,
        // a transformation or an unresolved loop still requires measurement.
        // These checks run while building the route, not on every helm tick.
        bool KnownSources(Connection target,Connection source,bool requireSilence)
        {
            // A second source may affect several consumers even if its own
            // signal path was already checked for a different destination.
            DependsOn(target,source);
            var memo=requireSilence?isolated:equivalent;
            if(memo.TryGetValue(source,out bool cached))return cached;
            // A failed proof still has to discover the other selectors. A
            // change on any of them can invalidate a measured response even
            // when the signal remains nonstandard. Cache each subtree separately.
            int failures=0;
            var pendingSources=new Stack<(Connection Pin,int? Start)>();
            var visiting=new HashSet<Connection>();
            pendingSources.Push((source,null));
            while(pendingSources.TryPop(out var frame))
            {
                var (pin,start)=frame;
                if(start.HasValue)
                {
                    // A shared upstream segment can be visited by both
                    // halves of a split path. Only an active ancestor loops.
                    visiting.Remove(pin);
                    memo[pin]=failures==start.Value;
                    continue;
                }
                if(pin==root)
                {
                    if(requireSilence)failures++;
                    continue;
                }
                // During the silence proof, an opaque transform is an unknown
                // source. Never recurse into another arithmetic input or loop.
                if((!requireSilence || pin.Item.GetComponent<RelayComponent>()!=null) && CannotEmit(pin))continue;
                if(memo.TryGetValue(pin,out bool known))
                {
                    if(!known)failures++;
                    continue;
                }
                if(!visiting.Add(pin)){failures++;continue;}
                pendingSources.Push((pin,failures));
                var item=pin.Item;
                Connection input;
                if(item.GetComponent<RelayComponent>()!=null && RelaySignal(pin) &&
                    item.connections.TryGetValue(pin.Name.Replace("signal_out","signal_in"),out var relayInput))
                    input=relayInput;
                else if(item.GetComponent<CircuitBox>() is {} box)
                {
                    Index(box);
                    input=pin;
                    if(!incoming.ContainsKey(pin) && !box.Inputs.Any(p=>p.Connection==pin))
                    {failures++;continue;}
                }
                else {failures++;continue;}
                int count=pendingSources.Count;
                void Push(Connection next)
                {
                    DependsOn(pin,next);
                    pendingSources.Push((next,null));
                }
                if(incoming.TryGetValue(input,out var internalPins))
                {
                    foreach(var next in internalPins)Push(next);
                }
                else foreach(var next in Peers(input))
                    if(next.IsOutput && !next.IsPower)Push(next);
                if(pendingSources.Count==count)failures++;
            }
            return memo[source]=failures==0;
        }
        Item? CheckDrivers(Connection target,Connection from,IEnumerable<Connection> sources,Item? prior)
        {
            Item? cause=prior;
            foreach(var source in sources)
                if(source!=from && !KnownSources(target,source,requireSilence:false))cause??=source.Item;
            if(cause==prior)return prior;
            result.Issues.Add($"Multiple active signal sources at {target.Item.ID}/{target.Name}");
            return cause;
        }
        void FollowExternal(Connection port,Item? prior,bool blocked)
        {
            foreach(var target in Peers(port))
            {
                if(target.IsPower||target.IsOutput)continue;
                Visit(port,target,blocked?prior:CheckDrivers(target,port,Peers(target).Where(p=>p.IsOutput),prior),blocked);
            }
        }
        void FollowInternal(Connection pin,Item? prior,bool blocked)
        {
            if(!outgoing.TryGetValue(pin,out var next))return;
            foreach(var (target,external) in next)
            {
                var cause=blocked?prior:CheckDrivers(target,pin,incoming[target],prior);
                if(external)
                {
                    DependsOn(target,pin);
                    FollowExternal(target,cause,blocked);
                }
                else Visit(pin,target,cause,blocked);
            }
        }
        void Follow(Connection from,Connection outputPin,Item? prior,bool blocked)
        {
            if(!blocked && outputPin.Name=="signal_out" && outputPin.Item.GetComponent<ArithmeticComponent>()!=null)
                blocked=CannotEmit(outputPin);
            if(from!=outputPin)DependsOn(outputPin,from);
            FollowExternal(outputPin,prior,blocked);FollowInternal(outputPin,prior,blocked);
        }

        Follow(root,root,null,false);
        while(pending.TryDequeue(out var entry))
        {
            var (pin,cause,blocked)=entry;
            var item=pin.Item;
            if(!blocked && output==ControlPaths.Depth && pin.Name=="velocity_in" && item!=helm.Item &&
                item.GetComponent<Steering>() is {} receiverHelm)
                (result.VectorReceivers??=[]).Add(receiverHelm);
            if(item.GetComponent<CircuitBox>() is {} box && box.Inputs.Any(input=>input.Connection==pin))
            {
                Index(box);
                if(!outgoing.ContainsKey(pin))result.Issues.Add($"Circuit Box #{item.ID}/{pin.Name}: input not wired");
                FollowInternal(pin,cause,blocked);continue;
            }
            var relay=item.GetComponent<RelayComponent>();
            string? port=pin.Name switch
            {"signal_in"=>"signal_out","signal_in1"=>"signal_out1","signal_in2"=>"signal_out2",
             "signal_in3"=>"signal_out3","signal_in4"=>"signal_out4","signal_in5"=>"signal_out5",_=>null};
            if(relay!=null&&port!=null)
            {
                bool open=item.Condition>0&&relay.IsOn;
                item.connections.TryGetValue(port,out var next);
                selectors.Add((next??pin,()=>!item.Removed&&(item.Condition>0&&relay.IsOn)==open));
                if(!open){closed++;result.Issues.Add($"Relay {item.ID} closed/broken at {pin.Name}");}
                else relays++;
                // Keep downstream candidates behind a closed relay, but stop
                // the reverse dependency walk at that relay's output. Only
                // reopening it can make upstream changes affect this path.
                if(next!=null)Follow(open?pin:next,next,cause,blocked||!open);
                continue;
            }
            var wifi=item.GetComponent<WifiComponent>();
            if(wifi!=null&&pin.Name=="signal_in")
            {
                // A data input can feed displays alone. Its upstream selector
                // matters only if a receiver reaches a control. A change of
                // receivers can introduce new controls and must be checked.
                var receivers=RadioOutputs(wifi).ToArray();
                result.Gates.Add(()=>!wifi.Item.Removed&&RadioOutputs(wifi).SequenceEqual(receivers));
                radios++;if(receivers.Length==0)result.Issues.Add($"WiFi {item.ID}: no eligible receiver");
                foreach(var next in receivers)Follow(pin,next,cause,blocked);
                continue;
            }
            // Control pins (including valve state, radio configuration and
            // relay enable) matter even when they have no outgoing signal.
            if(relay!=null || wifi!=null || item.GetComponent<Door>()!=null ||
                item.GetComponent<Steering>()!=null)controls.Add(pin);
            if(item.GetComponent<Engine>()!=null||item.GetComponent<Pump>()!=null)
            {
                controls.Add(pin);
                if(pin.Name is "set_force" or "set_targetlevel" or "set_speed")
                {
                    if(blocked){blockedEndpoints.Add(pin);continue;}
                    endpoints.Add(pin);
                    if(cause!=null)unknown.TryAdd(pin,cause);
                }
                continue;
            }
            // An unmodelled component may transform, delay or mix inputs. Follow
            // signal outputs for reachability only. A side display cannot taint an independent drive.
            if(item==helm.Item||item.GetComponent<Steering>()!=null||item.connections==null)continue;
            foreach(var next in item.connections.Values)
                if(next.IsOutput&&!next.IsPower)Follow(pin,next,cause??item,blocked);
        }
        // A hidden signal converter can be the sole source of all target
        // levels. Its wiring admits a trial, never a native/direct path.
        // Do not cross a second manually operated helm or a vessel boundary.
        if(output==ControlPaths.Depth && endpoints.Count==0 && blockedEndpoints.Count==0 &&
            result.VectorReceivers is {Count:1} converters)
        {
            var controller=converters.First();
            var item=controller.Item;
            if(item.NonInteractable && item.Submarine==helm.Item.Submarine &&
                item.connections.TryGetValue("velocity_in",out var vector) &&
                Peers(vector).Count(p=>p.IsOutput)==1 &&
                item.connections.TryGetValue(ControlPaths.Depth,out var levels) &&
                item.connections.TryGetValue(ControlPaths.Drive,out var thrust) && Peers(thrust).Length==0)
            {
                var targets=Peers(levels);
                if(targets.Length>0 && targets.All(p=>!p.IsOutput && !p.IsPower && p.Name=="set_targetlevel" &&
                    p.Item.Submarine==item.Submarine && p.Item.GetComponent<Pump>()!=null &&
                    Peers(p).Count(s=>s.IsOutput)==1 &&
                    (!p.Item.connections.TryGetValue("set_speed",out var other) || Peers(other).Length==0)))
                {
                    result.DepthController=controller;
                    result.Structure.Add(()=>item.NonInteractable && item.Submarine==helm.Item.Submarine);
                    foreach(var pin in targets){endpoints.Add(pin);unknown[pin]=item;}
                }
            }
        }
        // Refresh diagnostics on any selector change. Only paths that can
        // reach a control need to pause and revalidate the measured profile.
        if(selectors.Count>0)
        {
            var stack=new Stack<Connection>(controls);
            while(stack.TryPop(out var pin))
                if(parents.TryGetValue(pin,out var sources))
                    foreach(var source in sources)if(controls.Add(source))stack.Push(source);
            foreach(var selector in selectors)
            {
                bool relevant=controls.Contains(selector.Pin);
                (relevant?result.Gates:result.AuxiliaryGates).Add(selector.Unchanged);
                if(relevant && output==ControlPaths.Drive && selector.Pin.Item.GetComponent<RelayComponent>()!=null)
                    (result.DriveRelays??=[]).Add(selector.Unchanged);
            }
        }
        bool Standard(Connection pin)
        {
            if(output!="velocity_x_out")return pin.Name=="set_targetlevel" && pin.Item.GetComponent<Pump>()!=null;
            if(pin.Name!="set_force" || pin.Item.GetComponent<Engine>() is not {} drive)return false;
            bool direct=DriveDirection.IsStandard(drive);
            result.Gates.Add(()=>DriveDirection.IsStandard(drive)==direct);
            return direct;
        }
        blockedEndpoints.ExceptWith(endpoints);
        result.Blocked=blockedEndpoints.ToArray();
        result.Live=endpoints.ToArray();
        result.Candidates=result.Blocked.Length==0?result.Live:result.Live.Concat(result.Blocked).ToArray();
        result.Endpoints=endpoints.Where(pin=>!unknown.ContainsKey(pin)).ToArray();
        foreach(var pin in endpoints)
            if(unknown.ContainsKey(pin)||!Standard(pin))result.Nonstandard.Add(pin);
        foreach(var (pin,cause) in unknown)
            result.Issues.Add($"Unverified control path via {cause.ID}:{cause.Prefab.Identifier} to {pin.Item.ID}/{pin.Name}");
        result.Unsupported=string.Join(", ",unknown.Values.Select(i=>i.Name.Replace('(','[').Replace(')',']')).Distinct().Take(3));
        result.Status=$"endpoints={result.Endpoints.Length}, candidates={result.Candidates.Length}, relays={relays}, closed={closed}, wifi={radios}, circuit boxes={boxes.Count}"+
            (result.Issues.Count==0?"":"; "+string.Join("; ",result.Issues.Take(8)));
        return result;
    }

    private static bool RelaySignal(Connection port) =>
        port.Name is "signal_out" or "signal_out1" or "signal_out2" or "signal_out3" or "signal_out4" or "signal_out5";
    internal static bool RelayOutputClosed(Connection port) =>
        RelaySignal(port) && port.Item.GetComponent<RelayComponent>() is { } relay && (!relay.IsOn || port.Item.Condition <= 0);

}

// Scope a measurement to a particular set of inputs, not merely a list of items.
// An engine can be fed by both controls, and a pump can change input mode.
internal sealed partial class ControlPaths
{
    internal const string Drive="velocity_x_out", Depth="velocity_y_out";
    private readonly Dictionary<Connection,byte> routes=new();
    // Keep the saved direct/nonstandard codes. Only an observed direct wire
    // can change classification solely by rotating through the horizontal.
    private HashSet<Connection>? mounts;
    internal IEnumerable<Connection> Pins=>routes.Keys;
    internal bool Contains(Connection pin)=>routes.ContainsKey(pin);
    internal bool? DepthSource(Connection pin)=>(routes.GetValueOrDefault(pin)&3) switch
    {
        1=>false,
        2=>true,
        _=>null
    };
    internal bool HasDrive=>routes.Any(p=>(p.Value&1)!=0 && p.Key.Name=="set_force");
    internal bool HasDepth=>routes.Any(p=>(p.Value&2)!=0);
    internal bool RequiresTest=>routes.Values.Any(value=>value>3);
    internal bool IsDirect(Connection pin)=>routes.GetValueOrDefault(pin) is 1 or 2;
    internal bool HasDirectPair=>routes.Any(p=>p.Value==1 && p.Key.Name=="set_force") &&
        routes.Any(p=>p.Value==2 && p.Key.Name=="set_targetlevel");
    private bool SameInput(Connection pin,int change,bool directMount)
    {
        // A transformed output and a tilted direct output both have code 5.
        // Require the same signal path even when those codes are equal.
        if((mounts?.Contains(pin)==true)!=directMount)return false;
        return change==0 || change==4 && directMount;
    }
    internal bool Covers(ControlPaths current)
    {
        foreach(var (pin,kind) in current.routes)
            if(!SameInput(pin,routes.GetValueOrDefault(pin)^kind,current.mounts?.Contains(pin)==true))return false;
        return true;
    }

    private static byte Kind(Steering helm,string output,Connection pin,byte code)=>
        (byte)(ControlWiring.HasNonstandard(helm,output,pin)?code|code<<2:code);
    internal static ControlPaths Capture(Steering helm,HashSet<Submarine> owned)
    {
        var result=new ControlPaths();
        void Add(string output,byte code)
        {
            foreach(var pin in ControlWiring.LiveRecipients(helm,output))
                if(owned.Contains(pin.Item.Submarine) && ControlWiring.Serviceable(pin))
                {
                    result.routes[pin]=(byte)(result.routes.GetValueOrDefault(pin)|Kind(helm,output,pin,code));
                    if(code==1 && ControlWiring.DirectRotatingMount(helm,pin))(result.mounts??=[]).Add(pin);
                }
        }
        Add(Drive,1);Add(Depth,2);
        return result;
    }

    // Only reallocate the snapshot on a real change. Validate both membership
    // and cardinality, including loss of one of two inputs to the same pin.
    internal bool Matches(Steering helm,HashSet<Submarine> owned)
    {
        bool Same(string output,byte code)
        {
            int remaining=0;
            foreach(byte route in routes.Values)if((route&code)!=0)remaining++;
            foreach(var pin in ControlWiring.LiveRecipients(helm,output))
            {
                if(!owned.Contains(pin.Item.Submarine) || !ControlWiring.Serviceable(pin))continue;
                int change=(routes.GetValueOrDefault(pin)&(code|code<<2))^Kind(helm,output,pin,code);
                if(code==1 ? !SameInput(pin,change,ControlWiring.DirectRotatingMount(helm,pin)) : change!=0)return false;
                remaining--;
            }
            return remaining==0;
        }
        return Same(Drive,1) && Same(Depth,2);
    }
}
