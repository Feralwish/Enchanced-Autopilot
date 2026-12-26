using Barotrauma;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal sealed class CalibrationSampleWindow
{
    internal const float StabilityTolerance = 1.5f;
    internal const double StandardLimit = 1.05;
    internal const double ExtendedLimit = 6;
    internal const double TravelLimit = 45;
    internal const float TravelMetres = 10;
    private float[]? reference;
    private double stableSince;
    internal double ResponseSeconds { get; private set; } = .4;
    internal bool AwaitingFirstResponse { get; set; }

    internal static bool RequiresTravel(XVector command) => (command.X == 0) != (command.Y == 0);

    private static float Progress(XVector command,NVector displacement) =>
        command.X != 0 ? Math.Sign(command.X)*displacement.X : Math.Sign(command.Y)*displacement.Y;

    internal static bool ReachedTravel(XVector command, NVector displacement) =>
        !RequiresTravel(command) || Progress(command,displacement)>=TravelMetres;

    // An extended pulse starts at rest. Stop early if thrust actually
    // carries the vessel backwards instead of pushing for the full timeout.
    internal static bool OppositeTravel(XVector command,NVector displacement) =>
        RequiresTravel(command) && Progress(command,displacement)< -2;

    private static bool Same(float a,float b) =>
        float.IsNaN(a) && float.IsNaN(b) || Math.Abs(a-b)<=StabilityTolerance;

    // A disconnected supply can leave the signal terminal receiving data.
    // Discard a changing input only while there has never been power or
    // physical output. NaN records the missing measurement for the fit.
    internal bool DiscardColdNoise(int index,float value)
    {
        if(reference==null || Same(reference[index],value))return false;
        reference[index]=float.NaN;
        return true;
    }

    internal bool Accept(float[] readings, double phaseTime, bool extended, bool travelConfirmed, bool directional, bool inputChanged=false)
    {
        if (phaseTime < .18) return false;
        bool stable = !inputChanged && reference != null && readings.Zip(reference).All(pair=>Same(pair.First,pair.Second));
        if (!stable)
        {
            if (reference != null)
                ResponseSeconds = Math.Max(ResponseSeconds,Math.Min(TravelLimit+1,phaseTime+.35));
            reference = readings;
            stableSince = phaseTime;
            return false;
        }
        // Two equal readings can still belong to the preceding command.
        // Allow a late first change, then respect the measured delay on
        // subsequent pulses. Keep the existing short phase timeout.
        if (!extended && phaseTime < StandardLimit-.2 &&
            (AwaitingFirstResponse || phaseTime < ResponseSeconds-.25)) return false;
        if (extended && (!travelConfirmed || !directional && phaseTime < 2.5 || phaseTime - stableSince < .6)) return false;
        Reset();
        return true;
    }

    internal void Reset() => reference = null;
}

internal sealed class CalibrationStop(double started)
{
    private const float SpeedTolerance = .08f;
    private const double StableSeconds = .75;
    private const double Timeout = 45;
    private double? settledSince;

    internal bool Observe(NVector velocity, double now)
    {
        if (!(Math.Abs(velocity.X) <= SpeedTolerance && Math.Abs(velocity.Y) <= SpeedTolerance))
        {
            settledSince = null;
            return false;
        }
        settledSince ??= now;
        return now - settledSince.Value >= StableSeconds;
    }

    internal bool Expired(double now) => now - started >= Timeout;

    internal static NVector Command(PhysicsModel model, PhysicsState state)
    {
        if (!state.IsFinite) return NVector.Zero;
        var command = PhysicsPredictor.BrakeCommand(model, state);
        // The wiring survey can miss actuators behind a custom circuit. Keep
        // braking through the terminal using the ship's measured velocity.
        if (!(model.HorizontalForce > 0)) command.X = -state.Velocity.X * 35;
        if (!model.HasBallast && !model.DirectVertical) command.Y = -state.Velocity.Y * 35;
        if (Math.Abs(state.Velocity.X) > SpeedTolerance && Math.Abs(command.X) < 2)
            command.X = -MathF.CopySign(2, state.Velocity.X);
        return NVector.Clamp(command, new(-35), new(35));
    }
}

internal sealed class ControlCalibrationTrial
{
    // Include combined commands and two neutral samples to catch coupled axes
    // and state changes. Interleaving signs keeps the trial near its start.
    private static readonly XVector[] Commands =
    {
        new(0,0), new(30,0), new(-30,0), new(0,35), new(0,-35),
        // Measure the diagonal setpoints in isolation too. A motor limiter
        // between 30 and 100 percent must not look like ballast cross-feed.
        new(48,0), new(-48,0), new(0,48), new(0,-48),
        new(100,0), new(-100,0), new(0,65), new(0,-65),
        new(48,48), new(-48,-48), new(48,-48), new(-48,48),
        new(-48,-48), new(48,48), new(0,0)
    };
    private XVector[]? customCommands;
    private XVector[] TrialCommands => customCommands??Commands;
    private bool unresolvedLimit;
    private HashSet<int>? deferredLimits;
    private (int Motor,float Command)? limitProbe;
    private const float FitTolerance = 3;
    private readonly Engine[] engines;
    private readonly BrakeAssist? brake;
    internal bool HasConditionalBrake=>brake!=null;
    private bool ProvenBrake(int i)=>brake is {Proved:true} && i<engines.Length && engines[i].Item==brake.Pin.Item;
    private readonly NVector[] directions;
    private readonly SteerableTrial?[]? mounts;
    private readonly int horizontalCount;
    private readonly Pump[] pumps;
    private readonly bool flipped;
    private readonly HashSet<Pump> speedInputs, levelInputs;
    private readonly SpeedGovernor?[] governors;
    private readonly SpeedCorrectionTrial?[] corrections;
    private readonly DepthLoopTrial? depthLoop;
    private bool Regulated(int i)=>governors?[i] is {Confirmed:true} || corrections?[i] is {Confirmed:true};
    private readonly ValveBallast?[] regulators;
    private readonly float neutralLevel;
    private int levelStep;
    private readonly bool[] acted, powered, contributed;
    private readonly float[]? initialCoast;
    private readonly (bool Positive,bool Negative)[] thrust;
    private readonly HashSet<Item> indirect;
    private readonly List<float[]> samples = new();
    private readonly Dictionary<int,float> coupling=new();
    private readonly List<byte[]> pumpModes = new();
    private byte[]? lastModes;
    private readonly CalibrationSampleWindow window = new();
    private double? reachedAt;
    private readonly SortedSet<int> review = new();
    private readonly HashSet<int> extended = new();
    private readonly Queue<int> repeats = new();
    private string? failure;
    private ControlResponseCurve? trialDrive,trialDepth;
    private readonly float hullVolume;
    private float? trialNeutral;
    internal Connection[]? TrialLevelInputs {get;private set;}
    private readonly float idleDepth;

    private int Phase => repeats.TryPeek(out int index) ? index : samples.Count;
    private bool CheckingLevel=>levelStep<3;
    private float LevelTarget=>neutralLevel*100-Command.Y*(Command.Y>=0?neutralLevel:1-neutralLevel);
    internal XVector Command => CheckingLevel ? new(0,levelStep switch
    {
        0=>-Math.Min(65,9/Math.Max(.01f,1-neutralLevel)),
        1=>Math.Min(65,9/Math.Max(.01f,neutralLevel)),
        _=>0
    }) : limitProbe is {} probe ? (probe.Motor<horizontalCount?new(probe.Command,0):new(0,probe.Command)) : TrialCommands[Phase];
    internal bool Finished => unresolvedLimit || samples.Count == TrialCommands.Length && repeats.Count == 0;
    internal bool Extended => !Finished && extended.Contains(Phase);
    internal bool LastSampleExtended { get; private set; }
    private double turningUntil;
    internal bool WaitingForTurn=>!CheckingLevel && turningUntil>CalibrationSampleWindow.StandardLimit;
    internal double PhaseLimit => CheckingLevel ? 15 : !Extended ? Math.Max(CalibrationSampleWindow.StandardLimit,turningUntil) :
        CalibrationSampleWindow.RequiresTravel(TravelDirection(Command))
            ? Math.Min(CalibrationSampleWindow.TravelLimit,(reachedAt??double.PositiveInfinity)+.8)
            : CalibrationSampleWindow.ExtendedLimit;
    internal bool HasActuators => horizontalCount>0 && (pumps.Length>0 || engines.Length>horizontalCount);
    internal bool DirectionChanged => failure is "AnalysisCalibrationChanged" or "AnalysisDriveDirectionChanged";
    private HashSet<int>? dormantRotations;
    private bool DirectionValid(int index)
    {
        var engine=engines[index];
        var heading=DriveDirection.World(engine);
        if(dormantRotations?.Contains(index)!=true && heading!=NVector.Zero &&
            NVector.DistanceSquared(heading,directions[index])<=.0004f)return true;
        // A rotating but unpowered spare cannot contribute a force curve.
        // Exclude it from this fit and let ControlCoverage watch it afterwards.
        // Returning to the initial angle must not resurrect its earlier samples.
        if(!engine.HasPower && Cold(index) && ControlStandby.Idle(engine))
        {
            (dormantRotations??=[]).Add(index);
            return true;
        }
        if(dormantRotations?.Contains(index)!=true && heading!=NVector.Zero &&
            engine.turret!=null && mounts?[index] is {} mount)
        {
            mount.Moved=true;
            return true;
        }
        return false;
    }
    internal byte DisplayStep => Command.X > 0 ? (byte)0 : Command.X < 0 ? (byte)1 : Command.Y >= 0 ? (byte)2 : (byte)3;

    internal ControlCalibrationTrial(Submarine vessel, HashSet<Submarine> connected, IEnumerable<Connection> candidates,
        Dictionary<Pump,Door[]>? valveControls=null,float neutralLevel=.5f,HashSet<Engine>? governed=null,HashSet<Engine>? feedback=null,
        ControlPaths? paths=null,Steering? receiver=null,Steering? helm=null)
    {
        if(helm!=null && paths!=null)brake=BrakeAssist.ForTrial(helm,connected,paths);
        if(receiver!=null)depthLoop=new(receiver,neutralLevel);
        flipped = vessel.FlippedX;
        var pins = candidates.Distinct().Where(c => !c.Item.Removed && connected.Contains(c.Item.Submarine)).ToArray();
        indirect=pins.Where(c=>paths?.IsDirect(c)==false).Select(c=>c.Item).ToHashSet();
        // A symmetric pair may provide drive even if each individual motor
        // points mostly up or down. Use a single traced command as the role
        // hypothesis. Aligned verifies the measured result of the entire group.
        bool Vertical(Engine e)=>paths?.DepthSource(e.Item.connections["set_force"]) ??
            Math.Abs(DriveDirection.World(e).Y)>.707107f;
        engines = pins.Where(c => c.Name == "set_force").Select(c => c.Item.GetComponent<Engine>()).OfType<Engine>()
            .Distinct().OrderBy(Vertical).ToArray();
        directions=engines.Select(DriveDirection.World).ToArray();
        horizontalCount=engines.Count(e=>!Vertical(e));
        governors=engines.Select((e,i)=>i<horizontalCount && horizontalCount>1 &&
            governed?.Contains(e)==true?new SpeedGovernor():null).ToArray();
        corrections=engines.Select((e,i)=>i<horizontalCount &&
            feedback?.Contains(e)==true && DriveDirection.IsStandard(e)?new SpeedCorrectionTrial():null).ToArray();
        HashSet<Pump> PumpInputs(string pin) => pins.Where(c => c.Name == pin && c.Item.CurrentHull != null)
            .Select(c => c.Item.GetComponent<Pump>()).OfType<Pump>().ToHashSet();
        speedInputs = PumpInputs("set_speed");
        levelInputs = PumpInputs("set_targetlevel");
        pumps = levelInputs.Union(speedInputs).ToArray();
        if(levelInputs.Count>1 && depthLoop==null)
            hullVolume=ControlCalibration.HullVolume(connected);
        this.neutralLevel=neutralLevel;
        if(engines.Length>horizontalCount && float.IsFinite(neutralLevel) &&
            (pumps.Length==0 || speedInputs.Count==0 && levelInputs.Count==pumps.Length))
        {
            // Steering remaps Y=0 to (neutral*100-50)*2. A level pump and
            // opposed drives can share this wire. Measure the actual motor
            // handoff instead of interpolating across two one-way responses.
            float stop=ControlCalibration.ZeroDepthSignal(neutralLevel);
            if(pumps.Length==0)idleDepth=stop;
            if(!Commands.Any(c=>c.X==0 && Math.Abs(c.Y-stop)<.01f))
                customCommands=[..Commands[..^1],new(0,stop),Commands[^1]];
        }
        if(engines.Any(e=>e.turret!=null))
        {
            bool? Source(Engine motor)=>paths?.DepthSource(motor.Item.connections["set_force"]);
            bool Paired(Engine motor)=>motor.AllowBackwardsThrust && Source(motor) is bool axis &&
                engines.Any(e=>e!=motor && e.turret!=null && e.AllowBackwardsThrust && Source(e)==axis);
            mounts=engines.Select(e=>e.turret!=null?new SteerableTrial(e,TrialCommands.Length,Paired(e)):null).ToArray();
        }
        regulators=pumps.Select(p=>speedInputs.Contains(p) && !levelInputs.Contains(p) &&
            valveControls!=null && valveControls.TryGetValue(p,out var doors) && doors.Length>0
                ? new ValveBallast(p,doors) : null).ToArray();
        levelStep=regulators.Any(v=>v!=null)?0:3;
        acted = new bool[engines.Length+pumps.Length];
        thrust = new (bool,bool)[engines.Length];
        powered = new bool[acted.Length];
        contributed = new bool[acted.Length];
        for(int i=horizontalCount;i<engines.Length;i++)
        {
            var motor=engines[i];
            if(motor.HasPower || ControlStandby.Idle(motor))continue;
            initialCoast??=new float[engines.Length];
            initialCoast[i]=motor.Force;
        }
    }

    // Engine.Update ramps thrust down after a supply cut. Only discount a
    // pre-existing, fading force before the first neutral reading. A new
    // pulse, a reversal or any later movement still counts for the trial.
    private void ObserveMotor(int i)
    {
        var motor=engines[i];
        powered[i]|=motor.HasPower;
        if(!powered[i] && samples.Count==0 && initialCoast!=null && initialCoast[i]!=0)
        {
            float previous=initialCoast[i],current=motor.Force;
            if(float.IsFinite(current) && previous*current>=0 && Math.Abs(current)<=Math.Abs(previous))
            {
                initialCoast[i]=Math.Abs(current)>.5f?current:0;
                return;
            }
        }
        contributed[i]|=!ControlStandby.Idle(motor);
    }

    internal string FailureDetail(string defaultReason) => failure ?? defaultReason;

    // Capture once, before the study releases its trial. These are observations
    // across the test, not the equipment state when the report is opened.
    internal string[] Evidence()
    {
        int count=engines.Length+pumps.Length;
        var lines=new string[1+count];
        string phase=unresolvedLimit?"limit-failed":Finished?"fit":CheckingLevel?"tank":
            limitProbe!=null?"limit":Extended?trialDrive==null?"travel-rejected":"travel":"sample";
        lines[0]=FormattableString.Invariant($"trial={phase} samples={samples.Count} neutral={neutralLevel:0.###} devices={count}");
        for(int i=0;i<count;i++)
        {
            bool motor=i<engines.Length;
            var item=motor?engines[i].Item:pumps[i-engines.Length].Item;
            string axis=i<horizontalCount?"X":motor?"Y":"tank";
            float first=samples.Count==0?float.NaN:samples[0][i];
            float last=samples.Count==0?float.NaN:samples[^1][i];
            lines[i+1]=FormattableString.Invariant($"trialDevice={item.ID} axis={axis} poweredSeen={powered[i]} responded={acted[i]} nonIdle={contributed[i]} firstSlot={first:0.##} lastSlot={last:0.##}");
            if(motor)
            {
                var heading=DriveDirection.World(engines[i]);
                var mount=mounts?[i];
                lines[i+1]+=FormattableString.Invariant($" turn={mount?.Moved==true} vector={mount?.Vector==true} startXY={directions[i].X:0.###},{directions[i].Y:0.###} nowXY={heading.X:0.###},{heading.Y:0.###} target={engines[i].lastReceivedTargetForce:0.##} force={engines[i].Force:0.##}");
            }
        }
        return lines;
    }

    // The target pin proves delivery only. A reversible motor must have
    // produced thrust in every direction used to build its inverse.
    private bool Responded(int index,float target) =>
        target>2 ? thrust[index].Positive : target< -2 ? thrust[index].Negative : true;

    // Preliminary inverse for the extended test only. Use independent,
    // settled pulses on the two sides of zero. It is never persisted and
    // cannot substitute for diagonal verification or final calibration.
    private ControlResponseCurve? TrialAxis(bool depth,bool tank=false)
    {
        var commands=TrialCommands;
        var rows=Enumerable.Range(0,Math.Min(samples.Count,commands.Length-1))
            .Where(i=>(depth?commands[i].X:commands[i].Y)==0).ToArray();
        if(rows.Length<3)return null;
        var inputs=rows.Select(i=>depth?commands[i].Y:commands[i].X).ToArray();
        var outputs=new float[inputs.Length];
        float weight=0;
        int first=tank?engines.Length:depth?horizontalCount:0;
        int last=tank?engines.Length+pumps.Length:depth?engines.Length:horizontalCount;
        float[]? tankWeights=null;
        if(tank && hullVolume>0 && engines.Length==horizontalCount && regulators.All(r=>r==null) &&
            pumps.Select((_,i)=>!acted[first+i] || pumpModes[0][i]==1).All(level=>level) &&
            ControlCalibration.GroupTanks(pumps) is {} groups)
        {
            tankWeights=ControlCalibration.TankWeights(groups,pumps.Select((p,i)=>acted[first+i]?p.MaxFlow:0).ToArray());
            trialNeutral=ControlCalibration.LevelReference(neutralLevel,hullVolume,tankWeights,samples[0][first..last]);
            if(!(trialNeutral is >0 and <1))return null;
        }
        for(int index=first;index<last;index++)
        {
            if(ProvenBrake(index))continue;
            if(!acted[index])
            {
                if(contributed[index])return null;
                continue;
            }
            int p=index-engines.Length;
            bool valve=tank && regulators[p] is {Confirmed:true};
            // Until the full inverse is known, do not actively brake through
            // a mixed axis, an unpowered drive, or a changing pump mode.
            if(tank ? BallastCoverage.Voltage(pumps[p],pumps[p].Voltage)<=0 :
                !engines[index].HasPower || NVector.DistanceSquared(directions[index],DriveDirection.World(engines[index]))>.0004f)
                return null;
            if(!valve)
                for(int i=1;i<samples.Count;i++)
                    if((depth?commands[i].Y:commands[i].X)==0 &&
                       Math.Abs(samples[i][index]-samples[0][index])>FitTolerance)return null;
            float rating=tank?tankWeights?[p]??pumps[p].MaxFlow:engines[index].MaxForce;
            weight+=rating;
            for(int j=0;j<rows.Length;j++)
            {
                int row=rows[j];
                float reading=samples[row][index];
                if(tank)
                {
                    if(pumpModes[row][p]!=pumpModes[0][p])return null;
                    reading=valve?inputs[j]:pumpModes[row][p] switch
                    {
                        1=>2*((trialNeutral??neutralLevel)*100-reading),
                        2=>-reading,
                        _=>float.NaN
                    };
                }
                else
                {
                    if(!Responded(index,reading))return null;
                    var axis=DriveDirection.ForHelm(engines[index],flipped);
                    reading*=depth?axis.Y:axis.X;
                }
                outputs[j]+=rating*reading;
            }
        }
        if(!(weight>0))return null;
        for(int i=0;i<outputs.Length;i++)outputs[i]/=weight;
        var curve=ControlResponseCurve.FitActuator(inputs,outputs);
        if(tankWeights!=null && curve!=null)
            TrialLevelInputs=pumps.Where((_,i)=>tankWeights[i]>0).Select(p=>p.Item.connections["set_targetlevel"]).ToArray();
        return curve is {Minimum:< -2,Maximum:>2}?curve:null;
    }

    internal bool PrepareExtendedPass()
    {
        if(!BeginExtendedPass())return false;
        trialNeutral=null;
        TrialLevelInputs=null;
        var x=TrialAxis(false);
        var lift=TrialAxis(true);
        var tank=TrialAxis(true,tank:true);
        bool thrust=contributed.Skip(horizontalCount).Take(engines.Length-horizontalCount).Any(v=>v);
        bool pumping=contributed.Skip(engines.Length).Any(v=>v);
        var y=tank??lift;
        if(x==null || y==null || thrust && lift==null || pumping && tank==null ||
            lift!=null && tank!=null && (Math.Abs(lift.Output(tank.Command(0)))>FitTolerance ||
                lift.Output(tank.Command(tank.Maximum))<0 || lift.Output(tank.Command(tank.Minimum))>0))
        {
            failure??="AnalysisCalibrationUnstable";
            return false;
        }
        trialDrive=x;
        trialDepth=y;
        return true;
    }

    internal bool HasNeutral=>trialDrive!=null || idleDepth!=0;
    internal NVector Neutral=>new(trialDrive?.Command(0)??0,trialDepth?.Command(0)??idleDepth);

    internal string? MotionProblem()
    {
        for(int i=0;i<engines.Length;i++)
        {
            var engine=engines[i];
            if(!DirectionValid(i))return failure="AnalysisDriveDirectionChanged";
            if(!acted[i] && !ControlStandby.Idle(engine))
                return failure="AnalysisCalibrationChanged";
            if(acted[i] && !engine.HasPower)return failure="AnalysisActuatorNoPower";
        }
        for(int i=0;i<pumps.Length;i++)
        {
            var pump=pumps[i];
            if(!acted[i+engines.Length] && !ControlStandby.Idle(pump))return failure="AnalysisCalibrationChanged";
            if(acted[i+engines.Length] && BallastCoverage.Voltage(pump,pump.Voltage)<=0)
                return failure="AnalysisActuatorNoPower";
        }
        return null;
    }

    internal XVector TravelDirection(XVector command)
    {
        if(!CalibrationSampleWindow.RequiresTravel(command) || trialDrive==null || trialDepth==null)return command;
        float projected=command.X!=0?trialDrive.Output(command.X):trialDepth.Output(command.Y);
        if(Math.Abs(projected)<.01f)return XVector.Zero;
        return command.X!=0?new(projected,0):new(0,projected);
    }

    internal NVector Brake(PhysicsModel model,PhysicsState state)
    {
        var neutral=Neutral;
        if(trialDrive==null || trialDepth==null || !state.IsFinite)return neutral;
        if(trialNeutral is float level)model=model with {NeutralBallastLevel=level};
        var demand=CalibrationStop.Command(model,state);
        // TrialAxis represents level changes as twice the change in fill
        // percentage. The predictor uses the available range on each side.
        if(trialNeutral is float reference)demand.Y*=2*(demand.Y>=0?reference:1-reference);
        var encoded=new NVector(trialDrive.Command(demand.X),trialDepth.Command(demand.Y));
        return neutral+NVector.Clamp(encoded-neutral,new(-35),new(35));
    }

    // Only allow a direct-path reserve after seeing each independent
    // direction. A missing reading on the first frame is never proof.
    internal bool ProvedIdle(Connection pin,bool requireCold=false)
    {
        if(samples.Count<5 || !ControlStandby.Idle(pin))return false;
        bool drive=pin.Name=="set_force";
        int i=drive?Array.FindIndex(engines,e=>e.Item==pin.Item):Array.FindIndex(pumps,p=>p.Item==pin.Item);
        if(!drive && i>=0)i+=engines.Length;
        if(i<0 || contributed[i] || acted[i])return false;
        if(!requireCold)return true;
        if(powered[i])return false;
        if(drive)return !engines[i].HasPower;
        var pump=pumps[i-engines.Length];
        return BallastCoverage.Voltage(pump,pump.Voltage)==0;
    }

    internal ControlCalibration? DirectResponse(IEnumerable<Connection> verified,float neutral)
    {
        if(samples.Count<5 || DirectionChanged || !float.IsFinite(neutral))return null;
        // A second native input may have stayed cold throughout the trial.
        // Keep it under the same live standby guard as a dormant custom
        // branch. A powered input must still prove the reported response.
        var pins=verified.Where(p=>!ProvedIdle(p,requireCold:true)).ToArray();
        var motors=pins.Where(p=>p.Name=="set_force").Select(p=>p.Item.GetComponent<Engine>()).OfType<Engine>().Distinct().ToArray();
        var tanks=pins.Where(p=>p.Name=="set_targetlevel").Select(p=>p.Item.GetComponent<Pump>()).OfType<Pump>().Distinct().ToArray();
        if(motors.Length==0 || tanks.Length==0 || motors.Length+tanks.Length!=pins.Length)return null;
        bool Matches(int index,bool vertical)
        {
            if(index<0 || !acted[index])return false;
            for(int i=0;i<samples.Count;i++)
            {
                var command=TrialCommands[i];
                float expected=vertical?100*neutral-command.Y*(command.Y>=0?neutral:1-neutral):command.X;
                if(!float.IsFinite(samples[i][index]) || Math.Abs(samples[i][index]-expected)>FitTolerance ||
                    !vertical && !Responded(index,samples[i][index]) ||
                    vertical && pumpModes[i][index-engines.Length]!=1)return false;
            }
            return true;
        }
        if(motors.Any(m=>!DriveDirection.IsStandard(m) || !Matches(Array.IndexOf(engines,m),false)) ||
            tanks.Any(t=>!pumps.Contains(t) || !Matches(engines.Length+Array.IndexOf(pumps,t),true)))return null;
        // Exact vanilla paths only. Never extrapolate the inverse of an unknown
        // device or turn a missing motor into an invented source of thrust.
        var drive=ControlResponseCurve.Fit([-100,0,100],[-100,0,100]);
        var ballast=ControlResponseCurve.Fit([-100,0,100],[100,100*neutral,0]);
        if(drive==null || ballast==null)return null;
        var result=ControlCalibration.Create(Enumerable.Repeat(drive,motors.Length).ToArray(),
            Enumerable.Repeat(ballast,tanks.Length).ToArray(),motors,tanks,flipped,neutral,window.ResponseSeconds);
        result?.RequireValidation();
        return result;
    }

    internal bool BeginExtendedPass()
    {
        if(CheckingLevel)
        {
            failure="AnalysisActuatorUnresponsive";
            return false;
        }
        if (!HasActuators || failure is "AnalysisActuatorNoPower" or "AnalysisLiftConflict" or "AnalysisLiftNeutral" or
            "AnalysisDriveMisaligned" || DirectionChanged) return false;
        if (!Finished)
        {
            if (!extended.Add(Phase)) return false;
        }
        else
        {
            foreach (int i in review)
                if (extended.Add(i)) repeats.Enqueue(i);
            review.Clear();
            if (repeats.Count == 0) return false;
            failure = null;
        }
        window.Reset();
        reachedAt=null;
        return true;
    }

    // Some valves are only open for a few frames. Record their state between
    // the more expensive safety and stability checks.
    internal bool ObserveValves(double now)
    {
        brake?.Observe(now,trial:true);
        // A fixed axis must not move between samples. Record movement of
        // steerable drives and keep checking that cold spares remain idle.
        if(DirectionChanged)return false;
        for(int i=0;i<engines.Length;i++)
        {
            if(!DirectionValid(i))
            {
                failure="AnalysisDriveDirectionChanged";
                return false;
            }
            ObserveMotor(i);
        }
        if(!CheckingLevel)return false;
        bool ready=true;
        foreach(var regulator in regulators)
            if(regulator!=null)ready&=regulator.Observe(LevelTarget,now);
        return ready;
    }

    private bool AwaitingFirstResponse(float[] readings)
    {
        // A powered delay line can start empty or still contain the last
        // trim command. A genuine bias is measured after the bounded wait.
        bool Indirect(int i)=>indirect.Contains(i<engines.Length?engines[i].Item:pumps[i-engines.Length].Item);
        if(samples.Count==0)
        {
            // Use the ordinary bounded first-response window while the game
            // is still ramping a switched-off motor down to zero.
            if(initialCoast!=null)
                for(int i=horizontalCount;i<engines.Length;i++)
                    if(initialCoast[i]!=0 && !powered[i] && !contributed[i])return true;
            for(int i=0;i<readings.Length;i++)
            {
                if(!powered[i] || !Indirect(i))continue;
                int p=i-engines.Length;
                if(p>=0 && regulators[p] is {Confirmed:true})continue;
                float neutral=p>=0 && pumps[p].TargetLevel.HasValue?neutralLevel*100:0;
                if(!float.IsFinite(readings[i]) ||
                    Math.Abs(readings[i]-neutral)>CalibrationSampleWindow.StabilityTolerance)return true;
            }
            return false;
        }
        // On the first isolated pulse a fast native branch can mask an
        // unchanged helper behind a circuit. An idle one-way branch gets
        // the same bounded wait, never an assumption of available thrust.
        if(samples.Count is not (1 or 3))return false;
        bool depth=samples.Count==3,unchanged=false,changed=false;
        for(int i=depth?horizontalCount:0;i<(depth?readings.Length:horizontalCount);i++)
        {
            if(!float.IsFinite(readings[i]))continue;
            if(!float.IsFinite(samples[0][i]) ||
                Math.Abs(readings[i]-samples[0][i])>CalibrationSampleWindow.StabilityTolerance)
            {
                changed=true;
                continue;
            }
            if(!powered[i])continue;
            if(Indirect(i))return true;
            unchanged=true;
        }
        return unchanged && !changed;
    }

    internal bool DepthAvailable=>depthLoop?.Live??true;
    internal bool Sample(double phaseTime, bool travelConfirmed,double now=0,float speed=0,float verticalSpeed=0)
    {
        if(CheckingLevel)
        {
            if(!ObserveValves(now) || levelStep==2 && regulators.Any(v=>v is {Confirmed:false}))return false;
            levelStep++;
            return true;
        }
        brake?.Observe(now,trial:true);
        // Once the directional travel is complete, allow one final stability
        // window. A fluctuating signal must not keep thrust on for 45 seconds.
        bool directional=CalibrationSampleWindow.RequiresTravel(TravelDirection(Command));
        if(Extended && travelConfirmed && directional)reachedAt??=phaseTime;
        var current = new float[engines.Length + pumps.Length];
        var modes = new byte[pumps.Length];
        for (int i = 0; i < engines.Length; i++)
        {
            var engine = engines[i];
            if(!DirectionValid(i))
            {
                failure="AnalysisDriveDirectionChanged";
                return false;
            }
            ObserveMotor(i);
            current[i] = engine.lastReceivedTargetForce is float value ? (flipped ? -value : value) : float.NaN;
            governors[i]?.Observe(Command.X,current[i],speed,phaseTime,engine.HasPower);
            corrections[i]?.Observe(Command.X,current[i],speed,phaseTime,engine.HasPower);
            if (engine.HasPower && engine.Item.Condition > 0 && engine.lastReceivedTargetForce is float target &&
                Math.Abs(target) > 2 && target * engine.Force > 1) acted[i] = true;
        }
        for (int i = 0; i < pumps.Length; i++)
        {
            var pump = pumps[i];
            int device = engines.Length + i;
            bool available = BallastCoverage.Voltage(pump,pump.Voltage)>0;
            powered[device] |= available;
            contributed[device] |= !ControlStandby.Idle(pump);
            if(regulators[i] is {Confirmed:true})
            {
                // This is a closed-loop water level controller. Pump speed is
                // just its drain output. Its response was measured separately.
                modes[i]=1;
                acted[device]=true;
                current[device]=float.NaN;
                continue;
            }
            if (pump.TargetLevel.HasValue && levelInputs.Contains(pump)) modes[i] = 1;
            else if (!pump.TargetLevel.HasValue && speedInputs.Contains(pump)) modes[i] = 2;
            current[device] = modes[i] switch { 1 => pump.TargetLevel!.Value, 2 => pump.FlowPercentage, _ => float.NaN };
            if (available && modes[i] != 0 && BallastCoverage.CanCommand(pump) &&
                pump.CurrFlow > .01f && Math.Abs(pump.FlowPercentage) > 1) acted[device] = true;
        }
        if(depthLoop!=null && (phaseTime<.18 ||
           !depthLoop.Observe(Command.Y,verticalSpeed,pumps,current,engines.Length)))return false;
        // Keep the original samples in case later readings disprove the model.
        var readings=current;
        for(int i=0;i<governors.Length;i++)
        {
            if(!Regulated(i))continue;
            if(readings==current)readings=(float[])current.Clone();
            readings[i]=Command.X;
        }
        for(int i=0;i<readings.Length;i++)
            if(!powered[i] && !contributed[i] && !acted[i] && window.DiscardColdNoise(i,readings[i]))
                current[i]=readings[i]=float.NaN;
        // A pump can receive both set_speed and set_targetlevel. The same
        // number on these two inputs has different units and is not stability.
        bool inputChanged=false;
        if(lastModes!=null)
            for(int i=0;i<modes.Length;i++)
                if(modes[i]!=lastModes[i] && (powered[engines.Length+i] || contributed[engines.Length+i]))
                    inputChanged=true;
        lastModes=modes;
        window.AwaitingFirstResponse=AwaitingFirstResponse(readings);
        if(mounts!=null)
        {
            // A rectifier can deliver a stable magnitude during a reversal.
            // Give only a moving mount time to settle. Its slew is not a
            // signal delay on the main drive or the tank circuit.
            bool turning=false;
            foreach(var mount in mounts)turning|=mount?.Turning()==true;
            if(turning)
            {
                turningUntil=Math.Min(CalibrationSampleWindow.ExtendedLimit,phaseTime+.55);
                window.Reset();
                return false;
            }
        }
        if (!window.Accept(readings, phaseTime, Extended, travelConfirmed, directional, inputChanged)) return false;
        if(samples.Count==0 && initialCoast!=null)
            for(int i=horizontalCount;i<engines.Length;i++)
                contributed[i]|=!ControlStandby.Idle(engines[i]);
        turningUntil=0;
        // Residual thrust during a transition is not evidence that the
        // current circuit can produce that direction.
        for(int i=0;i<engines.Length;i++)
        {
            var engine=engines[i];
            if(!engine.HasPower || engine.Item.Condition<=0)continue;
            float force=flipped?-engine.Force:engine.Force;
            thrust[i].Positive|=current[i]>2 && force>.5f;
            thrust[i].Negative|=current[i]< -2 && force< -.5f;
        }
        LastSampleExtended = Extended;
        reachedAt=null;
        if(limitProbe is {} check)
        {
            ConfirmLimit(check.Motor,check.Command,current,modes);
            limitProbe=check.Command>0 ? FindLimitProbe(-1,check.Motor>=horizontalCount) : null;
            return true;
        }
        if(mounts!=null)foreach(var mount in mounts)mount?.Record(Phase);
        if (repeats.TryDequeue(out int repeated))
        {
            samples[repeated] = current;
            pumpModes[repeated] = modes;
        }
        else
        {
            samples.Add(current);
            pumpModes.Add(modes);
        }
        if(repeats.Count==0 && samples.Count is 11 or 13)RefineDrive(vertical:samples.Count==13);
        return true;
    }

    // A cold branch with a possible limiter needs fresh measurements once
    // it wakes up. Do not spend or redirect the active drive's probes on it.
    private bool DeferColdLimit(int i)
    {
        if(!Cold(i))return false;
        (deferredLimits??=new()).Add(i);
        return true;
    }

    // Keep the isolated ±48 probes for diagonal validation. If the low
    // command already reaches the measured limit, repeat just the first
    // pair at half amplitude until the linear part is observable.
    private void RefineDrive(bool vertical)
    {
        // A non-centred virtual neutral has its own probe. A line through
        // wire zero cannot describe that transfer, so keep its measured knots.
        if(vertical && (horizontalCount==engines.Length || Math.Abs(idleDepth)>.01f))return;
        int first=vertical?3:1,midpoint=vertical?7:5,endpoint=vertical?11:9;
        bool AtLimit(int i,int low,int mid,int end) =>
            Math.Abs(samples[end][i])>2 && Math.Abs(samples[end][i]-samples[low][i])<=.05f &&
            Math.Abs(samples[end][i]-samples[mid][i])<=.05f;
        for(int i=vertical?horizontalCount:0;i<(vertical?engines.Length:horizontalCount);i++)
        {
            if(ProvenBrake(i) || Regulated(i) || ColdUnmeasured(i) || Math.Abs(samples[0][i])>.01f ||
               !AtLimit(i,first,midpoint,endpoint) && !AtLimit(i,first+1,midpoint+1,endpoint+1))continue;
            if(DeferColdLimit(i))continue;
            float next=(vertical?TrialCommands[first].Y:TrialCommands[first].X)*.5f;
            // A switch may never leave its stop. Do not treat it as a
            // continuously controllable motor below a one-point command.
            if(next<1)
            {
                unresolvedLimit=true;
                failure="AnalysisCalibrationUnstable";
                return;
            }
            customCommands??=Commands.ToArray();
            customCommands[first]=vertical?new(0,next):new(next,0);
            customCommands[first+1]=vertical?new(0,-next):new(-next,0);
            repeats.Enqueue(first);
            repeats.Enqueue(first+1);
            return;
        }
        limitProbe=FindLimitProbe(1,vertical)??FindLimitProbe(-1,vertical);
    }

    // At full command, a lower endpoint alone cannot distinguish a limiter
    // from a change of slope. Check the last plausible intersection on each
    // side so a single pulse can confirm several independent plateaux.
    private (int Motor,float Command)? FindLimitProbe(int sign,bool vertical)
    {
        int first=(sign>0?1:2)+(vertical?2:0),mid=first+4,end=first+8;
        float low=vertical?TrialCommands[3].Y:TrialCommands[1].X;
        float fullStroke=vertical?65:100;
        float best=48;
        int motor=-1;
        for(int i=vertical?horizontalCount:0;i<(vertical?engines.Length:horizontalCount);i++)
        {
            if(ProvenBrake(i) || Regulated(i) || ColdUnmeasured(i) || Math.Abs(samples[0][i])>.01f)continue;
            float maximum=samples[end][i],slope=samples[mid][i]/48;
            if(Math.Abs(slope)<.01f ||
               Math.Abs(samples[first][i]-slope*low)>.05f)continue;
            float knee=maximum/slope;
            if(!(knee>48.05f && knee<fullStroke-.05f))continue;
            if(DeferColdLimit(i) || knee<=best+.05f)continue;
            motor=i;
            best=knee;
        }
        return motor>=0?(motor,best*sign):null;
    }

    // Keep the seven original profile slots. Replace an isolated ±48 sample
    // only when the new point also reproduces that independent observation
    // on every branch. Otherwise retain the measured change of slope.
    private void ConfirmLimit(int motor,float command,float[] current,byte[] modes)
    {
        bool vertical=motor>=horizontalCount;
        int mid=(command>0?5:6)+(vertical?2:0),end=mid+4;
        if(!float.IsFinite(current[motor]) || Math.Abs(current[motor]-samples[end][motor])>.05f)return;
        int[] rows=vertical?[0,3,4,7,8,11,12]:[0,1,2,5,6,9,10];
        float Stroke(int row)=>vertical?TrialCommands[row].Y:TrialCommands[row].X;
        var commands=rows.Select(r=>r==mid?command:Stroke(r)).ToArray();
        for(int i=0;i<current.Length;i++)
        {
            if(ProvenBrake(i) || ColdUnmeasured(i) || i<horizontalCount && !vertical && Regulated(i))continue;
            bool pump=i>=engines.Length;
            if(pump)
            {
                int index=i-engines.Length;
                if(modes[index]!=pumpModes[mid][index])return;
                if(regulators[index] is {Confirmed:true})continue;
            }
            if(vertical!=(i>=horizontalCount))
            {
                // This actuator is on the other axis. Preserve the isolated
                // cross-feed measurement used to verify diagonal probes.
                float expected=samples[0][i]+(current[i]-samples[0][i])*48/Math.Abs(command);
                if(!float.IsFinite(expected) || !float.IsFinite(samples[mid][i]) || Math.Abs(expected-samples[mid][i])>FitTolerance)return;
                continue;
            }
            var outputs=rows.Select(r=>r==mid?current[i]:samples[r][i]).ToArray();
            if(outputs.All(v=>v==0) && samples[mid][i]==0)continue;
            var curve=pump?ControlResponseCurve.FitActuator(commands,outputs):
                           ControlResponseCurve.FitDrive(commands,outputs,vertical?65:100);
            if(curve==null || !float.IsFinite(samples[mid][i]) || Math.Abs(curve.Output(Stroke(mid))-samples[mid][i])>.05f)return;
        }
        customCommands??=Commands.ToArray();
        customCommands[mid]=vertical?new(0,command):new(command,0);
        samples[mid]=current;
        pumpModes[mid]=modes;
    }

    internal ControlCalibration? Finish(float neutral)
    {
        if(DirectionChanged || unresolvedLimit)return null;
        if(deferredLimits!=null && deferredLimits.Any(i=>!Cold(i)))
        {
            // Do not interpolate a switch as a proportional drive if it
            // joined the trial after its limit confirmation was deferred.
            failure="AnalysisCalibrationUnstable";
            return null;
        }
        for(int i=0;i<engines.Length;i++)
        {
            if(DirectionValid(i))continue;
            failure="AnalysisDriveDirectionChanged";
            return null;
        }
        List<VectorDrive>? helpers=null;
        if(mounts!=null)
            for(int i=0;i<mounts.Length;i++)
                if(!ProvenBrake(i) && !ColdUnmeasured(i) && mounts[i]?.Fit(i,flipped,TrialCommands,samples) is {} helper)
                    (helpers??=[]).Add(helper);
        var drive = Learn(0,horizontalCount,false,out var driveIndices);
        List<int> liftIndices=[];
        var lift=horizontalCount<engines.Length?
            Learn(horizontalCount,engines.Length-horizontalCount,true,out liftIndices):[];
        if(lift==null)return null;
        List<int> ballastIndices=[];
        var ballast = pumps.Length>0?Learn(engines.Length,pumps.Length,true,out ballastIndices):[];
        if (drive == null || ballast == null) return null;
        if(liftIndices.Count==0 && ballastIndices.Count==0)
        {
            failure=powered.Skip(horizontalCount).Any(p=>p)?"AnalysisSignalMissing":"AnalysisActuatorNoPower";
            return null;
        }
        var modes = ballastIndices.SelectMany(i => pumpModes.Select(values => values[i])).Distinct().ToArray();
        if (ballastIndices.Count>0 && (modes.Length != 1 || modes[0] == 0))
        {
            failure = "AnalysisMixedPumpControl";
            return null;
        }
        foreach (int index in driveIndices.Concat(liftIndices.Select(i=>i+horizontalCount)).Concat(ballastIndices.Select(i => i + engines.Length)))
        {
            if (acted[index] && (index>=engines.Length ||
                Regulated(index) && corrections[index]?.Result.Continuous!=true ||
                samples.All(row=>Responded(index,row[index])))) continue;
            if (!powered[index])
            {
                if(index>=horizontalCount && index<engines.Length && !StandbyDrive(index))
                {
                    failure="AnalysisActuatorNoPower";
                    return null;
                }
                // Preserve the measured command curve of a switched-off auxiliary
                // for when its feed returns. Navigation weighs only available drives.
                if(index<horizontalCount && driveIndices.Any(i=>acted[i] && !Regulated(i)))continue;
                if(index>=horizontalCount && ballastIndices.Any(i=>acted[i+engines.Length]))continue;
                review.Clear();
                failure = "AnalysisActuatorNoPower";
                return null;
            }
            FlagStraight(index>=horizontalCount);
            failure = "AnalysisActuatorUnresponsive";
        }
        if (failure != null) return null;
        string? fitFailure=null;
        ControlCalibration? Fit(List<int> liftDevices,ControlResponseCurve[] responses) =>
            ControlCalibration.Create(drive, ballast, driveIndices.Select(i => engines[i]).ToArray(),
            ballastIndices.Select(i => pumps[i]).ToArray(), flipped, neutral, window.ResponseSeconds,modes.FirstOrDefault()==2,
            driveIndices.Select(i=>coupling.GetValueOrDefault(i)).ToArray(),
            ballastIndices.Select(i=>coupling.GetValueOrDefault(i+engines.Length)).ToArray(),
            ballastIndices.Select(i=>regulators[i]).ToArray(),driveIndices.Select(i=>governors[i]?.Loss??0).ToArray(),
            liftDevices.Select(i=>engines[i+horizontalCount]).ToArray(),responses,
            driveIndices.Select(i=>governors[i] is {Confirmed:true}?default:corrections[i]?.Result??default).ToArray(),
            onRejected:reason=>fitFailure=reason,hullVolume:hullVolume);
        var result=Fit(liftIndices,lift);
        if(result==null && liftIndices.Count>0 && ballastIndices.Any(i=>acted[i+engines.Length]))
        {
            // A standby thruster may receive a non-zero target at the tank's
            // neutral. Retry without only those drives proven inert throughout.
            // The measured paths still include them for ControlCoverage on wake.
            var keep=new List<int>();
            var curves=new List<ControlResponseCurve>();
            for(int i=0;i<liftIndices.Count;i++)
            {
                int device=horizontalCount+liftIndices[i];
                if(StandbyDrive(device))continue;
                keep.Add(liftIndices[i]);
                curves.Add(lift[i]);
            }
            if(keep.Count!=liftIndices.Count)result=Fit(keep,curves.ToArray());
        }
        if(result!=null && depthLoop!=null)
        {
            if(depthLoop.Finish() is not {} verified)
            {
                failure="AnalysisSecondaryBallast";
                return null;
            }
            result.FeedbackDepth=verified;
        }
        if(result!=null && mounts!=null)
        {
            if(!Balanced(driveIndices,false) || !Balanced(liftIndices,true) ||
                helpers!=null && !result.AttachVectors(helpers.ToArray()))
            {
                failure="AnalysisDriveDirectionChanged";
                return null;
            }
        }
        if (result == null)
        {
            FlagStraight(false);
            FlagStraight(true);
            failure = fitFailure??"AnalysisCalibrationUnstable";
        }
        return result;
    }

    private bool Balanced(List<int> group,bool vertical)
    {
        int start=vertical?horizontalCount:0;
        var turning=group.Select(i=>start+i).Where(i=>mounts![i]!=null).ToArray();
        if(!turning.Any(i=>mounts![i]!.Moved))return true;
        if(turning.Length<2)return false;
        for(int p=0;p<samples.Count;p++)
        {
            float cross=0,authority=0;
            foreach(int i in turning)
            {
                var d=mounts![i]!.At(p);
                float along=vertical?d.Y:d.X;
                var final=DriveDirection.World(engines[i]);
                if(along*(vertical?final.Y:final.X)<=0 || Math.Abs(along)<.01f)return false;
                cross+=samples[p][i]*engines[i].MaxForce*(vertical?d.X:d.Y);
                authority+=Math.Abs(along)*engines[i].MaxForce;
            }
            if(!float.IsFinite(cross) || Math.Abs(cross)>authority*1.5f)return false;
        }
        return true;
    }

    private void FlagStraight(bool vertical)
    {
        for (int i=0;i<TrialCommands.Length;i++)
            if ((vertical ? TrialCommands[i].X : TrialCommands[i].Y)==0) review?.Add(i);
    }

    // Both the optional limit probe and the final fit must leave exactly
    // the same unmeasured, continuously idle branches to standby monitoring.
    private bool Cold(int index) =>
        powered!=null && !powered[index] && contributed?[index]==false && !acted[index];
    private bool StandbyDrive(int index) => index<engines.Length && Cold(index) &&
        !engines[index].HasPower && ControlStandby.Idle(engines[index]);
    private bool ColdUnmeasured(int index) => Cold(index) &&
        (dormantRotations?.Contains(index)==true || deferredLimits?.Contains(index)==true || samples.Any(row=>!float.IsFinite(row[index])));

    private ControlResponseCurve[]? Learn(int start, int count, bool vertical, out List<int> indices)
    {
        bool lift=vertical && start<engines?.Length;
        var commands=TrialCommands;
        float Axis(XVector command) => vertical ? command.Y : command.X;
        var straight = Enumerable.Range(0, commands.Length - 1)
            .Where(i => (vertical ? commands[i].X : commands[i].Y) == 0).ToArray();
        var inputs = straight.Select(i => Axis(commands[i])).ToArray();
        var curves = new List<ControlResponseCurve>();
        indices = new();
        for (int index = start; index < start + count; index++)
        {
            // An unmeasured helper stays under ControlCoverage's standby
            // watch. Never build an inverse from its remaining setpoints.
            if(ProvenBrake(index) || ColdUnmeasured(index) ||
                mounts!=null && index<mounts.Length && mounts[index]?.Vector==true)continue;
            if(!vertical && Regulated(index))
            {
                if(ControlResponseCurve.Fit(inputs,inputs) is not {} baseCurve)return null;
                curves.Add(baseCurve);
                indices.Add(index-start);
                continue;
            }
            if(vertical && !lift && regulators?[index-start] is {Confirmed:true})
            {
                // Only use the native level scale after measuring fill, drain
                // and settling at neutral independently in each compartment.
                var targets=inputs.Select(y=>neutralLevel*100-y*(y>=0?neutralLevel:1-neutralLevel)).ToArray();
                if(ControlResponseCurve.Fit(inputs,targets) is not {} levelCurve)return null;
                curves.Add(levelCurve);
                indices.Add(index-start);
                continue;
            }
            var outputs = straight.Select(i => samples[i][index]).Select(value=>vertical?value:Math.Clamp(value,-100,100)).ToArray();
            var curve = vertical && !lift ? ControlResponseCurve.FitActuator(inputs,outputs)
                                          : ControlResponseCurve.FitDrive(inputs,outputs,lift?65:100);
            if (curve == null)
            {
                // No inverse is needed for a branch proven quiet throughout
                // the test. Its live output is guarded by the runtime.
                if(contributed!=null && !contributed[index])continue;
                // A fixed level target can be moving water even if the data
                // never varies. Never infer inactivity from a flat trace.
                var observed = samples.Select(readings => readings[index]).Where(float.IsFinite).ToArray();
                bool speedInput=lift || vertical && pumpModes.Any(m=>m[index-start]==2);
                if (contributed!=null && contributed[index] ||
                    observed.Length > 0 && (observed.Max() - observed.Min() > FitTolerance ||
                    (!vertical || speedInput) && observed.Any(v=>Math.Abs(v)>FitTolerance)))
                {
                    FlagStraight(vertical);
                    failure = observed.Length==0?"AnalysisSignalMissing":"AnalysisCalibrationUnstable";
                    return null;
                }
                continue;
            }
            float Other(XVector command)=>vertical?command.X:command.Y;
            var cross=Enumerable.Range(0,commands.Length).Where(i=>Axis(commands[i])==0 && Other(commands[i])!=0).ToArray();
            float coefficient=ControlCoupling.Estimate(curve,cross.Select(i=>Other(commands[i])).ToArray(),
                cross.Select(i=>samples[i][index]).ToArray());
            if(lift && coefficient!=0)
            {
                if(StandbyDrive(index))continue;
                FlagStraight(false);
                failure="AnalysisCoupledControls";
                return null;
            }
            if(coupling!=null)coupling[index]=coefficient;
            bool fits = true;
            for (int i=0;i<commands.Length;i++)
            {
                float actual=samples[i][index];
                if (!vertical) actual=Math.Clamp(actual,-100,100);
                float predicted=curve.Output(Axis(commands[i]))+coefficient*Other(commands[i]);
                if (float.IsFinite(actual) && Math.Abs(Math.Clamp(predicted,-100,100)-actual)<=FitTolerance) continue;
                fits=false;
                if(StandbyDrive(index))break;
                review?.Add(i);
                failure = commands[i].X!=0 && commands[i].Y!=0 ? "AnalysisCoupledControls" : "AnalysisCalibrationUnstable";
            }
            if (!fits)
            {
                if(StandbyDrive(index))continue;
                return null;
            }
            curves.Add(curve);
            indices.Add(index - start);
        }
        if (curves.Count != 0) return curves.ToArray();
        // Empty auxiliary groups are legal if the other depth group alone
        // controls ascent and descent. Finish/Create enforce that invariant.
        if(vertical && contributed!=null && !Enumerable.Range(start,count).Any(i=>contributed[i] &&
            !(mounts!=null && i<mounts.Length && mounts[i]?.Vector==true)))return [];
        if (powered != null && !powered.Skip(start).Take(count).Any(on=>on))
            failure = "AnalysisActuatorNoPower";
        else
        {
            FlagStraight(vertical);
            failure ??= "AnalysisSignalMissing";
        }
        return null;
    }
}
