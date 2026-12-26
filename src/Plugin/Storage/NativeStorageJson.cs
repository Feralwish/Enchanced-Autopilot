using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnhancedAutopilot.Prototype;

// Keep metadata for collectible plugin types in this assembly. The process-wide
// reflection serializer would retain the old plugin after disabling the package.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SavedCalibration))]
[JsonSerializable(typeof(List<RecordedVoyage>))]
[JsonSerializable(typeof(JournalView))]
#if CLIENT
[JsonSerializable(typeof(SavedIncident))]
#endif
internal sealed partial class NativeStorageJson : JsonSerializerContext
{
    internal static readonly NativeStorageJson Strict = new(new JsonSerializerOptions
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
}

internal sealed record PumpSample(ushort id,float voltage,float? target,float flow,float currentFlow,float? water);
internal sealed record EngineSample(ushort id,float voltage,float force);
internal sealed record ThreatSample(int Id,float simX,float simY,float vx,float vy,float Radius,bool Aggressive,bool MissionTarget);
internal sealed record DiagnosticSample(DateTime utc,string version,ushort vessel,string name,
    float x,float y,float vx,float vy,float commandX,float commandY,string mode,int edges,
    double milliseconds,string detail,float helmVoltage,PumpSample[] pumps,EngineSample[] engines,
    ThreatSample[]? enemies,string controlX,string controlY);
internal sealed record DiagnosticError(DateTime utc,string version,string source,string error);
internal sealed record BlockedSnapshot(PhysicsModel Model,PhysicsState State,System.Numerics.Vector2[] Hull,
    ObstacleEdge[] Edges,System.Numerics.Vector2 Route);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,IncludeFields = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(DiagnosticSample))]
[JsonSerializable(typeof(DiagnosticError))]
[JsonSerializable(typeof(BlockedSnapshot))]
internal sealed partial class NativeTelemetryJson : JsonSerializerContext;
