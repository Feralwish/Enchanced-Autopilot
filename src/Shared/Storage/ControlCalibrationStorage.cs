using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal sealed record SavedCalibration(float[] DriveCommands, float[] DriveReadings,
    float[] BallastCommands, float[] BallastReadings, string[] Engines, string[] Pumps,
    float[][]? EngineResponses = null, float[][]? PumpResponses = null, double? ResponseSeconds = null,
    bool FlowControlled = false, string? ParametersFingerprint = null,
    float[]? EngineCoupling = null, float[]? PumpCoupling = null, bool[]? ValvePumps = null,
    float[]? SpeedLoss = null, string[]? VerticalEngines = null, float[][]? VerticalResponses = null,
    SavedControlPath[]? Paths = null, SpeedCorrection[]? Corrections = null, float[]? ThrustAngles = null,
    float? DepthGain=null,float? DepthNeutral=null,string[]? VectorEngines=null,float[]? VectorGains=null);

// Optional for profiles written before 2.2.0.2. These keys describe what was
// actually exercised, never the transient on/off state of a relay in the hash.
internal sealed record SavedControlPath(string Device,string Input,byte Sources,bool DirectMount=false);

internal sealed class CalibrationWiring
{
    private readonly Dictionary<Item, string> keys;
    private readonly List<Func<bool>> checks = new();
    internal IReadOnlySet<Submarine> Vessels { get; }
    internal bool SameControls(CalibrationWiring other) =>
        Fingerprint == other.Fingerprint && ParametersFingerprint == other.ParametersFingerprint;

    // Project the measured installation only when restoring the detached hulls
    // would give exactly the same circuit. Never accept a new control branch
    // or a changed coefficient merely because a port changed state too.
    internal bool IsReduction(Steering helm, CalibrationWiring current)
    {
        if (Vessels.IsSubsetOf(current.Vessels)) return false;
        var combined = new HashSet<Submarine>(Vessels);
        combined.UnionWith(current.Vessels);
        return SameControls(new CalibrationWiring(helm, combined));
    }

    internal string Fingerprint { get; }
    internal string ParametersFingerprint { get; }
    internal bool OmittedDisplays { get; }
    // The full signatures are needed for storage and after a structural edit.
    // During normal travel compare only the values and pins used to compute them.
    internal bool Unchanged()
    {
        foreach (var check in checks)
            if (!check()) return false;
        return true;
    }

    private T Watch<T>(Func<T> read)
    {
        var value = read();
        checks.Add(() => EqualityComparer<T>.Default.Equals(read(), value));
        return value;
    }

    private T? Component<T>(Func<T?> read) where T : class
    {
        var component = read();
        if (component != null) checks.Add(() => ReferenceEquals(read(), component));
        return component;
    }

    // Scope the item capture outside the graph builder so the watch does not
    // retain temporary nodes, link strings and dictionaries for the whole voyage.
    private float? WatchVolume(Item item) => Watch(() => item.CurrentHull?.Volume);

    private void WatchDevice(Item item, bool internalNode)
    {
        var vessel = item.Submarine;
        checks.Add(() => !item.Removed && ReferenceEquals(vessel, item.Submarine));
        if (!internalNode && vessel != null)
            Watch(() =>
            {
                var position = item.Position - vessel.HiddenSubPosition;
                return (vessel.Info.Name, vessel.FlippedX, MathF.Round(position.X / 4), MathF.Round(position.Y / 4));
            });
        if (item.connections == null) return;
        var count = item.connections.Count;
        var pins = item.connections.Where(entry => !entry.Value.IsPower)
            .Select(entry => (entry.Key, entry.Value, peers: entry.Value.Recipients.ToArray())).ToArray();
        checks.Add(() =>
        {
            if (item.connections?.Count != count) return false;
            foreach (var (key, pin, peers) in pins)
            {
                if (!item.connections.TryGetValue(key, out var current) || !ReferenceEquals(current, pin)) return false;
                var live = pin.Recipients;
                if (live.Count != peers.Length) return false;
                for (int i = 0; i < peers.Length; i++)
                    if (!ReferenceEquals(live[i], peers[i])) return false;
            }
            return true;
        });
    }

    private void WatchBox(CircuitBox box)
    {
        var wires = box.Wires.Select(w => (from: w.From.Connection, to: w.To.Connection)).ToArray();
        var nodes = box.Components.Select(n => (n.ID, n.Item)).ToArray();
        checks.Add(() =>
        {
            if (box.Wires.Count != wires.Length || box.Components.Count != nodes.Length) return false;
            for (int i = 0; i < wires.Length; i++)
                if (!ReferenceEquals(wires[i].from, box.Wires[i].From.Connection) ||
                    !ReferenceEquals(wires[i].to, box.Wires[i].To.Connection)) return false;
            for (int i = 0; i < nodes.Length; i++)
                if (nodes[i].ID != box.Components[i].ID || !ReferenceEquals(nodes[i].Item, box.Components[i].Item)) return false;
            return true;
        });
    }

    private void WatchChannels(HashSet<Submarine> vessels, HashSet<int> channels, HashSet<Item> receivers)
    {
        // A newly tuned receiver can join without touching an existing wire.
        // The game's radio registry avoids looking through all items on the map.
        checks.Add(() =>
        {
            foreach (var radio in WifiComponent.list)
            {
                var item = radio.Item;
                if (!channels.Contains(radio.Channel) || receivers.Contains(item) || item.Removed ||
                    item.connections == null || !vessels.Contains(item.Submarine)) continue;
                if (item.connections.TryGetValue("set_channel", out var pin) &&
                    (pin.Recipients.Count != 0 || pin.CircuitBoxConnections.Count != 0)) continue;
                return false;
            }
            return true;
        });
    }

    internal string Key(Item item) => keys.GetValueOrDefault(item, "");
    internal Item? Resolve(string key)
    {
        var matches = keys.Where(entry => entry.Value == key).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Key : null;
    }

    internal CalibrationWiring(Steering helm, HashSet<Submarine> vessels, bool includeDisplays=false)
    {
        // Each survey owns an immutable snapshot. Docking replaces the set.
        Vessels = vessels;
        var items = Item.ItemList.Where(item => !item.Removed && item.connections != null && vessels.Contains(item.Submarine)).ToArray();
        keys = items.ToDictionary(item => item, item =>
        {
            // Same local coordinates as WorldPosition - WorldPosition, without rounding
            // against a potentially large, continuously changing level coordinate.
            var relative = item.Position - item.Submarine.HiddenSubPosition;
            return FormattableString.Invariant(
                $"{item.Submarine.Info.Name}:{item.Submarine.FlippedX}:{item.Prefab.Identifier}:{MathF.Round(relative.X / 4)}:{MathF.Round(relative.Y / 4)}");
        });
        var boxes = items.Select(item => item.GetComponent<CircuitBox>()).OfType<CircuitBox>().ToArray();
        foreach (var box in boxes)
            foreach (var node in box.Components)
                keys[node.Item] = FormattableString.Invariant($"{Key(box.Item)}:node:{node.ID}:{node.Item.Prefab.Identifier}");

        var ports = new Dictionary<Connection, string>();
        string Port(Connection connection)
        {
            if (!ports.TryGetValue(connection, out var port))
                ports[connection] = port = $"{Key(connection.Item)}/{connection.Name}";
            return port;
        }
        var graph = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var links = new List<(string From, string To, string Name)>();
        var written = new HashSet<(Item Item, string Pin)>();
        // A terminal display cannot feed a control signal back. Keep connected
        // logic, radio, valves, actuators and competing sources in the signature.
        // A display with a newly wired output must become visible immediately.
        var displays = new Dictionary<Item,List<string>>();
        bool DisplayOnly(Item item)
        {
            if(item.connections==null)return false;
            int inputs=0;
            foreach(var pin in item.connections.Values)
            {
                if(pin.IsPower)continue;
                if(pin.CircuitBoxConnections.Count!=0 || pin.Recipients.Count>(pin.IsOutput?0:1))return false;
                if(!pin.IsOutput)inputs++;
            }
            if (item.GetComponent<Engine>()!=null || item.GetComponent<Pump>()!=null ||
                item.GetComponent<Steering>()!=null || item.GetComponent<Door>()!=null ||
                item.GetComponent<WifiComponent>()!=null || item.GetComponent<CircuitBox>()!=null ||
                item.GetComponent<RelayComponent>()!=null || item.GetComponent<ArithmeticComponent>()!=null)
                return false;
            return inputs==1 || item.GetComponent<ItemLabel>()!=null || item.GetComponent<LightComponent>()!=null;
        }
        void Link(string from, string to, string name)
        {
            if (!graph.TryGetValue(from, out var fromPeers)) graph[from] = fromPeers = new();
            if (!graph.TryGetValue(to, out var toPeers)) graph[to] = toPeers = new();
            fromPeers.Add(to); toPeers.Add(from);
            links.Add((from, to, name));
        }
        foreach (var (item, _) in keys)
        {
            if (item.connections == null) continue;
            var pins = item.connections.Values.Where(port => !port.IsPower).ToArray();
            foreach (var port in pins)
            {
                if (!port.IsOutput) continue;
                foreach (var recipient in port.Recipients)
                {
                    written.Add((recipient.Item, recipient.Name));
                    if (!includeDisplays && keys.ContainsKey(recipient.Item) && DisplayOnly(recipient.Item))
                    {
                        if(!displays.TryGetValue(recipient.Item,out var drivers)) displays[recipient.Item]=drivers=new();
                        drivers.Add(Port(port));
                        continue;
                    }
                    if (keys.ContainsKey(recipient.Item)) Link(Port(port), Port(recipient), "wire");
                }
            }
            // Separate Circuit Box ports are joined only by its actual internal
            // wires. Ordinary logic components can combine any of their inputs.
            // A one-way radio's other endpoint is the channel added below.
            if ((pins.Length < 2 && item.GetComponent<WifiComponent>() == null) ||
                item.GetComponent<CircuitBox>() != null || item.GetComponent<Steering>() != null ||
                item.GetComponent<Engine>() != null || item.GetComponent<Pump>() != null) continue;
            string component = Key(item);
            foreach (var port in pins) Link(component, Port(port), "pin");
        }
        foreach (var box in boxes)
            foreach (var wire in box.Wires)
            {
                written.Add((wire.To.Connection.Item, wire.To.Connection.Name));
                Link(Port(wire.From.Connection), Port(wire.To.Connection), Key(box.Item));
            }

        HashSet<string> Reachable()
        {
            var pending = new Queue<string>(new[] { $"{Key(helm.Item)}/velocity_x_out", $"{Key(helm.Item)}/velocity_y_out" });
            var reached = new HashSet<string>(StringComparer.Ordinal);
            while (pending.TryDequeue(out var port))
                if (reached.Add(port) && graph.TryGetValue(port, out var peers))
                    foreach (string peer in peers) pending.Enqueue(peer);
            return reached;
        }
        var reachable = Reachable();
        var lines = new SortedSet<string>(links.Where(link => reachable.Contains(link.From))
            .Select(link => $"{link.Name}|{link.From}>{link.To}"), StringComparer.Ordinal)
        {
            FormattableString.Invariant($"v1|{Key(helm.Item)}|neutral:{Watch(() => helm.NeutralBallastLevel):G9}")
        };
        Fingerprint = Hash(lines);

        // Channel assignments can connect a separate receiving branch. Use configured
        // settings only: range, jamming and relay state in the current round may change.
        foreach (var item in keys.Keys)
            if (item.GetComponent<WifiComponent>() is { } wifi && !Driven(item, "set_channel"))
                Link(Key(item), FormattableString.Invariant($"wifi:{wifi.Channel}"), "radio");
        reachable = Reachable();
        foreach(var (display,drivers) in displays)
        {
            if(!drivers.Any(reachable.Contains))continue;
            OmittedDisplays=true;
            WatchDevice(display,false);
        }
        var parameters = new SortedSet<string>(links.Where(link => reachable.Contains(link.From))
            .Select(link => $"link|{link.Name}|{link.From}>{link.To}"), StringComparer.Ordinal) { $"v1|{Fingerprint}" };
        var connected = ports.Where(port => reachable.Contains(port.Value)).Select(port => port.Key.Item).ToHashSet();
        connected.Add(helm.Item);
        var internalNodes = new HashSet<Item>();
        foreach (var box in boxes)
        {
            if (!connected.Contains(box.Item) && !box.Components.Any(node => connected.Contains(node.Item))) continue;
            WatchBox(box);
            connected.Add(box.Item);
            foreach (var node in box.Components) internalNodes.Add(node.Item);
        }
        var channels = new HashSet<int>();
        var receivers = new HashSet<Item>();
        foreach (var (item,key) in keys)
        {
            if (!reachable.Contains(key) && !connected.Contains(item)) continue;
            WatchDevice(item, internalNodes.Contains(item));

            void Add(FormattableString value) => parameters.Add(key + "|" + FormattableString.Invariant(value));
            void Text(string field, string? value) => parameters.Add(key + "|" + field + ":" + JsonSerializer.Serialize(value));
            void Outputs(Func<string?> yes, Func<string?> no)
            {
                if (!Driven(item, "set_output")) Text("output", Watch(yes));
                if (!Driven(item, "set_falseoutput")) Text("false", Watch(no));
            }
            if (Component(item.GetComponent<Engine>) is { } engine)
                Add($"engine:{Watch(() => engine.MaxForce):G9}:{Watch(() => engine.RotationAffectsThrustDirection)}:{Watch(() => engine.AllowBackwardsThrust)}");
            if (Component(item.GetComponent<Pump>) is { } pump)
                Add($"pump:{Watch(() => pump.MaxFlow):G9}:{WatchVolume(item):G9}");
            if (Component(item.GetComponent<ArithmeticComponent>) is { } arithmetic)
                Add($"arithmetic:{Watch(() => arithmetic.ClampMin):G9}:{Watch(() => arithmetic.ClampMax):G9}:{Watch(() => arithmetic.TimeFrame):G9}");
            if (Component(item.GetComponent<DelayComponent>) is { } delay)
            {
                Add($"delay-reset:{Watch(() => delay.ResetWhenSignalReceived)}:{Watch(() => delay.ResetWhenDifferentSignalReceived)}");
                if (!Driven(item, "set_delay")) Add($"delay:{Watch(() => delay.Delay):G9}");
            }
            if (Component(item.GetComponent<BooleanOperatorComponent>) is { } logic)
            {
                Add($"boolean:{Watch(() => logic.TimeFrame):G9}");
                Outputs(() => logic.Output, () => logic.FalseOutput);
            }
            if (Component(item.GetComponent<EqualsComponent>) is { } compare)
            {
                Add($"comparison:{Watch(() => compare.TimeFrame):G9}");
                Outputs(() => compare.Output, () => compare.FalseOutput);
            }
            if (Component(item.GetComponent<ExponentiationComponent>) is { } power &&
                !Driven(item, "set_exponent") && !Driven(item, "exponent")) Add($"exponent:{Watch(() => power.Exponent):G9}");
            if (Component(item.GetComponent<ModuloComponent>) is { } modulo &&
                !Driven(item, "set_modulus") && !Driven(item, "modulus")) Add($"modulus:{Watch(() => modulo.Modulus):G9}");
            if (Component(item.GetComponent<FunctionComponent>) is { } function) Add($"function:{Watch(() => function.Function)}");
            if (Component(item.GetComponent<TrigonometricFunctionComponent>) is { } trig)
                Add($"trig:{Watch(() => trig.Function)}:{Watch(() => trig.UseRadians)}");
            if (Component(item.GetComponent<WifiComponent>) is { } radio)
            {
                if (!Driven(item, "set_channel"))
                {
                    Add($"channel:{Watch(() => radio.Channel)}");
                    channels.Add(radio.Channel);
                    receivers.Add(item);
                }
                if (!Driven(item, "set_range")) Add($"range:{Watch(() => radio.Range):G9}");
                Add($"cross-team:{Watch(() => radio.AllowCrossTeamCommunication)}");
            }
            if (Component(item.GetComponent<MemoryComponent>) is { } memory)
            {
                bool writeSwitch = Driven(item, "signal_store") || Driven(item, "lock_state");
                if (!writeSwitch) Add($"memory-writeable:{Watch(() => memory.Writeable)}");
                if (!Driven(item, "signal_in") || !memory.Writeable && !writeSwitch)
                    Text("constant", Watch(() => memory.Value));
            }
            if (Component(item.GetComponent<SignalCheckComponent>) is { } check)
            {
                Outputs(() => check.Output, () => check.FalseOutput);
                if (!Driven(item, "set_targetsignal")) Text("check-target", Watch(() => check.TargetSignal));
            }
            if (Component(item.GetComponent<RegExFindComponent>) is { } regex)
            {
                Text("expression", Watch(() => regex.Expression));
                Add($"capture:{Watch(() => regex.UseCaptureGroup)}:{Watch(() => regex.OutputEmptyCaptureGroup)}:{Watch(() => regex.ContinuousOutput)}");
                Outputs(() => regex.Output, () => regex.FalseOutput);
            }
        }
        if (channels.Count > 0) WatchChannels(vessels, channels, receivers);
        ParametersFingerprint = Hash(parameters);
        bool Driven(Item item, string pin) => written.Contains((item, pin)) ||
            item.connections?.TryGetValue(pin, out var input) == true && input.Recipients.Any();
    }

    private static string Hash(IEnumerable<string> lines) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));
}

// A failed study owns its retry budget. A different circuit can still have
// a valid campaign profile. Probe only on a real change, never on a timer alone.
internal sealed class CalibrationRecovery(CalibrationWiring observed,int revision,double next)
{
    internal bool Due(int current,double now)=>current!=revision || now>=next;

    internal CalibrationWiring? Changed(Steering helm,HashSet<Submarine> vessels,int current,double now)
    {
        next=now+3;
        bool sameRevision=current==revision;
        revision=current;
        if(sameRevision && observed.Vessels.SetEquals(vessels) && observed.Unchanged())return null;
        var prior=observed;
        observed=new CalibrationWiring(helm,vessels);
        return prior.SameControls(observed)?null:observed;
    }
}

internal readonly record struct CalibrationOwner(string SaveSlot,string CampaignSeed,string Vessel)
{
    internal static CalibrationOwner? Capture(Submarine vessel)
    {
        if(vessel!=Submarine.MainSub || vessel.Info.Name is not {Length:>0} name ||
            GameMain.GameSession?.Map?.Seed is not {Length:>0} seed)return null;
        CampaignSettings.Refresh();
        return CampaignSettings.Key is {} slot?new(slot,seed,name):null;
    }

    internal string Key(string fingerprint)
    {
        byte[] fields=JsonSerializer.SerializeToUtf8Bytes(new[]{SaveSlot,CampaignSeed,Vessel,fingerprint});
        return "campaign-v2:"+Convert.ToHexString(SHA256.HashData(fields));
    }
}

internal static class ControlCalibrationStorage
{
    private static string PathName => Mod.CalibrationPath;
    internal static bool Exists => File.Exists(PathName);

    // Deserialize only the requested profile. A malformed record from a different
    // campaign must neither disable valid calibrations nor be rewritten as defaults.
    private static Dictionary<string, JsonElement> ReadAll()
    {
        var records = new Dictionary<string,JsonElement>();
        string path=PathName;
        if(!File.Exists(path))return records;
        using var document=JsonDocument.Parse(File.ReadAllText(path));
        if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new JsonException("Invalid calibration file.");
        const string prefix="campaign-v2:";
        foreach(var entry in document.RootElement.EnumerateObject())
        {
            if(!entry.Name.StartsWith(prefix,StringComparison.Ordinal) || entry.Name.Length!=prefix.Length+64 ||
                !entry.Name.Skip(prefix.Length).All(Uri.IsHexDigit) || !records.TryAdd(entry.Name,entry.Value.Clone()))
                throw new JsonException("Unknown or duplicate calibration key.");
        }
        return records;
    }

    internal static bool DeleteAll()=>StoredModData.DeleteFiles(new[]{PathName});

    internal static SavedCalibration? Restore(CalibrationOwner owner,CalibrationWiring wiring,
        Steering helm, HashSet<Submarine> vessels) => ReadProfile(owner,wiring,helm,vessels,out _);

    internal static SavedCalibration? ReadProfile(CalibrationOwner owner,CalibrationWiring wiring,
        Steering helm, HashSet<Submarine> vessels,out bool blocked)
    {
        blocked=false;
        try
        {
            var records=ReadAll();
            if(records.TryGetValue(owner.Key(wiring.Fingerprint),out var current))
                return Decode(current,wiring.ParametersFingerprint);
            if(!wiring.OmittedDisplays)return null;
            // Only a missing record can fall back to the prior wiring format.
            // Never bypass an invalid profile or changed parameters.
            var previous=new CalibrationWiring(helm,vessels,includeDisplays:true);
            return records.TryGetValue(owner.Key(previous.Fingerprint),out var saved)
                ? Decode(saved,previous.ParametersFingerprint) : null;
        }
        catch (Exception error)
        {
            blocked=error is IOException or UnauthorizedAccessException;
            Mod.Log("Calibration read: " + error.Message);
            return null;
        }
    }

    internal static SavedCalibration? Load(CalibrationOwner owner,string fingerprint,string? parametersFingerprint=null)
    {
        try
        {
            if (!ReadAll().TryGetValue(owner.Key(fingerprint), out var entry)) return null;
            return Decode(entry,parametersFingerprint);
        }
        catch (Exception error) { Mod.Log("Calibration read: " + error.Message); return null; }
    }

    private static SavedCalibration? Decode(JsonElement entry,string? parametersFingerprint)
    {
        var profile = entry.Deserialize(NativeStorageJson.Default.SavedCalibration);
        // Older target-level records have no parameter hash. ControlCalibration.Load
        // restores those provisionally and verifies live feedback before full thrust.
        if (profile?.ParametersFingerprint is {} saved) return saved == parametersFingerprint ? profile : null;
        return profile is { FlowControlled: false, EngineCoupling: null, PumpCoupling: null,
            ValvePumps:null, SpeedLoss:null, VerticalEngines:null, VerticalResponses:null, Paths:null, Corrections:null,
            ThrustAngles:null, DepthGain:null, DepthNeutral:null, VectorEngines:null, VectorGains:null } ? profile : null;
    }

    internal static bool Save(CalibrationOwner owner,string fingerprint,SavedCalibration profile,string? parametersFingerprint=null)
    {
        string? temporary=null;
        try
        {
            string path = PathName;
            bool replacing=File.Exists(path);
            var records = ReadAll();
            if (parametersFingerprint == null && (profile.FlowControlled || profile.EngineCoupling != null ||
                profile.PumpCoupling != null || profile.Paths!=null || profile.Corrections!=null || profile.ValvePumps!=null || profile.SpeedLoss!=null ||
                profile.VerticalEngines!=null || profile.VerticalResponses!=null || profile.ThrustAngles!=null ||
                profile.DepthGain!=null || profile.DepthNeutral!=null || profile.VectorEngines!=null || profile.VectorGains!=null))
                return false;
            string key=owner.Key(fingerprint);
            if(records.TryGetValue(key,out var existing))
            {
                // Do not replace malformed entries or a newer format that
                // would lose fields during deserialization and re-encoding.
                var previous=existing.Deserialize(NativeStorageJson.Strict.SavedCalibration);
                if(previous is not {DriveCommands.Length:>0,DriveReadings.Length:>0,
                    BallastCommands.Length:>0,BallastReadings.Length:>0,Engines.Length:>0,Pumps:not null})return false;
            }
            records[key] = JsonSerializer.SerializeToElement(profile with { ParametersFingerprint = parametersFingerprint },
                NativeStorageJson.Default.SavedCalibration);
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            string candidate=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            using(var output=new FileStream(candidate,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                temporary=candidate;
                JsonSerializer.Serialize(output,records);
            }
            File.Move(temporary, path, overwrite: replacing);
            temporary=null;
            return true;
        }
        catch (Exception error) { Mod.Log("Calibration write: " + error.Message); return false; }
        finally
        {
            if(temporary!=null)
                try { File.Delete(temporary); }
                catch(Exception error) { Mod.Log("Calibration cleanup: "+error.Message); }
        }
    }
}
