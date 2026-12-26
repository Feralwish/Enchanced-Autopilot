using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class VesselSystems
{
    private static NVector HoldForPropulsionPower(Context c,Submarine vessel,PhysicsSnapshot snapshot,
        NVector brake,bool engineMissing,bool ballastMissing)
    {
        if(c.EmergencyStopped || engineMissing==ballastMissing || !snapshot.State.IsFinite)return brake;
        var state=snapshot.State;
        if(c.PowerHoldAnchor==null && state.Velocity.LengthSquared()>.0064f)return brake;
        c.PowerHoldAnchor??=state.Position;
        // Model the available axis in isolation. Keep braking if the substitute
        // model is invalid or if its short holding trajectory is obstructed.
        var model=engineMissing?snapshot.Model with{HorizontalForce=1,ForwardForce=null,ReverseForce=null,CoupledDrive=null}:snapshot.Model with{PumpFlowPerSecond=1};
        if(!model.CanPredict)return brake;
        UpdateHull(c,vessel);
        if(c.Hull.Length<3 || !WorldSurvey.CollectObstacles(c,vessel,state,model))return brake;
        var alignment=c.Docking.Alignment;
        NVector[][]? ownParts=null;
        NVector Command(PhysicsState observed)
        {
            var hold=PositionKeeper.Command(model,observed,c.PowerHoldAnchor.Value);
            return engineMissing?new(0,hold.Y):new(hold.X,0);
        }
        var command=Command(state);
        for(int i=0;i<4;i++)
        {
            var next=PhysicsPredictor.Step(model,state,Command(state),.25f);
            if(!next.IsFinite || c.Edges.Any(edge =>
                !(alignment is {Valid:true,Closing:true,Transiting:false} && edge.DockingFixture
                    ? DockingController.DockMotionSafe(c,alignment,ref ownParts,state.Position,next.Position,edge,i*.25f,.25f,true)
                    : GeometrySweep.SafeMotion(c.Hull,state.Position,next.Position,edge,i*.25f,.25f,.75f))))return brake;
            state=next;
        }
        return command;
    }

    private static NVector AddStartupLoad(Steering terminal, Context c, Submarine vessel, PhysicsSnapshot snapshot,
        NVector command, bool engine, bool ballast, out StartupProbe sent)
    {
        sent = StartupProbe.None;
        var state = snapshot.State;
        if (!state.IsFinite || c.EmergencyStopped ||
            vessel.GetConnectedSubs().Any(sub => sub.PhysicsBody?.BodyType != BodyType.Dynamic || !AutopilotScope.CanCouple(vessel,sub)))
            return command;

        // A dormant distributor may need a small load even during a flood
        // hold. Do not query or advance a mission or aim for a waypoint.
        bool holding=c.Descent.Confirmed;
        var objective = !holding && c.MissionMode == true ? c.Missions.Update(terminal, vessel) : null;
        if (!holding && c.MissionMode == true && (c.Missions.WaitingForSelection ||
            objective is { AwaitingConfirmation: true } or { ConditionsMet: true } ||
            objective is { IsDelivery: false, PositionWorld: null }))
            return command;

        var alignment=holding?null:c.Docking.Alignment;
        NVector goal = holding ? state.Position : alignment is {Valid:true} && !alignment.Transiting
            ? (alignment.WaitingPose??alignment.ClosingPose??alignment.Geometry).Goal(alignment.Closing)
            : c.Route.TravelNodes is { Length: > 0 } nodes ? nodes[Math.Clamp(c.Route.Progress.GeometryIndex, 0, nodes.Length - 1)] :
            c.Return?.CurrentGoal ?? GameVector.Num(ConvertUnits.ToSimUnits(c.MissionMode == true
                ? objective?.PositionWorld ?? Level.Loaded.EndExitPosition
                : terminal.SteeringPath?.CurrentNode?.WorldPosition ?? Level.Loaded.EndExitPosition));
        var route = goal - state.Position;
        if (!PhysicsPredictor.Finite(route)) return command;

        UpdateHull(c, vessel);
        if (c.Hull.Length < 3 || !WorldSurvey.CollectObstacles(c, vessel, state, snapshot.Model)) return command;
        if (c.Threats.Any(threat => threat.Aggressive &&
            ThreatClearance.Distance(c.Hull, threat.Position - state.Position) < threat.Radius + 10))
            return command;

        const float clearance = 3;
        float crewRadius = c.Hull.Max(point => point.Length()) + clearance;
        if (Character.CharacterList.Any(character => !character.Removed && !character.IsDead &&
            character.IsHuman && character.CurrentHull == null &&
            NVector.DistanceSquared(GameVector.Num(ConvertUnits.ToSimUnits(character.WorldPosition)), state.Position) < crewRadius * crewRadius))
            return command;

        var probe = command;
        var displacement = state.Velocity * clearance;
        bool verticalMotor=false;
        if (engine)
        {
            var m=snapshot.Model;
            float x=c.Output.Calibration is {} map
                ? map.StartupDirection(m.ForceFor(1),m.ForceFor(-1),route.X,state.Velocity.X)
                : StartupPowerCommand.MotorProbe(m.ForceFor(1),m.ForceFor(-1),route.X,state.Velocity.X);
            if(c.Output.Calibration is {HasVerticalDrive:true,BallastInputs.Length:0})
            {
                float y=StartupPowerCommand.MotorProbe(m.UpForce,m.DownForce,route.Y,state.Velocity.Y);
                if(y!=0)
                {
                    verticalMotor=true;
                    probe.Y=MathF.CopySign(StartupPowerCommand.RecoveryEnginePercent,y);
                    displacement.Y=StartupPowerCommand.Preview(state.Velocity.Y,probe.Y);
                }
            }
            engine=x!=0;
            if(engine)
            {
                probe.X=x;
                displacement.X=StartupPowerCommand.Preview(state.Velocity.X, probe.X);
            }
        }
        ballast&=snapshot.Model.BallastVolume>0;
        if (ballast)
        {
            var model = snapshot.Model;
            float neutral = model.NeutralBallastLevel;
            float fill = Math.Clamp((state.WaterVolume - model.FixedWaterVolume) / model.BallastVolume, 0, 1);
            float target = StartupPowerCommand.BallastTarget(route.Y, state.Velocity.Y, fill, neutral);
            if(holding && (state.Velocity.Y<0 || model.FixedWaterVolume>=.07f*model.TotalHullVolume))
                target=Math.Min(fill,target);
            ballast = Math.Abs(fill - target) > .001f;
            probe.Y = target < neutral ? 100 * (neutral - target) / neutral :
                target > neutral ? -100 * (target - neutral) / (1 - neutral) : 0;
            if (ballast) displacement.Y = StartupPowerCommand.Preview(state.Velocity.Y, fill - target);
        }

        // Check the commanded direction, including residual drift. A wall behind
        // the vessel or above a horizontal departure does not block the pulse.
        var coast = state.Position + state.Velocity * .4f;
        NVector[][]? ownParts=null;
        bool Clear(NVector end,float seconds) => c.Edges.All(edge =>
            alignment is {Valid:true,Closing:true,Transiting:false} && edge.DockingFixture
                ? DockingController.DockMotionSafe(c,alignment,ref ownParts,state.Position,end,edge,0,seconds,true)
                : GeometrySweep.SafeMotion(c.Hull,state.Position,end,edge,0,seconds,.75f));
        if(!(engine || ballast || verticalMotor) || !Clear(coast,.4f))return command;
        var targets=(engine?StartupProbe.Drive:0) | (verticalMotor?StartupProbe.Lift:0) |
            (ballast?StartupProbe.Pump:0);
        if(verticalMotor)
        {
            // Validate the combined short pulse. A clear horizontal path does
            // not imply the same clearance above/below the vessel.
            var shortDrift=state.Velocity;
            shortDrift.Y=StartupPowerCommand.Preview(state.Velocity.Y,probe.Y,.25f,1);
            if(engine)
            {
                probe.X=MathF.CopySign(StartupPowerCommand.RecoveryEnginePercent,probe.X);
                shortDrift.X=StartupPowerCommand.Preview(state.Velocity.X,probe.X,.25f,1);
            }
            if(!Clear(state.Position+shortDrift,1))return command;
            sent=targets;
            return probe;
        }

        // Wake a demand-fed engine without requesting a travel-sized movement
        // beside an outpost. Prefer the braking/toward-route direction.
        if(engine)
        {
            float direction=MathF.Sign(probe.X);
            bool bothCold=Math.Abs(probe.X)>StartupPowerCommand.RecoveryEnginePercent;
            foreach(float sign in bothCold && Math.Abs(state.Velocity.X)<.05f?new[]{direction,-direction}:new[]{direction})
            {
                NVector limited=probe;
                limited.X=sign*StartupPowerCommand.RecoveryEnginePercent;
                var shortDrift=state.Velocity;
                shortDrift.X=StartupPowerCommand.Preview(state.Velocity.X,limited.X, .25f, 1);
                if(ballast)shortDrift.Y=displacement.Y/3;
                if(!Clear(state.Position+shortDrift,1))continue;
                sent=targets;
                return limited;
            }
        }
        // Only the short, collision-checked pulse is allowed during a pause.
        if(holding && engine)return command;
        if(!Clear(state.Position+displacement,3))return command;
        sent=targets;
        return probe;
    }
}
