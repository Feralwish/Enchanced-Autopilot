using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using EnhancedAutopilot.Prototype;

namespace EnhancedAutopilot;

// Prepare only our own code. Never instantiate a vessel, invoke a method,
// fetch a game service or take a snapshot from this worker.
internal sealed class NavigationWarmup
{
    private volatile bool cancelled;
    private volatile bool completed;
    private long started;
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;

    internal void Start()
    {
        if(!RuntimeFeature.IsDynamicCodeCompiled || completed)return;
        ThreadPool.UnsafeQueueUserWorkItem(static (NavigationWarmup job)=>job.Run(),this,preferLocal:false);
    }

    internal void Cancel()=>cancelled=true;
    internal bool Finished=>completed;
    private bool Expired=>cancelled || Stopwatch.GetElapsedTime(started).TotalSeconds>2;

    private void Run()
    {
        // A single, interruptible pass during content loading. Do not warm
        // unrelated UI, calibration, persistence or networking code.
        try
        {
            started=Stopwatch.GetTimestamp();
            foreach(var type in new Type[] {
                typeof(PrototypeRuntime), typeof(NavigationDirector), typeof(VesselSystems),
                typeof(PhysicsCapture), typeof(PhysicsModel), typeof(PhysicsState),
                typeof(StartupPowerReadings), typeof(BallastCoverage), typeof(BallastInflow),
                typeof(DescentMonitor), typeof(GeometryHull), typeof(VesselHullGeometry),
                typeof(WorldSurvey), typeof(LevelBarrierGeometry), typeof(EnvironmentCapture),
                typeof(EnvironmentGeometry), typeof(NativeTerrainCache), typeof(MotionController),
                typeof(HelmOutput), typeof(HelmControl), typeof(PhysicsPredictor),
                typeof(EmergencyController), typeof(RoutePlanner), typeof(GeometryNavigationJob),
                typeof(ManeuverController), typeof(IceController), typeof(IceClearanceController),
                typeof(IceCaptureRegion), typeof(IceCorridorNavigator), typeof(CommandReasons),
                typeof(FlightProfileState), typeof(FlightProfileEquipment), typeof(FlightProfiles),
                typeof(RouteMonitor), typeof(EnvironmentRoute), typeof(RouteLookahead), typeof(LocalRoute),
                typeof(GeometryIndex), typeof(GeometrySweep), typeof(GlobalRouteSearch),
                typeof(RouteFollower), typeof(RouteState), typeof(CommandSmoother),
                typeof(AvoidancePlanner), typeof(PositionKeeper), typeof(WeaponCapture),
                typeof(DockingController), typeof(DockingAlignment), typeof(DockingState),
                typeof(DockingAccess), typeof(AutoDockingClock), typeof(RouteComfort),
                typeof(LocalPassageSearch), typeof(CombatDirector), typeof(StationController),
                typeof(FlightCapture), typeof(FlightRecorder), typeof(PassageEstimate),
                typeof(PrototypeDiagnostics), typeof(Api.V1)
            })
            {
                if(Expired)return;
                Prepare(type);
            }
            completed=!cancelled;
        }
        catch(Exception) { /* Metadata may be unavailable. Lazy compilation remains valid. */ }
    }

    private void Prepare(Type type)
    {
        if(type.ContainsGenericParameters || Expired)return;
        foreach(var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
        {
            if(Expired)return;
            if(method.IsAbstract || method is ConstructorInfo { IsStatic:true } || method.ContainsGenericParameters ||
                (method.MethodImplementationFlags & MethodImplAttributes.CodeTypeMask)!=MethodImplAttributes.IL)continue;
            // Avoid trivial record members. Computed properties such as
            // PhysicsModel.CanPredict and the collider constructors are hot.
            if(method.IsSpecialName && method.IsDefined(typeof(CompilerGeneratedAttribute),inherit:false))continue;
            try { RuntimeHelpers.PrepareMethod(method.MethodHandle); }
            catch(NotSupportedException) { }
            catch(ArgumentException) { }
        }
        // Includes generated iterator state machines and local geometry helpers.
        foreach(var nested in type.GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic))Prepare(nested);
    }
}
