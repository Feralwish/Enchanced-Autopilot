using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal sealed class StartupPowerReadings : IIdleSupply
{
    private readonly record struct Reading(GridInfo? Grid, bool Potential, float LoadedVoltage);
    private Dictionary<Powered,Reading> previous = new(), current = new();
    private readonly HashSet<GridInfo> supplyTrace=new();
    internal bool Restored { get; private set; }
    internal float HelmPowerFraction { get; set; } = 1;

    internal float EngineVoltage {get;private set;}=float.NaN;
    internal float PumpVoltage {get;private set;}=float.NaN;
    internal float ReadDraw {get;private set;}
    internal void BeginCapture()
    {
        // A broken, disconnected or deselected branch is skipped by physics.
        // Its old load must not validate the device when it returns. Keep
        // evidence for continuously observed devices, including idle pumps.
        (previous,current)=(current,previous);
        current.Clear();
        Restored=false;
        EngineVoltage=PumpVoltage=float.NaN;
        ReadDraw=0;
    }

    private bool Last(Powered device,out Reading reading) =>
        current.TryGetValue(device,out reading) || previous.TryGetValue(device,out reading);

    // A distributor forwards each group's load times its configured ratio to its input.
    // Stop at the first independently supplied or ambiguous grid.
    internal static (GridInfo? Grid, float Ratio) DemandSource(GridInfo? local)
    {
        var grid = local;
        float ratio = 1;
        HashSet<GridInfo>? visited = null;
        while (grid != null && grid.PowerSourceGroups.Count == 1)
        {
            var outputs = grid.PowerSourceGroups.Values[0].Connections;
            if (outputs.Count != 1 || outputs[0].Item.GetComponent<PowerDistributor>() is not {} distributor ||
                distributor.Item.Condition <= 0 || !distributor.IsActive || distributor.powerIn?.Grid is not {} upstream)
                break;
            var group = distributor.powerGroups.Find(g => g.PowerOut == outputs[0]);
            if (group == null || group.SupplyRatio <= 0) break;
            visited ??= new();
            if (!visited.Add(grid) || visited.Contains(upstream)) return (local, 1);
            ratio *= group.SupplyRatio;
            grid = upstream;
        }
        return (grid, ratio);
    }

    internal float Read(Powered device)
    {
        float voltage = device.Voltage;
        // Record the raw readings before any idle-grid substitution. The existing
        // capture visits each powered engine/pump once.
        if(device is Engine)EngineVoltage=float.IsNaN(EngineVoltage)?voltage:Math.Min(EngineVoltage,voltage);
        if(device is Pump)PumpVoltage=float.IsNaN(PumpVoltage)?voltage:Math.Min(PumpVoltage,voltage);
        ReadDraw+=device.CurrPowerConsumption;
        var grid = device.powerIn?.Grid;
        if (grid == null || !float.IsFinite(voltage))
        {
            current[device]=default;
            return float.IsFinite(voltage)?voltage:0;
        }
        bool live = voltage > 0 && (device is not Engine || voltage >= device.MinVoltage);
        bool potential = live || CanSupply(grid);
        bool seen=Last(device,out var prior);
        if (potential && seen && !prior.Potential) Restored = true;

        // Keep only an actual loaded reading from this circuit. An idle source's
        // potential can re-arm the probe, but cannot provide a voltage value.
        float loaded=0;
        if(grid.Load>0 && live)loaded=voltage;
        else if(grid.Load==0 && potential && (live || voltage==0) && prior.Grid==grid)
            loaded=prior.LoadedVoltage;
        current[device]=new(grid,potential,loaded);
        return voltage==0?loaded:voltage;
    }

    // Validation runs before this frame's capture. A previous loaded sample
    // is usable only on its original, still supplied and currently idle grid.
    private float IdleVoltage(Powered device)
    {
        if(!device.IsActive || device.Item.Removed || device.Item.Condition<=0 || device.Voltage!=0 ||
            device.powerIn?.Grid is not {} grid || grid.Load!=0 || !Last(device,out var prior) ||
            prior.Grid!=grid || prior.LoadedVoltage<=0 || !CanSupply(grid))return 0;
        return prior.LoadedVoltage;
    }
    bool IIdleSupply.Confirmed(Engine engine)
    {
        float voltage=IdleVoltage(engine);
        return voltage>0 && voltage>=engine.MinVoltage;
    }
    bool IIdleSupply.Confirmed(Pump pump)=>BallastCoverage.Voltage(pump,IdleVoltage(pump))>0;

    private bool CanSupply(GridInfo grid)
    {
        supplyTrace.Clear();
        return CanSupply(grid,supplyTrace);
    }

    private static bool CanSupply(GridInfo grid, HashSet<GridInfo> visited)
    {
        if (!visited.Add(grid)) return false;
        foreach (var output in grid.Connections)
        {
            if (!output.IsPower || !output.IsOutput || output.Item.Removed || output.Item.Condition <= 0) continue;
            if (output.Item.GetComponent<PowerContainer>() is { OutputDisabled: false, Charge: > 0, MaxOutPut: > 0 } ||
                output.Item.GetComponent<Reactor>() is { PowerOn: true, Temperature: > 0 })
                return true;

            if(output.Item.GetComponent<PowerTransfer>() is not {IsActive:true} transfer ||
                transfer.powerIn?.Grid is not {} input || input==grid)continue;
            bool forwards = transfer is RelayComponent { IsOn: true, MaxPower: > 0 };
            if(transfer is PowerDistributor distributor)
                foreach(var group in distributor.powerGroups)
                    if(group.PowerOut==output && group.SupplyRatio>0){forwards=true;break;}
            if (forwards && (input.Voltage > 0 || CanSupply(input, visited))) return true;
        }
        return false;
    }

    internal void Reset()
    {
        previous.Clear();
        current.Clear();
        supplyTrace.Clear();
        BeginCapture();
    }
}
