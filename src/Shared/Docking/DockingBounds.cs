using System.Numerics;
namespace EnhancedAutopilot.Prototype;

// Broad phase for the exact alignment forecasts. All swept hulls are retained;
// distant rooms must not consume the local collision edge budget.
internal readonly record struct DockingBounds(Vector2 Min,Vector2 Max)
{
    public bool IsFinite=>float.IsFinite(Min.X) && float.IsFinite(Min.Y) && float.IsFinite(Max.X) && float.IsFinite(Max.Y);
    public bool Intersects(Vector2 min,Vector2 max)=>max.X>=Min.X && min.X<=Max.X && max.Y>=Min.Y && min.Y<=Max.Y;
    public bool Contains(Vector2 point)=>point.X>=Min.X && point.X<=Max.X && point.Y>=Min.Y && point.Y<=Max.Y;
    public static DockingBounds Build(PhysicsModel model,PhysicsState state,ReadOnlySpan<Vector2> hull,DockingGeometry geometry,bool combat,Vector2? transit=null,float closingTrim=0,float? waitingTrim=null)
    {
        Vector2 localMin=new(float.PositiveInfinity),localMax=new(float.NegativeInfinity);
        foreach(var p in hull){localMin=Vector2.Min(localMin,p);localMax=Vector2.Max(localMax,p);}
        Vector2 min=state.Position+localMin,max=state.Position+localMax;
        if(transit is {} aim)
        {
            // Include the complete requested leg, not only three seconds of a
            // command aimed at the port on the other side of the station.
            min=Vector2.Min(min,aim+localMin);max=Vector2.Max(max,aim+localMax);
        }
        if(model.CanPredict && state.IsFinite)
        {
            if(transit is {} leg && !waitingTrim.HasValue)
            {
                bool Include(Vector2 from,Vector2 to,float time,float duration)
                {
                    min=Vector2.Min(min,to+localMin);max=Vector2.Max(max,to+localMax);
                    return true;
                }
                var snapshot=new PhysicsSnapshot(model,state);
                geometry.ApproachConflict(snapshot,leg,false,Include);
                geometry.ApproachConflict(snapshot,leg,true,Include);
                geometry.ApproachConflict(snapshot,leg,false,Include,brakeNormal:true);
            }
            for(int stage=0;stage<(waitingTrim.HasValue?4:closingTrim>0?3:2);stage++)
            {
                var forecast=state;
                for(int i=0;i<12;i++)
                {
                    var pose=geometry.After(i*.25f);
                    var command=stage>=2 && waitingTrim is {} hold?
                        pose.WaitingCommand(model,forecast,stage==2?hold:0):
                        pose.Command(model,forecast,stage>0,stage==2?closingTrim:0);
                    forecast=PhysicsPredictor.Step(model,forecast,command,.25f);
                    min=Vector2.Min(min,forecast.Position+localMin);max=Vector2.Max(max,forecast.Position+localMax);
                }
            }
            // Include the full stop tail, and in combat every cardinal/diagonal command.
            int count=combat?9:1;
            ReadOnlySpan<Vector2> offsets=[new(60,0),new(60,35),new(60,-35),new(0,35),new(0,-35),new(-60,35),new(-60,-35),new(-60,0)];
            for(int candidate=0;candidate<count;candidate++)
            {
                if(candidate>0)
                {
                    // Tactical scoring also forecasts three seconds of continued thrust.
                    var tactical=state;
                    for(int i=0;i<12;i++)
                    {
                        tactical=PhysicsPredictor.Step(model,tactical,RouteFollower.Command(model,tactical,offsets[candidate-1]),.25f);
                        min=Vector2.Min(min,tactical.Position+localMin);max=Vector2.Max(max,tactical.Position+localMax);
                    }
                }
                var forecast=state;
                Vector2 initial=candidate==0?PhysicsPredictor.BrakeCommand(model,state):RouteFollower.Command(model,state,offsets[candidate-1]);
                int quiet=0;
                for(int i=0;i<100;i++)
                {
                    var command=i<4?initial:PhysicsPredictor.BrakeCommand(model,forecast);
                    forecast=PhysicsPredictor.Step(model,forecast,command,.25f);
                    min=Vector2.Min(min,forecast.Position+localMin);max=Vector2.Max(max,forecast.Position+localMax);
                    quiet=i>=4 && forecast.Velocity.LengthSquared()<.0225f?quiet+1:0;
                    if(quiet>=5)break;
                }
            }
        }
        // Fixtures are indexed at their present location. Include geometry
        // about to enter the swept region from the moving carrier.
        var shift=geometry.PortVelocity*3;
        return new(min-Vector2.Max(shift,Vector2.Zero)-new Vector2(.5f),
            max-Vector2.Min(shift,Vector2.Zero)+new Vector2(.5f));
    }
}
