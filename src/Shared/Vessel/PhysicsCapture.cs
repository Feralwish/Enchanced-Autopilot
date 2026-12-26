using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Vector2 = System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static class PhysicsCapture
{
    // Retain the previous capture's sets. Equal tank volumes alone cannot
    // distinguish a different shuttle or a pump now covering another room.
    internal sealed class BallastHistory
    {
        internal readonly BallastInflow Inflow=new();
        private Steering? owner;
        private ControlCalibration? calibration;
        private HashSet<Submarine>? vessels;
        private HashSet<Hull>? tanks;
        private HashSet<Pump>? pumps;
        private Hull[]? hulls;

        internal void Reset()
        {
            Inflow.Reset();owner=null;calibration=null;vessels=null;tanks=null;pumps=null;hulls=null;
        }
        internal void Observe(Steering helm,ControlCalibration? profile,HashSet<Submarine> connected,
            Hull[] rooms,HashSet<Hull> ballast,HashSet<Pump> wired,PhysicsSnapshot snapshot)
        {
            bool same=ReferenceEquals(owner,helm) && ReferenceEquals(calibration,profile) &&
                vessels!.SetEquals(connected) && tanks!.SetEquals(ballast) && pumps!.SetEquals(wired) &&
                hulls!.SequenceEqual(rooms);
            float outward=0;
            foreach(var pump in wired)
                if(pump.Item.CurrentHull is {} room && ballast.Contains(room))
                    outward+=BallastCoverage.ObservedDrain(pump);
            Inflow.Observe(snapshot,Timing.TotalTime,same,pumpingOut:outward>0);
            owner=helm;calibration=profile;vessels=connected;tanks=ballast;pumps=wired;hulls=rooms;
        }
    }

    /// <summary>Read-only capture: never operates equipment or writes native physical state.</summary>
    public static PhysicsSnapshot Capture(Steering steering, Submarine vessel) =>
        CaptureForNavigation(steering, vessel, null, null);

    internal static PhysicsSnapshot CaptureForNavigation(Steering steering, Submarine vessel, StartupPowerReadings? power,
        ControlCalibration? calibration)=>CaptureForMotion(steering,vessel,power,calibration,null);

    internal static PhysicsSnapshot CaptureForMotion(Steering steering, Submarine vessel, StartupPowerReadings? power,
        ControlCalibration? calibration,BallastHistory? history)
        => CaptureCore(steering,vessel,power,calibration,history,null);

    internal static PhysicsSnapshot CaptureTrial(Steering steering,Submarine vessel,Connection[]? levels)
        => CaptureCore(steering,vessel,null,null,null,levels);

    private static PhysicsSnapshot CaptureCore(Steering steering,Submarine vessel,StartupPowerReadings? power,
        ControlCalibration? calibration,BallastHistory? history,Connection[]? trialLevels)
    {
        var connected = vessel.GetConnectedSubs().ToHashSet();
        connected.Add(vessel);
        // The entire tow contributes mass, water and drag. Only actuators in
        // the helm's fleet participate in calibration and available thrust.
        var controlled=connected.Count==1 ? connected :
            connected.Where(sub=>sub==vessel || AutopilotScope.SameFleet(vessel,sub)).ToHashSet();
        float mass = connected.Sum(s => s.PhysicsBody?.Mass ?? 0);
        var hulls = Hull.HullList.Where(h => h.Submarine != null && connected.Contains(h.Submarine) &&
            h.Submarine.PhysicsBody?.BodyType == FarseerPhysics.BodyType.Dynamic).ToArray();
        float totalVolume = hulls.Sum(h => h.Volume), totalWater = hulls.Sum(h => h.WaterVolume);
        float force = 0, weightedFraction = 0, verticalFraction = 0;
        var engineForces = calibration==null ? null : new Dictionary<Engine,float>();
        var wiringX=ControlWiring.Recipients(steering,"velocity_x_out",out string controlX);
        var wiringY=ControlWiring.Recipients(steering,"velocity_y_out",out string controlY);
        if(trialLevels!=null)wiringY=trialLevels;
        bool needsCalibration=calibration==null &&
            (ControlWiring.NeedsCalibration(steering,"velocity_x_out",controlled) ||
             ControlWiring.NeedsCalibration(steering,"velocity_y_out",controlled));
        if (calibration != null)
        {
            wiringX = calibration.DriveInputs; wiringY = calibration.BallastInputs;
            controlX = controlY = "Measured actuator response";
        }
        int engineCount=0,pumpCount=0;bool engineNoPower=false,pumpNoPower=false;
        // Tactical's adapter has no physical power pin. The installed Sonar
        // is the powered device that keeps the Tactical terminal operational.
        Powered helmSupply = steering is TacticalHelm && steering.sonar is {} sonar ? sonar : steering;
        float helmMinimum = helmSupply.MinVoltage, helmVoltage = helmSupply.Voltage;
        var helmGrid = power != null && helmMinimum > 0 && helmMinimum < 1 &&
            helmVoltage < helmMinimum + (1 - helmMinimum) * .7f ? helmSupply.powerIn?.Grid : null;
        var helmSource = StartupPowerReadings.DemandSource(helmGrid);
        float driveRating = 0, driveDraw = 0;
        var rejected=new List<string>();
        var seenEngines = new HashSet<Engine>();
        var coverage=new BallastCoverage();
        var brake=calibration?.BrakingInput;
        for(int index=0;index<wiringX.Length+(brake==null?0:1);index++)
        {
            bool assistance=index==wiringX.Length;
            var connection=assistance?brake!:wiringX[index];
            if (connection.Name != "set_force" || !controlled.Contains(connection.Item.Submarine)) continue;
            var engine = connection.Item.GetComponent<Engine>();
            if(!assistance && engine!=null){engineCount++;if(engine.Item.Removed||engine.Item.Condition<=0||!engine.IsActive)rejected.Add($"Engine {engine.Item.ID}: removed/broken/inactive");}
            if (engine == null || !seenEngines.Add(engine) || engine.Item.Removed || engine.Item.Condition <= 0 || !engine.IsActive) continue;
            if (helmGrid != null && engine.powerIn?.Grid is {} grid && engine.PowerConsumption > 0)
            {
                var source = grid == helmGrid ? helmSource : StartupPowerReadings.DemandSource(grid);
                if (source.Grid == helmSource.Grid)
                {
                    driveRating += engine.PowerConsumption * source.Ratio;
                    driveDraw += engine.CurrPowerConsumption * source.Ratio;
                }
            }
            float voltage = engine.MinVoltage <= 0 ? 1 : Math.Clamp(assistance?engine.Voltage:power?.Read(engine) ?? engine.Voltage, 0, 2);
            if(assistance && (!float.IsFinite(voltage) || voltage<engine.MinVoltage || !float.IsFinite(engine.Force)))continue;
            if (engine.MinVoltage > 0 && voltage < engine.MinVoltage)
            {engineNoPower=true;rejected.Add($"Engine {engine.Item.ID}: voltage={engine.Voltage}, min={engine.MinVoltage}");continue;}
            float condition = engine.Item.MaxCondition > 0 ? engine.Item.Condition / engine.Item.MaxCondition : 0;
            // The next native Steering signal sets Engine.User to this sender.
            var user = assistance?engine.User:steering.user;
            float skill = user == null ? 1 : .5f + 1.5f * MathF.Sqrt(Math.Max(0, user.GetSkillLevel(Tags.HelmSkill)) / 100);
            float available = engine.Item.StatManager.GetAdjustedValueMultiplicative(ItemTalentStats.EngineMaxSpeed, engine.MaxForce) *
                10 * MathF.Pow(voltage, 2f / 3) * skill;
            var repair = engine.Item.GetComponent<Repairable>();
            if (repair?.IsTinkering == true) available *= 1 + repair.TinkeringStrength * 1.5f;
            available = engine.Item.StatManager.GetAdjustedValueMultiplicative(ItemTalentStats.EngineSpeed, available);
            available *= .5f + 1.5f * condition;
            if (!float.IsFinite(available) || available < 0) continue;
            var direction=DriveDirection.World(engine);
            if(engineForces==null)force+=available*direction.X*(vessel.FlippedX?-1:1);
            else if(!assistance)engineForces[engine]=available;
            float actual=available*engine.Force/100;
            weightedFraction+=actual*direction.X;
            verticalFraction+=actual*direction.Y;
        }
        if (power != null)
            power.HelmPowerFraction = helmSource.Grid == null || helmSource.Ratio <= 0 ? 1 :
                HelmPowerBudget.Fraction(helmVoltage / helmSource.Ratio, helmMinimum / helmSource.Ratio,
                    helmSource.Grid.Power, helmSource.Grid.Load, driveDraw, driveRating);
        var seenPumps = new HashSet<Pump>();
        foreach (var connection in wiringY)
        {
            if ((connection.Name != "set_targetlevel" && (calibration==null || connection.Name!="set_speed")) ||
                !controlled.Contains(connection.Item.Submarine)) continue;
            var pump = connection.Item.GetComponent<Pump>();
            if(pump==null || !seenPumps.Add(pump))continue;
            pumpCount++;
            if(!BallastCoverage.CanCommand(pump))
            {
                rejected.Add($"Pump {pump.Item.ID}: removed={pump.Item.Removed}, condition={pump.Item.Condition}, active={pump.IsActive}, disabled={pump.Disabled}, hijacked={pump.Hijacked}, hull={pump.Item.CurrentHull?.ID}");
                continue;
            }
            float voltage = pump.PowerConsumption<=0 || pump.MinVoltage<=0 ? 1 :
                BallastCoverage.Voltage(pump,power?.Read(pump)??pump.Voltage);
            if(voltage<=0)
            {
                pumpNoPower=true;
                rejected.Add($"Pump {pump.Item.ID}: no voltage");
                coverage.Include(pump,0,true,hulls);
                continue;
            }
            float available = pump.MaxFlow * voltage * 60;
            var repair = pump.Item.GetComponent<Repairable>();
            if (repair?.IsTinkering == true) available *= 1 + repair.TinkeringStrength * 4;
            available = pump.Item.StatManager.GetAdjustedValueMultiplicative(ItemTalentStats.PumpSpeed, available);
            available *= .5f + .5f * pump.Item.Condition / pump.Item.MaxCondition;
            coverage.Include(pump,available*(calibration?.PumpFlowFraction(pump)??1),false,hulls);
        }
        float pumpFlow=calibration?.SetBallastCoverage(coverage)==false?0:coverage.Flow;
        var ballastHulls=coverage.Tanks;
        float ballastVolume = ballastHulls.Sum(h => h.Volume), ballastWater = ballastHulls.Sum(h => h.WaterVolume);
        float dragX = 0, dragY = 0;
        foreach (var submarine in connected)
        {
            float carriedMass = 0;
            var body = submarine.PhysicsBody?.FarseerBody;
            for (var edge = body?.JointList; edge != null; edge = edge.Next)
            {
                var other = edge.Joint.BodyA == body ? edge.Joint.BodyB : edge.Joint.BodyA;
                if (other.UserData is Limb limb) carriedMass += limb.character.Mass;
            }
            float bodyMass = submarine.PhysicsBody?.Mass ?? 0;
            dragX += Math.Clamp(.01f + carriedMass / 5000, 0, .1f) * bodyMass;
            dragY += Math.Clamp(.05f + carriedMass / 5000, 0, .1f) * bodyMass;
        }
        float? ahead=null,astern=null;
        float up=0,down=0;
        if(calibration!=null)
        {
            (ahead,astern)=calibration.DriveForces(engineForces!);
            force=Math.Min(ahead.Value,astern.Value);
            // A flow-driven assistant follows the tank error. With no
            // controllable water volume, Encode cannot command this lift.
            if(calibration.HasVerticalDrive && (!calibration.LiftFollowsFlow || ballastVolume>0))
            {
                up=calibration.VerticalCapacity(engineForces!,false);
                down=calibration.VerticalCapacity(engineForces!,true);
            }
        }
        var model = new PhysicsModel
        {
            Mass = mass, HorizontalForce = needsCalibration ? 0 : force, TotalHullVolume = totalVolume,
            LiftFollowsFlow=calibration?.LiftFollowsFlow??false,
            SignalDelayX=calibration?.SignalDelayX??0, SignalDelayY=calibration?.SignalDelayY??0,
            ForwardForce=ahead, ReverseForce=astern, UpForce=up, DownForce=down,
            ResidualLiftScale=calibration?.VectorRating(engineForces!)??0,
            CoupledDrive=calibration?.CoupledDrive,
            LiftResponse=up>0 || down>0 ? calibration?.SnapshotLift(engineForces!) : null,
            FixedWaterVolume = Math.Max(0, totalWater - ballastWater), BallastVolume = ballastVolume,
            PumpFlowPerSecond = pumpFlow, NeutralBallastLevel = calibration?.DepthNeutral(steering.NeutralBallastLevel)??steering.NeutralBallastLevel,
            MinimumBallastTarget = calibration?.MinimumBallast ?? 0,
            MaximumBallastTarget = calibration?.MaximumBallast ?? 1,
            DragX = mass > 0 ? dragX / mass : .01f,
            DragY = mass > 0 ? dragY / mass : .05f
        };
        bool liftOnly=calibration is {HasVerticalDrive:true,BallastInputs.Length:0};
        string problem=needsCalibration ? ControlReadiness.CalibrationRequired :
            coverage.PartialPowerProblem(model) is {} partialPower ? partialPower :
            liftOnly && (up<=0 || down<=0) && engineNoPower ? ControlReadiness.EnginePower :
            ControlReadiness.Resolve(model,engineCount,pumpCount,engineNoPower,pumpNoPower,controlX,controlY,
            ControlWiring.Unsupported(steering,"velocity_x_out"),ControlWiring.Unsupported(steering,"velocity_y_out"));
        ControlWiring.Report(steering,problem,$"X: {controlX}; Y: {controlY}; engines={engineCount}; pumps={pumpCount}; "+string.Join("; ",rejected));
        var position = ConvertUnits.ToSimUnits(vessel.WorldPosition);
        float horizontalScale=model.ForceFor(weightedFraction);
        float verticalScale=model.MeasuredLiftScale(verticalFraction);
        var snapshot=new PhysicsSnapshot(model, new PhysicsState(new Vector2(position.X, position.Y),
            new Vector2(vessel.Velocity.X, vessel.Velocity.Y), totalWater,
            horizontalScale>0 ? weightedFraction/horizontalScale : 0, verticalScale>0 ? verticalFraction/verticalScale : 0));
        if(problem.Length==0)history?.Observe(steering,calibration,connected,hulls,ballastHulls,seenPumps,snapshot);
        else history?.Reset();
        return snapshot;
    }

}
