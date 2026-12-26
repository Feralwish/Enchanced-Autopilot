using Barotrauma;
using Barotrauma.Items.Components;
using System.Runtime.CompilerServices;

namespace EnhancedAutopilot.Prototype;

// The item, not the current operator or the recreated GUI, owns the shared start.
internal static class TerminalChecks
{
    internal const int LengthMs=PassageView.BootLengthMs;
    private sealed record Result(double At,int Health);
    private static readonly ConditionalWeakTable<Item,Result> results=new();
    internal static (int Ms,int Health) State(Steering helm)
    {
        if(!results.TryGetValue(helm.Item,out var result))return (-1,0);
        return ((int)Math.Clamp((Timing.TotalTime-result.At)*1000,0,LengthMs),result.Health);
    }
    internal static bool Begin(Steering helm)
    {
        if(!PrototypeRuntime.IsAuthority || !helm.HasPower || Level.Loaded is not {} level ||
            helm.ControlledSub is not {} vessel || !AutopilotScope.Recheck(helm))return false;
        if(results.TryGetValue(helm.Item,out _))return true;
        var c=PrototypeRuntime.ContextFor(vessel);
        int health=0;
        void Probe(int index,Func<bool> probe,bool critical=false)
        {
            int value;
            try { value=probe()?0:critical?2:1; }
            catch(Exception e){value=2;PrototypeDiagnostics.Error("initialization-"+index,e);}
            health|=value<<(index*2);
        }
        // Only non-actuating probes. Never move a vessel, rebuild its route or trigger a trial on opening.
        Probe(0,()=>Mod.Active && GameMain.GameSession!=null && PrototypeRuntime.IsCurrentLevel,true);
        Probe(1,()=>!vessel.Removed && vessel.PhysicsBody!=null && float.IsFinite(vessel.WorldPosition.LengthSquared()),true);
        Probe(2,()=>level.Size.X>0 && level.Size.Y>0 && float.IsFinite(level.EndExitPosition.LengthSquared()),true);
        Probe(3,()=>{c.Missions.ObserveIdle(vessel);return Mod.Settings.Options.IsValid && MissionCatalogue.Revision()!=0;},true);
        Probe(4,()=>helm.DockingSources.Any(port=>!port.Item.Removed && port.Item.Condition>0));
        Probe(5,()=>WayPoint.WayPointList.Any(point=>!point.Removed && point.Submarine==null));
        Probe(6,()=>c.Planner!=null && c.Navigation!=null && float.IsFinite(vessel.Velocity.LengthSquared()),true);
        Probe(7,()=>{
            ControlWiring.Survey(helm);
            return c.ControlProblem.Length==0 && ControlWiring.Problem(helm).Length==0 &&
                ControlWiring.Inspect(helm,"velocity_x_out") is {Live.Length:>0} &&
                ControlWiring.Inspect(helm,"velocity_y_out") is {Live.Length:>0};
        });
        Probe(8,()=>ReferenceEquals(TacticalBridge.Resolve(helm.Item),helm),true);
        results.Add(helm.Item,new(Timing.TotalTime,health));
        if(health!=0)Mod.Log($"Terminal {helm.Item.ID} initialization flags: {health:X5}");
        return true;
    }
}
