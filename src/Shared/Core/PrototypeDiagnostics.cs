using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
namespace EnhancedAutopilot.Prototype;

// Bounded automatic telemetry; no per-tick file IO, user analysis or test commands.
internal static class PrototypeDiagnostics
{
    // Queue only detached values. Access to game objects stays on the game
    // thread, and the writer handles cold JSON metadata and encoding as well.
    private readonly record struct Entry(DiagnosticSample? Sample,DiagnosticError? Fault)
    {
        internal string Encode()=>Fault!=null
            ? JsonSerializer.Serialize(Fault,NativeTelemetryJson.Default.DiagnosticError)
            : JsonSerializer.Serialize(Sample!,NativeTelemetryJson.Default.DiagnosticSample);
    }
    private static readonly List<Entry> Pending = new(16);
    private static readonly Dictionary<ushort,double> LastSample=new();
    private static double lastError=-100;
    internal static readonly DiagnosticFaults Faults=new();
    internal static bool Due(Steering terminal) => terminal.ControlledSub is {} sub &&
        (!LastSample.TryGetValue(sub.ID,out double last) || Timing.TotalTime<last || Timing.TotalTime-last>=1);
    internal static void ResetSampling()=>LastSample.Clear();
    private static bool writing,flushRequested;
    public static void Sample(Steering terminal, string mode, int edges, double milliseconds, string detail,List<CreatureThreat>? threats=null)
    {
        if (!Due(terminal) || terminal.ControlledSub is not { } vessel) return;
        LastSample[vessel.ID]=Timing.TotalTime;
        try
        {
            var controlY=ControlWiring.LastRouteStatus(terminal,"velocity_y_out");
            var controlX=ControlWiring.LastRouteStatus(terminal,"velocity_x_out");
            var outputsY=ControlWiring.PotentialRecipients(terminal,"velocity_y_out");
            var pumps=outputsY.Where(c=>c.Name is "set_targetlevel" or "set_speed").Select(c=>c.Item.GetComponent<Pump>()).OfType<Pump>().Distinct()
                .Select(p=>new PumpSample(p.Item.ID,p.Voltage,p.TargetLevel,p.FlowPercentage,p.CurrFlow,p.Item.CurrentHull?.WaterVolume)).ToArray();
            var engines=ControlWiring.PotentialRecipients(terminal,"velocity_x_out").Concat(outputsY)
                .Where(c=>c.Name=="set_force").Select(c=>c.Item.GetComponent<Engine>()).OfType<Engine>().Distinct()
                .Select(e=>new EngineSample(e.Item.ID,e.Voltage,e.Force)).ToArray();
            var enemies=threats?.Select(t=>new ThreatSample(t.Id,t.Position.X,t.Position.Y,t.Velocity.X,t.Velocity.Y,t.Radius,t.Aggressive,t.MissionTarget)).ToArray();
            var sample=new DiagnosticSample(DateTime.UtcNow,Mod.Version,vessel.ID,vessel.Info.Name,
                vessel.WorldPosition.X,vessel.WorldPosition.Y,vessel.Velocity.X,vessel.Velocity.Y,
                terminal.TargetVelocity.X,terminal.TargetVelocity.Y,mode,edges,milliseconds,detail,terminal.Voltage,pumps,engines,enemies,controlX,controlY);
            Add(new(sample,null));
        }
        catch { /* Diagnostic serialization must not switch off navigation. */ }
    }
    private static double lastCapture=-100;
    public static void CaptureBlocked(PhysicsSnapshot snapshot, System.Numerics.Vector2[] hull, List<ObstacleEdge> edges, System.Numerics.Vector2 route)
    {
        if(Timing.TotalTime-lastCapture<15 || !snapshot.Model.CanPredict || !snapshot.State.IsFinite)return;
        lastCapture=Timing.TotalTime;
        try
        {
        var data=new BlockedSnapshot(snapshot.Model,snapshot.State,hull,edges.ToArray(),route);
        string payload=JsonSerializer.Serialize(data,NativeTelemetryJson.Default.BlockedSnapshot);
        string directory=Path.Combine(Path.GetDirectoryName(Mod.ConfigPath)!,"EnhancedAutopilot");
        _=Task.Run(()=>{try{Directory.CreateDirectory(directory);File.WriteAllText(Path.Combine(directory,"last-blocked.json"),payload);}catch{}});
        }
        catch { /* Capturing a reproduction must never change helm control. */ }
    }
    public static void Error(string source, Exception error)
    {
        Faults.Record(DateTime.UtcNow,source,error);
        if (Timing.TotalTime >= lastError && Timing.TotalTime - lastError < 5) return;
        lastError = Timing.TotalTime;
        Mod.Log("Prototype safe fallback (" + source + "): " + error.Message);
        Add(new(null,new DiagnosticError(DateTime.UtcNow,Mod.Version,source,error.ToString())),urgent:true);
    }
    private static void Add(Entry line,bool urgent=false)
    {
        // A fault can stop the very stream that would eventually flush it.
        // Keep one bounded writer. Never hold the queue lock during disk I/O.
        lock(Pending)
        {
            if(Pending.Count<16)Pending.Add(line);
            else if(urgent)Pending[^1]=line;
            flushRequested|=urgent;
            if(writing || (!flushRequested && Pending.Count<5))return;
            string directory=Path.Combine(Path.GetDirectoryName(Mod.ConfigPath)!, "EnhancedAutopilot");
            writing=true;
            _=Task.Run(()=>WritePending(directory));
        }
    }

    private static void WritePending(string directory)
    {
        while(true)
        {
            Entry[] batch;
            lock(Pending)
            {
                if(!flushRequested && Pending.Count<5){writing=false;return;}
                batch=Pending.ToArray();
                Pending.Clear();
                flushRequested=false;
            }
            try
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "prototype.jsonl");
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                    File.Move(path, Path.Combine(directory, "prototype.previous.jsonl"), true);
                var lines=new List<string>(batch.Length);
                foreach(var entry in batch)
                {
                    try { lines.Add(entry.Encode()); }
                    catch { /* A bad sample cannot discard the next entry or an urgent fault. */ }
                }
                File.AppendAllLines(path,lines);
            }
            catch { /* Telemetry must never interrupt gameplay. */ }
        }
    }
}
