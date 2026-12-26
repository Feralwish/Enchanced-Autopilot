using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class IceController
{
    internal sealed class IceTrafficState
    {
        internal readonly ClearanceRequests<DestructibleLevelWall> Requests=new();
        internal readonly IceClearanceController.ExecutionState Execution=new();
        internal IceGeometry? Geometry;
        internal readonly MovingIcePolicy Policy=new();
        internal readonly IceCorridorNavigator Corridor=new();
        internal IceCorridorDecision CorridorDecision;
        internal readonly HashSet<int> PassableWalls=new();
        internal FlightProfile CorridorProfile;
        internal DestructibleLevelWall? Wall;
        internal DestructibleLevelWall? Approved;
        internal readonly HashSet<DestructibleLevelWall> ApprovedWalls=new();
        internal readonly HashSet<DestructibleLevelWall> RequestedWalls=new();
        internal float BlockedAge;
        internal readonly IceBlockageClock Blockage=new();
        internal bool DefenceClearing;
        internal bool Silent;
        internal bool WasBlocking;
        internal bool FireAllowed;
        internal bool LocalWallsPresent;
        internal IceProtocol Protocol;
        internal float SearchAge;
        internal NVector LastRoute;
        internal int Token;
    }
    internal sealed record IceGeometry(double Time,NVector Position,int WallCount,float Radius,DestructibleLevelWall[] Walls,
        MovingIceBody[] Bodies,MovingIceBody[] CorridorBodies,HashSet<(NVector,NVector)> DynamicEdges,
        HashSet<(NVector,NVector)> IceEdges,bool Overflow,bool LegacyOverflow);

    // Immutable hand-off from navigation to clearance permission/state handling.
    internal readonly record struct IceNavigationResult(IceTrafficDecision Decision,IceGeometry Geometry,
        NVector DepartureIntent,bool Travelling,bool Planning,bool Defending,
        bool CorridorTravel,bool CorridorUncertain,bool StaticObstruction)
    {internal bool WorkSite {get;init;}}
}
