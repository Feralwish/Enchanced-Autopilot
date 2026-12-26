using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal static partial class DockingController
{
    // Called at the authority. Never convert a late "dock" into an "undock".
    internal static bool ApplyPortCommand(Steering helm,int pair,bool depart,Character actor)
    {
        if(!PrototypeRuntime.IsAuthority || !OperatorNetwork.IsCurrentOperator(helm,actor) ||
            !AutopilotScope.Recheck(helm) || GameMain.GameSession?.Missions.Any(m=>!m.AllowUndocking)==true)return false;
        bool tactical=TacticalBridge.IsTactical(helm);
        if(!(tactical?TacticalBridge.Powered(helm.Item):helm.HasPower))return false;
        var sources=DockingAccess.Sources(helm,refresh:true);
        DockingPort? source=null;
        if(!tactical && !DockingAccess.MultipleOutputs(sources))return false;
        foreach(var port in sources)
        {
            if(port.Item.ID==(ushort)((uint)pair>>16))source=port;
        }
        if(source==null || source.Docked!=depart ||
            DockingAccess.AddressedTarget(helm,source,tactical) is not {} target ||
            target.Item.ID!=(ushort)pair)return false;
        if(!tactical)
        {
            source.ReceiveSignal(new Signal("1",sender:actor,source:helm.Item),source.Item.connections["toggle"]);
        }
        else if(depart)source.Docked=false;
        else source.Dock(target);
        return depart ? !source.Docked : source.Docked && source.DockingTarget==target;
    }
}
