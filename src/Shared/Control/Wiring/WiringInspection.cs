using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal static partial class ControlWiring
{
    // Export only. Walk back from propulsion inputs on the selected hull.
    // No Route construction, re-checks, signal delivery or state mutations.
    internal sealed class BranchInspection
    {
        internal bool Incomplete;
    }

    internal static IEnumerable<(Connection Target,Connection Source,string Kind)> InspectBranches(Steering helm,BranchInspection scan)
    {
        if(helm.ControlledSub is not {} sub || !AutopilotScope.Allows(helm))yield break;
        var owned=new HashSet<Submarine>{sub};
        if(helm.Item.Submarine is {} station)owned.Add(station);
        var graph=new CalibrationGraph(owned,selectors:true);
        var queue=new Queue<Connection>();
        var seen=new HashSet<Connection>();
        void Enqueue(Connection pin)
        {
            if(!pin.IsPower && !pin.Item.Removed && seen.Add(pin))queue.Enqueue(pin);
        }
        foreach(string axis in new[]{ControlPaths.Drive,ControlPaths.Depth})
            if(Inspect(helm,axis) is {} prior)
                foreach(var pin in prior.Candidates.Concat(prior.Blocked))
                    if(AutopilotScope.SameFleet(sub,pin.Item.Submarine))Enqueue(pin);
        var radios=new List<WifiComponent>();
        foreach(var item in Item.ItemList)
        {
            if(item.Removed || item.Submarine==null || !owned.Contains(item.Submarine) || item.connections==null)continue;
            if(item.GetComponent<WifiComponent>() is {} radio)radios.Add(radio);
            if(item.Submarine!=sub)continue;
            if(item.GetComponent<Engine>()!=null)
            {
                if(item.connections.TryGetValue("set_force",out var force))Enqueue(force);
                if(item.connections.TryGetValue("position_in",out var position))Enqueue(position);
            }
            if(item.GetComponent<Pump>()!=null)
                foreach(var pin in item.connections.Values)
                    if(pin.Name is "set_speed" or "set_targetlevel" or "set_state" or "toggle")Enqueue(pin);
        }
        int visited=0;
        while(queue.TryDequeue(out var target))
        {
            if(visited++>=512){scan.Incomplete=true;yield break;}
            var item=target.Item;
            if(target.IsOutput && item.GetComponent<WifiComponent>() is {} receiver)
            {
                // Same channel is a possible link only. Do not query or
                // modify the live receiver cache, or disclose the channel.
                foreach(var transmitter in radios)
                {
                    if(transmitter==receiver || transmitter.Channel!=receiver.Channel ||
                        !transmitter.Item.connections.TryGetValue("signal_in",out var input) ||
                        input.Recipients.Count==0 && input.CircuitBoxConnections.Count==0)continue;
                    yield return (target,input,"radio?");
                    Enqueue(input);
                }
                continue;
            }
            IEnumerable<Connection> inputs=target.IsOutput && item.GetComponent<Steering>()!=null &&
                item!=helm.Item && item.connections.TryGetValue("velocity_in",out var vector)
                    ? [vector] : graph.Sources(target);
            foreach(var input in inputs)
            {
                if(input.IsPower || input.Item.Removed ||
                    input.Item.Submarine is {} hull && !owned.Contains(hull) && !AutopilotScope.SameFleet(sub,hull))continue;
                string kind=input.Item==item && item.GetComponent<CircuitBox>()==null?"depends":"wire";
                yield return (target,input,kind);
                Enqueue(input);
            }
        }
    }
}
