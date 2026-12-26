using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// Use the same wall outline as the native sonar. Equipment fixtures do not define
// navigation dimensions. Docked wall outlines are transformed into parent space.
internal sealed class VesselHullGeometry
{
    private BodyState[] bodies=[];
    private NVector[] hull=[];
    internal int Revision {get;private set;}
    internal int Rebuilds {get;private set;}
    internal int UnchangedRebuilds {get;private set;}

    // Native GenerateConvexHull supplies this centimetre triangle when a vessel
    // has no walls. It is a drawing fallback, not a physical vessel obstruction.
    internal static bool HasHull(Submarine vessel)
    {
        if(vessel.HullVertices is not {Count:>=3} vertices)return false;
        return vertices.Count!=3 || vertices.Any(p=>!float.IsFinite(p.X) || !float.IsFinite(p.Y) ||
            Math.Abs(p.X)>.011f || Math.Abs(p.Y)>.011f);
    }

    internal static NVector WorldVertex(Submarine vessel,NVector origin,XVector local)
    {
        var world=vessel.PhysicsBody?.FarseerBody is { } body ? body.GetWorldVector(local) : local;
        return origin+new NVector(world.X,world.Y);
    }

    // A sonar envelope can cover the water immediately outside a real hatch.
    // Resolve that one local exit against actual solid fixtures, excluding the
    // selected door (which the crew opens) and nonphysical room/port blockers.
    // Coordinates are relative to the vessel, so a proposed standing position
    // does not require moving the real submarine during the search.
    internal static bool ClearConnectedExit(Submarine vessel,Submarine[] connected,int doorId,NVector start,NVector exit)
    {
        foreach(var member in connected)
        {
            var delta=FarseerPhysics.ConvertUnits.ToSimUnits(member.WorldPosition-vessel.WorldPosition);
            var offset=new NVector(delta.X,delta.Y);
            if(!ClearExit(member,doorId,start-offset,exit-offset))return false;
        }
        return true;
    }

    internal static bool ClearExit(Submarine vessel,int doorId,NVector start,NVector exit)
    {
        if(!GeometrySweep.Finite(start) || !GeometrySweep.Finite(exit) ||
            vessel.PhysicsBody?.FarseerBody is not {} body || body.FixtureList.Count>16384)return false;
        var segment=new ObstacleEdge(start,exit,NVector.Zero);
        foreach(var fixture in body.FixtureList)
        {
            if(fixture.IsSensor || fixture.CollisionCategories==Category.None || fixture.CollidesWith==Category.None ||
                fixture.UserData is Hull or DockingPort || fixture.UserData is Item item && item.ID==doorId)continue;
            NVector[] points;
            if(fixture.Shape is PolygonShape polygon)
                points=polygon.Vertices.Select(p=>{var v=body.GetWorldVector(p);return new NVector(v.X,v.Y);}).ToArray();
            else if(fixture.Shape is CircleShape circle)
            {
                var center=body.GetWorldVector(circle.Position);float radius=circle.Radius/MathF.Cos(MathF.PI/16);
                points=Enumerable.Range(0,16).Select(i=>new NVector(center.X,center.Y)+new NVector(MathF.Cos(i*MathF.Tau/16),MathF.Sin(i*MathF.Tau/16))*radius).ToArray();
            }
            else return false;
            if(GeometrySweep.Intersects(points,NVector.Zero,NVector.Zero,segment,0,0,0))return false;
        }
        return true;
    }

    internal NVector[] Capture(Submarine vessel,Submarine[] connected)
    {
        if(connected.Length==0 || connected.Length>64 || !HasHull(vessel) ||
            vessel.PhysicsBody?.FarseerBody is not {} root)
            throw new InvalidOperationException("Native vessel wall outline unavailable");
        var origin=root.Position;
        bool sameMembers=bodies.Length==connected.Length;
        for(int i=0;sameMembers && i<connected.Length;i++)sameMembers=bodies[i].Owns(connected[i]);
        bool same=sameMembers;
        for(int i=0;same && i<connected.Length;i++)same=bodies[i].Matches(connected[i],origin);
        if(same && hull.Length>=3)return hull;
        var next=new BodyState[connected.Length];var points=new List<NVector>();
        for(int i=0;i<connected.Length;i++)
        {
            var sub=connected[i];
            if(sub.PhysicsBody?.FarseerBody is not {} body)
                throw new InvalidOperationException("Native connected vessel body unavailable");
            next[i]=new(sub,body,origin);
            if(!HasHull(sub))continue;
            if(sub.HullVertices.Count>16384)throw new InvalidOperationException("Native vessel wall outline exceeds vertex budget");
            foreach(var vertex in sub.HullVertices)
            {
                var p=body.GetWorldVector(vertex)+(body.Position-origin);
                if(!float.IsFinite(p.X) || !float.IsFinite(p.Y))
                    throw new InvalidOperationException("Invalid native vessel wall outline");
                points.Add(new(p.X,p.Y));
            }
        }
        var captured=GeometryHull.BuildColliderHull(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points));
        if(captured.Length<3)throw new InvalidOperationException("Invalid native vessel wall hull");
        // Cover the small welded-joint drift accepted by the cache below.
        var padded=new List<NVector>(captured.Length*4);
        foreach(var p in captured)
        {
            padded.Add(p+new NVector(-.01f,-.01f));padded.Add(p+new NVector(-.01f,.01f));
            padded.Add(p+new NVector(.01f,-.01f));padded.Add(p+new NVector(.01f,.01f));
        }
        var envelope=GeometryHull.BuildColliderHull(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(padded));
        if(envelope.Length<3)throw new InvalidOperationException("Invalid native vessel wall envelope");
        bodies=next;Rebuilds++;
        if(sameMembers && hull.AsSpan().SequenceEqual(envelope))
        {UnchangedRebuilds++;return hull;}
        hull=envelope;Revision++;return hull;
    }

    private sealed class BodyState
    {
        private readonly Submarine sub;
        private readonly Body body;
        private readonly XVector offset;
        private readonly float rotation;
        private readonly XVector[] vertices;
        internal BodyState(Submarine sub,Body body,XVector origin)
        {
            this.sub=sub;this.body=body;offset=body.Position-origin;rotation=body.Rotation;
            vertices=sub.HullVertices?.ToArray()??[];
        }
        internal bool Owns(Submarine candidate)=>candidate==sub && candidate.PhysicsBody?.FarseerBody==body;
        internal bool Matches(Submarine candidate,XVector origin)
        {
            if(!Owns(candidate) || XVector.DistanceSquared(body.Position-origin,offset)>.000025f ||
                body.Rotation!=rotation || candidate.HullVertices is not {} current || current.Count!=vertices.Length)return false;
            for(int i=0;i<vertices.Length;i++)if(current[i]!=vertices[i])return false;
            return true;
        }
    }
}
