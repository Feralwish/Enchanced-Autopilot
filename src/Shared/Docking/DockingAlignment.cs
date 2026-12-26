using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;
internal sealed class DockingAlignment
{
    public required DockingPort Own {get;init;}
    public required DockingPort Target {get;init;}
    public required DockingGeometry Geometry {get;set;}
    public bool EntryChecked;
    public double RetryEntryAt;
    public bool HoldForClearance;
    public bool Closing;
    public float StagingLimitX=float.PositiveInfinity;
    internal StagingPassage Passage=new();
    public float ClosingTrim;
    public DockingGeometry? ClosingPose;
    public DockingGeometry? WaitingPose;
    public float WaitingTrim;
    public bool Committed;
    public DockingPriority Priority=new();
    public readonly DockingTransit Transit=new();
    public bool Transiting=true,TransitBlocked;
    public NVector StationMin,StationMax;
    public NVector? TransitAim;
    internal Func<int,long,NVector?>? StagingAlternative;
    // Ports and the sonar outline can outlive the native body. Always read
    // the current fixtures so a rebuilt station can be verified next tick.
    internal static bool Solid(FarseerPhysics.Dynamics.Fixture fixture)=>
        !fixture.IsSensor && fixture.UserData is not DockingPort &&
        fixture.CollisionCategories!=FarseerPhysics.Dynamics.Category.None &&
        fixture.CollidesWith!=FarseerPhysics.Dynamics.Category.None;
    internal static List<FarseerPhysics.Dynamics.Fixture>? Fixtures(Submarine? station) =>
        station is {Removed:false} && station.PhysicsBody?.FarseerBody?.FixtureList is {} list && list.Exists(Solid) ? list : null;
    internal static bool HasPhysics(Submarine? station)=>Fixtures(station)!=null;

    public bool CaptureBounds()
    {
        StationMin=new(float.PositiveInfinity);StationMax=new(float.NegativeInfinity);
        if(Fixtures(Target.Item.Submarine) is not {} fixtures)return false;
        int count=0;
        foreach(var fixture in fixtures)
        {
            if(!Solid(fixture))continue;
            if(++count>4096)return false;
            if(!TryFixtureBounds(fixture,out var min,out var max))return false;
            StationMin=NVector.Min(StationMin,min);StationMax=NVector.Max(StationMax,max);
        }
        return count>0 && GeometrySweep.Finite(StationMin) && GeometrySweep.Finite(StationMax);
    }
    internal static bool TryFixtureBounds(FarseerPhysics.Dynamics.Fixture fixture,out NVector min,out NVector max)
    {
        // GetAABB returns broad-phase proxies, which can still be in the original
        // local space after native submarine relocation. Transform the shapes
        // directly, exactly as the collision edges themselves are transformed.
        min=new(float.PositiveInfinity);max=new(float.NegativeInfinity);
        if(fixture.Body==null)return false;
        if(fixture.Shape is FarseerPhysics.Collision.Shapes.PolygonShape polygon)
        {
            foreach(var vertex in polygon.Vertices)
            {
                var world=fixture.Body.GetWorldPoint(vertex);var p=new NVector(world.X,world.Y);
                min=NVector.Min(min,p);max=NVector.Max(max,p);
            }
        }
        else if(fixture.Shape is FarseerPhysics.Collision.Shapes.CircleShape circle)
        {
            var world=fixture.Body.GetWorldPoint(circle.Position);var p=new NVector(world.X,world.Y);
            var radius=new NVector(circle.Radius/MathF.Cos(MathF.PI/16));min=p-radius;max=p+radius;
        }
        else return false;
        return GeometrySweep.Finite(min) && GeometrySweep.Finite(max);
    }
    internal bool Attached=>!Own.Item.Removed && DockingAccess.LinkedTarget(Own)==Target;
    public bool Valid=>HasPhysics(Target.Item.Submarine) && DockingAccess.Compatible(Own,Target);
    public void TrackPort()
    {
        var world=ConvertUnits.ToSimUnits(Target.Item.WorldPosition);
        NVector port=new(world.X,world.Y);
        var velocity=Target.Item.Submarine.Velocity;
        NVector drift=new(velocity.X,velocity.Y);
        Geometry=Geometry with {Port=port,PortVelocity=drift};
        if(ClosingPose is {} closing)ClosingPose=closing with {Port=port,PortVelocity=drift};
        if(WaitingPose is {} waiting)WaitingPose=waiting with {Port=port,PortVelocity=drift};
    }

    public static DockingAlignment? Select(Steering helm,Submarine vessel) =>
        Level.Loaded?.EndOutpost is {} station ? Select(helm,vessel,station,null,out _) : null;

    internal static DockingAlignment? Select(Steering helm,Submarine vessel,Submarine station,
        DockingPort? berth,out bool occupied)
        =>Choose(helm,vessel,station,berth,null,out occupied);

    // An optional work-site berth may have a closer, obstructed neighbour.
    // Rank once, then prove each opening using the same port geometry as transit.
    internal static Queue<DockingAlignment> Candidates(Steering helm,Submarine vessel,Submarine station)
    {
        var choices=new List<(float Cost,DockingAlignment Pair)>();
        Choose(helm,vessel,station,null,choices,out _);
        return new(choices.OrderBy(p=>p.Cost).Select(p=>p.Pair));
    }

    private static DockingAlignment? Choose(Steering helm,Submarine vessel,Submarine station,
        DockingPort? berth,List<(float Cost,DockingAlignment Pair)>? choices,out bool occupied)
    {
        occupied=false;
        DockingAlignment? best=null;float cost=float.PositiveInfinity;
        foreach(var own in DockingAccess.Sources(helm,refresh:true))
        {
            if(own.Item.Submarine!=vessel || !DockingAccess.Free(own))continue;
            foreach(var target in DockingPort.List)
            {
                if(target.Item.Submarine!=station || target.Item.Removed ||
                    berth!=null && target!=berth)continue;
                if(!DockingAccess.Compatible(own,target))
                {
                    if(target.IsHorizontal==own.IsHorizontal && target.GetDir()==-own.GetDir() &&
                        (target.Docked || target.IsLocked || target.DockingTarget!=null))occupied=true;
                    continue;
                }
                int direction=own.GetDir();
                NVector normal=own.IsHorizontal?new(direction,0):new(0,direction);
                var tolerance=ConvertUnits.ToSimUnits(Microsoft.Xna.Framework.Vector2.Min(own.DistanceTolerance,target.DistanceTolerance));
                if(tolerance.X<=.01f || tolerance.Y<=.01f)continue;
                var offset=ConvertUnits.ToSimUnits(own.Item.WorldPosition-vessel.WorldPosition);
                var port=ConvertUnits.ToSimUnits(target.Item.WorldPosition);
                var shape=new DockingGeometry(new(offset.X,offset.Y),new(port.X,port.Y),normal,new(tolerance.X,tolerance.Y),
                    (own.IsHorizontal?tolerance.X:tolerance.Y)*.8f);
                var current=ConvertUnits.ToSimUnits(vessel.WorldPosition);
                float score=NVector.DistanceSquared(shape.Staging,new(current.X,current.Y))+(target.MainDockingPort?0:400);
                if(choices==null && score>=cost)continue;
                var pair=new DockingAlignment{Own=own,Target=target,Geometry=shape};
                choices?.Add((score,pair));
                if(score<cost){cost=score;best=pair;}
            }
        }
        return best;
    }
}
