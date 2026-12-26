using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// A drift can strand the convex planning hull inside the margin of a rock.
// Only the rock faces present at the start of this tick may be refined.
// The target, surrounding obstacles and all moving bodies keep their envelope.
internal sealed class MissionBerthRecovery
{
    internal const float Margin=.8f;
    private const float Step=.25f;
    private readonly Vector2[] hull;
    private readonly GeometryIndex scene;
    private readonly HashSet<ObstacleEdge> contacts;
    private readonly record struct Piece(Vector2[] Shape,Vector2 Min,Vector2 Max);
    private readonly Piece[] pieces;
    internal Vector2 Anchor { get; }
    internal PhysicsSnapshot Snapshot { get; }
    internal bool Approved { get; private set; }
    internal Vector2 Command { get; private set; }
    internal Func<Vector2,Vector2>? Flow { get; private set; }

    internal MissionBerthRecovery(PhysicsSnapshot snapshot,Vector2 anchor,Vector2[] hull,
        Vector2[][] fixtures,GeometryIndex scene,HashSet<ObstacleEdge> contacts)
    {
        Snapshot=snapshot;Anchor=anchor;this.hull=hull;this.scene=scene;this.contacts=contacts;
        pieces=new Piece[fixtures.Length];
        for(int i=0;i<fixtures.Length;i++)
        {
            var shape=fixtures[i];
            var low=new Vector2(float.PositiveInfinity);var high=new Vector2(float.NegativeInfinity);
            foreach(var vertex in shape)
            {
                if(!GeometrySweep.Finite(vertex)){pieces=[];return;}
                low=Vector2.Min(low,vertex);high=Vector2.Max(high,vertex);
            }
            if(shape.Length<3 || low.X>=high.X || low.Y>=high.Y){pieces=[];return;}
            pieces[i]=new(shape,low,high);
        }
    }

    internal static bool RockCandidate(ObstacleEdge edge)=>
        !edge.ShipOnly && !edge.QueryBoundary && !edge.DockingFixture && edge.Velocity==Vector2.Zero;

    internal bool Safe(Vector2 from,Vector2 to,ObstacleEdge edge,float time,float duration)
    {
        if(!RockCandidate(edge) || !contacts.Contains(edge))
            return GeometrySweep.SafeMotion(hull,from,to,edge,time,duration,Margin);
        if(pieces.Length==0)return false;
        var low=Vector2.Min(edge.A,edge.B)-Vector2.Max(from,to)-new Vector2(Margin);
        var high=Vector2.Max(edge.A,edge.B)-Vector2.Min(from,to)+new Vector2(Margin);
        foreach(var part in pieces)
        {
            if(part.Max.X<low.X || part.Max.Y<low.Y || part.Min.X>high.X || part.Min.Y>high.Y)continue;
            // Same margin and the same outward-only rule for a true contact.
            if(!GeometrySweep.SafeMotion(part.Shape,from,to,edge,time,duration,Margin))return false;
        }
        return true;
    }

    internal Vector2 Evaluate(Func<Vector2,Vector2> flow,bool quiet)
    {
        var (model,state)=Snapshot;
        var brake=PhysicsPredictor.BrakeCommand(model,state);
        Approved=false;Command=brake;Flow=null;
        if(!state.IsFinite || !GeometrySweep.Finite(Anchor) || !model.CanControlDepth() ||
            pieces.Length==0 || hull.Length<3 || contacts.Count==0)return brake;
        // A direction away from an initial contact is not sufficient. The
        // entire straight return and the original stand must still be free.
        foreach(var edge in scene.Query(hull,state.Position,Anchor,clearance:Margin))
            if(edge.Velocity==Vector2.Zero && (!Safe(state.Position,Anchor,edge,0,0) ||
                GeometrySweep.Intersects(hull,Anchor,Anchor,edge,0,0,.5f)))return brake;
        var command=PositionKeeper.Command(model,state,Anchor,quiet:quiet,current:flow(state.Position));
        if(!GeometrySweep.Finite(command) || !Forecast(false) || !Forecast(true))return brake;
        Approved=true;Command=command;Flow=flow;
        return command;

        // Verify closed-loop corrections and a delayed next update separately.
        // Both must be able to brake all the way, including ballast lag.
        bool Forecast(bool delayed)
        {
            var predicted=state;
            int drive=delayed?4:8;
            for(int i=0;i<400;i++)
            {
                var current=flow(predicted.Position);
                var pulse=i>=drive ? PhysicsPredictor.BrakeCommand(model,predicted,current) :
                    delayed ? command : PositionKeeper.Command(model,predicted,Anchor,quiet:quiet,current:current);
                var next=PhysicsPredictor.Step(model,predicted,pulse,Step,current);
                if(!next.IsFinite)return false;
                foreach(var edge in scene.Query(hull,predicted.Position,next.Position,i*Step,Step,Margin))
                    if(!Safe(predicted.Position,next.Position,edge,i*Step,Step))return false;
                predicted=next;
                if(i>=drive+4 && predicted.Velocity.LengthSquared()<=.01f)return true;
            }
            return false;
        }
    }
}
