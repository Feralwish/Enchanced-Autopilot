using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal sealed partial class DiagnosticReadout
{
    private static string Device(Item item)
    {
        string prefix=$"{item.ID}:{DiagnosticText.Identifier(item.Prefab.Identifier.Value)}";
        string props="";
        if(item.GetComponent<RelayComponent>() is {} gate)
            props=$" on={gate.IsOn} broken={item.Condition<=0}";
        else if(item.GetComponent<ConnectionSelectorComponent>() is {} selector)
            props=$" selected={selector.SelectedConnection} skipEmpty={selector.SkipEmptyConnections}";
        else if(item.GetComponent<ArithmeticComponent>() is {} math)
            props=$" clamp={N(math.ClampMin)},{N(math.ClampMax)} window={N(math.TimeFrame)}";
        else if(item.GetComponent<DelayComponent>() is {} delay)
            props=$" delay={N(delay.Delay)} reset={delay.ResetWhenSignalReceived} onChange={delay.ResetWhenDifferentSignalReceived}";
        else if(item.GetComponent<FunctionComponent>() is {} function)
            props=$" function={function.Function}";
        else if(item.GetComponent<TrigonometricFunctionComponent>() is {} trig)
            props=$" function={trig.Function} radians={trig.UseRadians}";
        else if(item.GetComponent<Steering>() is {} next)
            props=$" auto={next.AutoPilot} hold={next.MaintainPos} power={next.HasPower}";
        return prefix+props;
    }

    private IEnumerable<string> Circuit()
    {
        if(Vessel==null){yield return "no-linked-vessel";yield break;}
        const int limit=127*2; // The section header occupies the first of 128 rows.
        var scan=new ControlWiring.BranchInspection();
        var edges=ControlWiring.InspectBranches(Helm,scan).Take(limit+1).ToArray();
        var named=new HashSet<Item>();
        string Pin(Connection c)
        {
            string item=named.Add(c.Item)?Device(c.Item):c.Item.ID.ToString();
            return item+"/"+DiagnosticText.Identifier(c.Name);
        }
        yield return $"snapshot={(Authority?"authority":"client")} roots=propulsion edges={Math.Min(edges.Length,limit)} capped={scan.Incomplete || edges.Length>limit} direction=input<-source depends=possible radio?=same-channel";
        foreach(var group in edges.Take(limit).Chunk(2))
            yield return string.Join(" | ",group.Select(e=>$"{e.Kind} {Pin(e.Target)}<-{Pin(e.Source)}"));
    }
}
