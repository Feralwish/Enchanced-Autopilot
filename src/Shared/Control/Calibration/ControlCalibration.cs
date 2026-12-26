using Barotrauma;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// A distributor can report zero volts as soon as the verification pulse
// ends. Only the power model knows whether that same branch carried load.
internal interface IIdleSupply
{
    bool Confirmed(Engine engine);
    bool Confirmed(Pump pump);
}

// A pump controls its linked water volume. With no live branch, keep the
// volume of the cold group for demand-start pulses, but never invent flow.
internal sealed class BallastCoverage
{
    private readonly HashSet<Hull> active=new();
    private HashSet<Hull>? idle;
    private readonly List<Hull> linked=new();
    private readonly Dictionary<Pump,float> driving=new();
    internal HashSet<Hull> Tanks => active.Count!=0 || idle==null ? active : idle;
    // A cold pump sharing a tank with a working pump removes no authority.
    // With no active pump the regular cold-start path already handles demand.
    internal string? PartialPowerProblem(PhysicsModel model)
    {
        if(active.Count==0 || idle==null || idle.IsSubsetOf(active) ||
            !model.CanPredict || model.CanControlDepth())return null;
        // Request a restart only if those specific cold tanks can restore
        // control. Move their water out of the fixed load in this estimate.
        float volume=model.BallastVolume,water=model.FixedWaterVolume;
        foreach(var tank in idle)
        {
            if(active.Contains(tank))continue;
            volume+=tank.Volume;
            water-=tank.WaterVolume;
        }
        var restored=model with{BallastVolume=volume,FixedWaterVolume=Math.Max(0,water)};
        return restored.CanControlDepth()?ControlReadiness.BallastPower:ControlReadiness.InsufficientDepth;
    }
    internal float Rate(Pump pump) => driving.GetValueOrDefault(pump);
    internal float Flow { get; private set; }

    // Pump.ReceiveSignal ignores every command while the pump is hijacked.
    // Update also requires an active, working device inside a hull.
    internal static bool CanCommand(Pump pump) =>
        !pump.Item.Removed && pump.Item.Condition>0 && pump.IsActive && !pump.Disabled &&
        !pump.Hijacked && pump.Item.CurrentHull!=null;

    // Pump.Update uses partial voltage even below MinVoltage. HasPower is
    // the UI threshold and is not the physical flow cutoff.
    internal static float Voltage(Pump pump,float voltage) =>
        pump.PowerConsumption<=0 || pump.MinVoltage<=0 ? 1 :
        float.IsFinite(voltage)?Math.Clamp(voltage,0,2):0;

    // CurrFlow already includes the effect of voltage. Its magnitude is unsigned.
    internal static float ObservedDrain(Pump pump) =>
        CanCommand(pump) && pump.IsOn && Voltage(pump,pump.Voltage)>0 &&
        float.IsFinite(pump.CurrFlow) && pump.CurrFlow>.01f &&
        float.IsFinite(pump.FlowPercentage) && Math.Abs(pump.FlowPercentage)>1
            ? -MathF.CopySign(pump.CurrFlow,pump.FlowPercentage) : 0;

    internal void Include(Pump pump,float rate,bool cold,Hull[] vesselHulls)
    {
        var hull=pump.Item.CurrentHull;
        if(hull==null || !vesselHulls.Contains(hull))return;
        bool live=!cold && float.IsFinite(rate) && rate>.01f*60;
        if(!live && !cold)return;
        if(live)
        {
            if(!driving.TryAdd(pump,rate))return;
            Flow+=rate;
        }
        var target=live?active:(idle??=new());
        target.Add(hull);
        linked.Clear();
        hull.GetLinkedHulls(linked,includeHiddenHulls:true);
        foreach(var member in linked)if(vesselHulls.Contains(member))target.Add(member);
    }
}

internal sealed class ControlCalibration
{
    private const float Tolerance = 4;
    internal static float ZeroDepthSignal(float neutral)
    {
        float initial=(neutral*100-50)*2;
        return initial*100/(100+Math.Abs(initial));
    }
    private readonly ControlResponseCurve drive, ballast;
    private readonly ControlResponseCurve[] engineResponses, pumpResponses;
    private readonly float[] engineCoupling, pumpCoupling;
    private readonly float[] speedLoss;
    private readonly SpeedCorrection[] corrections;
    private bool Regulated(int i)=>speedLoss[i]>0 || corrections[i].Valid && !corrections[i].Continuous;
    private bool CompensateDrive=>corrections.Length==1 && corrections[0].Continuous;
    private bool MatchesRegulator(int i,float speed,float low,float high,float observed)=>
        corrections[i].Valid?corrections[i].Matches(speed,low,high,observed):
        SpeedGovernor.Matches(speedLoss[i],speed,low,high,observed);
    private readonly ControlCoupling coupling;
    private ControlResponseCurve liveDrive;
    private ControlCoupling liveCoupling;
    private bool driveUnavailable;
    private readonly float neutralLevel;
    private bool physicalNeutral;
    // Pausing stops propulsion. Active holding instead balances measured
    // lift against buoyancy through PhysicsPredictor.VerticalCommand.
    private readonly float pauseTarget;
    private readonly (float Low,float High)[] engineLimits;
    private readonly float[] ballastBreakpoints;
    internal ICoupledDrive? CoupledDrive { get; private set; }
    private DriveSnapshot? driveSnapshot;
    private LiftSnapshot? liftSnapshot;
    private readonly Dictionary<Pump,float> flowFractions = new();
    private readonly double responseSeconds;
    private readonly Engine[] engines;
    private readonly Engine[] verticalEngines;
    private readonly bool[] liftSupplied;
    private readonly ControlResponseCurve[] verticalResponses;
    private readonly NVector[] directions;
    private readonly float[] liveWeights;
    private readonly float?[] measured;
    private readonly ResponseWatch[] responses;
    private float liveScale;
    private bool weightsKnown;
    private readonly Pump[] pumps;
    private readonly ValveBallast?[] regulators;
    private readonly bool flowControlled;
    private readonly Dictionary<Hull,List<int>> hullPumps;
    private readonly float[]? pumpRates;
    private readonly bool sharedTanks;
    private HashSet<Hull> ballastHulls;
    private ControlResponseCurve liveBallast;
    private float ballastCoupling;
    private bool ballastReady=true;
    private readonly bool flipped;
    private readonly Queue<(double Time, float Drive, XVector Command)> expected = new();
    private (double Time,float Drive,XVector Command) latest;
    private readonly SortedList<float,float> speedResponse = new() { [0]=0 };
    private double? mismatchDeadline;
    private float driveBias, previousSpeed;
    private double? previousFeedback;
    private double driveChangedAt;
    private double? validationStarted;
    private double? verifyDepthBy;
    internal bool PendingValidation { get; private set; }
    internal DepthLoop? FeedbackDepth {get;set;}
    internal Connection[] DriveInputs { get; private set; }
    private readonly bool turningDrive;
    private VectorDrive[] vectors=[];
    private ResponseWatch[] vectorAxes=[];
    private VectorSlew[] slews=[];
    private double? vectorMismatch;
    internal bool AttachVectors(VectorDrive[] helpers)
    {
        if(helpers.Length==0)return true;
        if(vectors.Length!=0 || pumps.Length==0 || FeedbackDepth!=null || CompensateDrive ||
            coupling.Drive!=0 || coupling.Ballast!=0 || helpers.Any(v=>!v.Valid ||
                v.Motor.Item.connections?.ContainsKey("set_force")!=true ||
                Math.Abs(PauseCommand.X*v.X)>1 || Math.Abs(PauseCommand.Y*v.Y)>1) ||
            helpers.Select(v=>v.Motor).Distinct().Count()!=helpers.Length ||
            helpers.Any(v=>engines.Contains(v.Motor) || verticalEngines.Contains(v.Motor)))return false;
        vectors=helpers;
        vectorAxes=new ResponseWatch[vectors.Length*2];
        slews=new VectorSlew[vectors.Length];
        DriveInputs=DriveInputs.Concat(vectors.Select(v=>v.Motor.Item.connections["set_force"])).ToArray();
        return true;
    }

    internal bool VectorPathsMatch(Func<Connection,byte> sources)
    {
        foreach(var v in vectors)
        {
            byte mask=sources(v.Motor.Item.connections["set_force"]);
            if(v.X>0 && (mask&1)==0 || v.Y>0 && (mask&2)==0)return false;
        }
        return true;
    }
    // Observed force only. A conditional brake is never drive authority.
    internal Connection? BrakingInput { get; set; }
    internal BrakeAssist? Brake { get; set; }
    internal Connection[] HorizontalInputs { get; }
    internal Connection[] VerticalInputs { get; }
    internal Connection[] BallastInputs { get; }
    internal bool HasVerticalDrive => verticalEngines.Length>0;
    internal float VectorRating(Dictionary<Engine,float> available)
    {
        float total=0;
        foreach(var helper in vectors)total+=available.GetValueOrDefault(helper.Motor);
        return total;
    }
    internal bool LiftFollowsFlow => HasVerticalDrive && flowControlled;
    private bool reducedHardware;
    // A relay changes the working hardware profile. A temporary power loss
    // merely changes the set of controllable tanks for the current snapshot.
    internal bool ReducedBallast=>reducedHardware || ballastHulls.Count<hullPumps.Count;
    internal void RequireDepthCheck()=>reducedHardware=true;
    // Already in terminal units. A raw zero can leave a biased speed circuit
    // pumping even while its other branch is temporarily disconnected.
    internal XVector PauseCommand { get; private set; }
    internal XVector IdleWire => FeedbackDepth is {Live:true} depth
        ? new(PauseCommand.X,depth.Send(PauseCommand.Y,out _)) : PauseCommand;
    internal float DriveFraction => Math.Min(-drive.Minimum,drive.Maximum)/100;
    internal float MinimumBallast => flowControlled ? 0 :
        (Math.Max(liveBallast.Minimum,DepthLimit(100))+liveCoupling.BallastReserve) / 100;
    internal float MaximumBallast => flowControlled ? 1 :
        (Math.Min(liveBallast.Maximum,DepthLimit(-100))-liveCoupling.BallastReserve) / 100;
    private float DepthLimit(float request)
    {
        if(FeedbackDepth is not {Live:true} depth)return request>0?0:100;
        depth.Send(request,out float reachable);
        return liveBallast.Output(reachable);
    }
    internal float PumpFlowFraction(Pump pump) => flowControlled ? flowFractions[pump] : 1;
    private float? PumpReading(Pump pump) => flowControlled
        ? pump.TargetLevel.HasValue ? null : pump.FlowPercentage
        : pump.TargetLevel;

    private ControlCalibration(ControlResponseCurve drive, ControlResponseCurve ballast, Engine[] engines, Pump[] pumps, bool flipped,
        ControlResponseCurve[] engineResponses, ControlResponseCurve[] pumpResponses, double responseSeconds, bool flowControlled, Dictionary<Hull,List<int>> hullPumps, float neutral,
        float[] engineCoupling,float[] pumpCoupling,ControlCoupling coupling,ValveBallast?[] regulators,float[] speedLoss,
        Engine[] verticalEngines,ControlResponseCurve[] verticalResponses,SpeedCorrection[] corrections,float pauseTarget)
    {
        this.drive = drive; this.ballast = ballast; this.engines = engines; this.pumps = pumps; this.flipped = flipped;
        this.engineResponses = engineResponses; this.pumpResponses = pumpResponses;
        this.engineCoupling=engineCoupling;this.pumpCoupling=pumpCoupling;this.coupling=coupling;
        liveDrive=drive;liveCoupling=coupling;neutralLevel=neutral;
        this.responseSeconds = responseSeconds;
        this.flowControlled = flowControlled;
        this.regulators=regulators;
        this.speedLoss=speedLoss;this.corrections=corrections;
        this.verticalEngines=verticalEngines;
        liftSupplied=verticalEngines.Select(m=>m.HasPower).ToArray();
        this.verticalResponses=verticalResponses;
        directions=engines.Concat(verticalEngines).Select(DriveDirection.World).ToArray();
        turningDrive=engines.Any(m=>m.turret!=null);
        liveWeights=new float[engines.Length];
        measured=new float?[engines.Length];
        responses=new ResponseWatch[engines.Length+verticalEngines.Length+pumps.Length];
        this.hullPumps=hullPumps;
        ballastHulls=new(hullPumps.Keys);
        if(!flowControlled && pumps.Length>1 && !SameLevelResponse(pumpResponses,pumpCoupling))
        {
            pumpRates=pumps.Select(p=>p.MaxFlow).ToArray();
            sharedTanks=hullPumps.Values.Any(indices=>indices.Count>1);
        }
        liveBallast=ballast;
        ballastCoupling=coupling.Ballast;
        this.pauseTarget=pauseTarget;
        var stop=coupling.Invert(drive,ballast,0,pauseTarget);
        PauseCommand = new(stop.X,stop.Y);
        if (flowControlled)
        {
            float authority = Math.Min(-ballast.Minimum, ballast.Maximum)-coupling.BallastReserve;
            float fill = ballast.Command(authority), drain = ballast.Command(-authority);
            for (int i=0;i<pumps.Length;i++)
                flowFractions[pumps[i]]=(pumpResponses[i].Output(fill)-pumpResponses[i].Output(drain))/200;
        }
        engineLimits=new (float,float)[engines.Length];
        var limits=new HashSet<float>{0};
        for (int i=0;i<engines.Length;i++)
        {
            float low=engineResponses[i].Output(drive.Command(drive.Minimum));
            float high=engineResponses[i].Output(drive.Command(drive.Maximum));
            engineLimits[i]=(low,high);
            if(engineCoupling[i]==0)continue;
            limits.Add(-65); limits.Add(65);
            foreach(float limit in new[]{-100,100})
            {
                limits.Add(Math.Clamp((limit-low)/engineCoupling[i],-65,65));
                limits.Add(Math.Clamp((limit-high)/engineCoupling[i],-65,65));
            }
        }
        ballastBreakpoints=limits.ToArray();
        HorizontalInputs = engines.Select(engine => engine.Item.connections["set_force"]).ToArray();
        var liftInputs=verticalEngines.Select(engine=>engine.Item.connections["set_force"]).ToArray();
        DriveInputs=liftInputs.Length==0?HorizontalInputs:HorizontalInputs.Concat(liftInputs).ToArray();
        BallastInputs = pumps.Select((pump,i) => pump.Item.connections[flowControlled || regulators[i]!=null ? "set_speed" : "set_targetlevel"]).ToArray();
        VerticalInputs=liftInputs.Length==0?BallastInputs:BallastInputs.Concat(liftInputs).ToArray();
    }

    // Power changes affect the active tank set, not the saved wiring profile.
    // Flow-controlled circuits use a shared stop and the current fill fraction.
    // For target-level circuits reweight the measured gains of surviving pumps.
    internal bool SetBallastCoverage(BallastCoverage coverage)
    {
        ballastHulls=coverage.Tanks;
        if(pumpRates==null)return true;
        bool changed=false;
        int count=0;
        for(int i=0;i<pumps.Length;i++)
        {
            var rate=coverage.Rate(pumps[i]);
            // A sole pump sets its tank level independently of its fill time.
            if(!sharedTanks && rate>0)rate=pumps[i].MaxFlow;
            changed|=rate!=pumpRates[i];
            pumpRates[i]=rate;
            if(rate>0)count++;
        }
        if(!changed)return ballastReady;
        weightsKnown=false;
        liveBallast=ballast;
        ballastCoupling=coupling.Ballast;
        ballastReady=true;
        if(count==0 || count==pumps.Length && !sharedTanks)return true;
        var weights=TankWeights(hullPumps,pumpRates);
        var next=Combine(pumpResponses,weights);
        var mix=coupling with {Ballast=ControlCoupling.Weighted(pumpCoupling,weights)};
        if(next==null || !mix.Stable(drive,next,neutralLevel,false) ||
            HasVerticalDrive && (mix.Ballast!=0 || verticalResponses.Any(c=>
                Math.Abs(c.Output(next.Command(pauseTarget)))>Tolerance)))
            return ballastReady=false;
        liveBallast=next;
        ballastCoupling=mix.Ballast;
        return true;
    }

    private static bool SameLevelResponse(ControlResponseCurve[] curves,float[] coupling)
    {
        for(int i=1;i<curves.Length;i++)
        {
            if(coupling[i]!=coupling[0] || !curves[i].SampleCommands.SequenceEqual(curves[0].SampleCommands))return false;
            foreach(var command in curves[i].SampleCommands)
                if(curves[i].Output(command)!=curves[0].Output(command))return false;
        }
        return true;
    }

    // Measure dry displacement only when fitting or restoring a level circuit.
    // Flood water is a live disturbance and must never become part of a profile.
    internal static float HullVolume(IReadOnlySet<Submarine> vessels) =>
        Hull.HullList.Where(h=>h.Submarine!=null && vessels.Contains(h.Submarine)).Sum(h=>h.Volume);

    internal static float LevelReference(float helm,float hullVolume,float[] weights,float[] levels)
    {
        if(!(helm is >=0 and <=1) || !(hullVolume>0) || !float.IsFinite(hullVolume))return helm;
        float min=float.MaxValue,max=float.MinValue,total=0;
        for(int i=0;i<weights.Length;i++)
        {
            if(!(weights[i]>0))continue;
            total+=weights[i];
            min=Math.Min(min,levels[i]);
            max=Math.Max(max,levels[i]);
        }
        // A shared setpoint still uses the native helm. Independent levels
        // can put the helm's preset entirely outside the attainable range.
        return total>0 && max-min>Tolerance ? .07f*hullVolume/total : helm;
    }

    internal float DepthNeutral(float helm)=>pumps.Length==0 || FeedbackDepth!=null || physicalNeutral ? neutralLevel : helm;

    internal static Dictionary<Hull,List<int>>? GroupTanks(Pump[] pumps)
    {
        var groups=new Dictionary<Hull,List<int>>();
        for(int i=0;i<pumps.Length;i++)
        {
            var hull=pumps[i].Item.CurrentHull;
            if(hull==null)return null;
            var group=new List<Hull>();
            hull.GetLinkedHulls(group,includeHiddenHulls:true);
            foreach(var member in group.Append(hull).Distinct())
            {
                if(!groups.TryGetValue(member,out var indices))groups[member]=indices=new();
                indices.Add(i);
            }
        }
        return groups;
    }

    internal static float[] TankWeights(Dictionary<Hull,List<int>> groups,float[] rates)
    {
        var weights=new float[rates.Length];
        foreach(var (member,indices) in groups)
        {
            float capacity=0;
            foreach(int i in indices)capacity+=rates[i];
            if(capacity<=0)continue;
            foreach(int i in indices)
                weights[i]+=member.Volume*rates[i]/capacity;
        }
        return weights;
    }

    // Physics and the encoder share the same directional authority. The
    // opposing direction may have a different limiter or a different motor.
    private float DriveOffset=>corrections[0].Gain*engines[0].Item.Submarine.Velocity.X;
    private float DriveAuthority(bool reverse)
    {
        float bias=CompensateDrive?-DriveOffset:driveBias;
        if(!float.IsFinite(bias))return 0;
        return Math.Max(0, Math.Clamp(reverse ? -liveDrive.Minimum-bias : liveDrive.Maximum+bias,
            0,100)-liveCoupling.DriveReserve);
    }

    internal float DriveCapacity(Dictionary<Engine,float> available,bool reverse)
    {
        var (forward,backward)=DriveForces(available);
        return reverse?backward:forward;
    }

    internal (float Forward,float Reverse) DriveForces(Dictionary<Engine,float> available)
    {
        RefreshDrive(available);
        if(driveUnavailable || liveScale==0)
        {
            CoupledDrive=null;
            return (0,0);
        }
        float forward=DriveAuthority(false),reverse=DriveAuthority(true);
        if(ballastBreakpoints.Length==1)return (liveScale*forward/100,liveScale*reverse/100);
        if(driveSnapshot==null || driveSnapshot.Bias!=driveBias)
        {
            // Stopping envelopes must be reachable throughout the depth stroke.
            // Actual motion uses the instantaneous force, including extra headroom
            // near level trim, where neither motor necessarily clips.
            var clipped=ClippedLimits();
            var limits=(Math.Min(liveScale*forward/100,clipped.Forward),
                        Math.Min(liveScale*reverse/100,clipped.Reverse));
            driveSnapshot=new DriveSnapshot(liveDrive,liveBallast,liveCoupling,driveBias,forward,reverse,
                limits,engineResponses,engineCoupling,(float[])liveWeights.Clone(),flowControlled);
        }
        CoupledDrive=driveSnapshot;
        return driveSnapshot.Limits;
    }

    private sealed class DriveSnapshot(ControlResponseCurve drive,ControlResponseCurve ballast,
        ControlCoupling coupling,float bias,float forward,float reverse,(float Forward,float Reverse) limits,
        ControlResponseCurve[] responses,float[] cross,float[] weights,bool flowControlled) : ICoupledDrive
    {
        internal float Bias=>bias;
        internal (float Forward,float Reverse) Limits=>limits;
        public bool UsesFlow=>flowControlled;
        public float Force(float command,float limit,float targetLevel,float flow)
        {
            // The navigation profile already scaled both force limits.
            float capacity=command<0?limits.Reverse:limits.Forward;
            if(!(capacity>0))return 0;
            float demand=command*(command<0?reverse:forward)/100*Math.Clamp(limit/capacity,0,1);
            float water=flowControlled ? flow*(Math.Min(-ballast.Minimum,ballast.Maximum)-coupling.BallastReserve)
                                       : targetLevel*100;
            var wire=coupling.Invert(drive,ballast,demand-bias,water);
            float result=0;
            for(int i=0;i<weights.Length;i++)
                result+=weights[i]*Math.Clamp(responses[i].Output(wire.X)+cross[i]*wire.Y+bias,-100,100);
            return result/100;
        }
    }

    private float VerticalWeight(Dictionary<Engine,float> available,int i)
    {
        var engine=verticalEngines[i];
        float rating=available.GetValueOrDefault(engine);
        return rating>0 && float.IsFinite(rating)?rating*DriveDirection.ForHelm(engine,flipped).Y:0;
    }

    internal ILiftResponse? SnapshotLift(Dictionary<Engine,float> available)
    {
        if(!HasVerticalDrive)return null;
        var old=liftSnapshot;
        bool changed=old==null || old.Ballast!=liveBallast;
        for(int i=0;i<verticalEngines.Length && !changed;i++)changed=old!.Weights[i]!=VerticalWeight(available,i);
        if(changed)
        {
            var weights=new float[verticalEngines.Length];
            for(int i=0;i<weights.Length;i++)weights[i]=VerticalWeight(available,i);
            liftSnapshot=new LiftSnapshot(liveBallast,flowControlled,verticalResponses,weights);
        }
        return liftSnapshot;
    }

    private sealed class LiftSnapshot(ControlResponseCurve ballast,bool flowControlled,
        ControlResponseCurve[] responses,float[] weights) : ILiftResponse
    {
        internal ControlResponseCurve Ballast=>ballast;
        internal float[] Weights=>weights;
        public float Force(float levelOrFlow)
        {
            float target=flowControlled?levelOrFlow*Math.Min(-ballast.Minimum,ballast.Maximum):levelOrFlow*100;
            float wire=ballast.Command(target);
            float force=0;
            for(int i=0;i<weights.Length;i++)force+=weights[i]*responses[i].Output(wire);
            return force/100;
        }
    }

    internal float VerticalCapacity(Dictionary<Engine,float> available,bool descending)
    {
        if(!HasVerticalDrive || !Aligned(verticalEngines,verticalResponses,flipped,true,available))return 0;
        var ballast=liveBallast;
        float target=descending?ballast.Maximum:ballast.Minimum;
        if(flowControlled)target=(descending?1:-1)*Math.Min(-ballast.Minimum,ballast.Maximum);
        var wire=ballast.Command(target);
        float force=0;
        for(int i=0;i<verticalEngines.Length;i++)
        {
            force+=VerticalWeight(available,i)*verticalResponses[i].Output(wire)/100;
        }
        return Math.Max(0,descending?-force:force);
    }

    private void RefreshDrive(Dictionary<Engine,float> available)
    {
        float sum=0;
        bool changed=!weightsKnown;
        bool sameShares=turningDrive && weightsKnown && !driveUnavailable && liveScale>0 && ballastBreakpoints.Length==1;
        float ratio=0;
        for(int i=0;i<engines.Length;i++)
        {
            // A speed-governed booster may be disconnected by its circuit
            // precisely when braking. It cannot provide guaranteed thrust.
            float rating=available.GetValueOrDefault(engines[i]);
            float weight=Regulated(i) || !float.IsFinite(rating) || rating<=0 ? 0 :
                rating*DriveDirection.ForHelm(engines[i],flipped).X;
            if(sameShares && (weight!=0 || liveWeights[i]!=0))
            {
                if(ratio==0 && liveWeights[i]!=0)ratio=weight/liveWeights[i];
                sameShares=ratio>0 && liveWeights[i]!=0 && weight/liveWeights[i]==ratio;
            }
            changed|=weight!=liveWeights[i];
            liveWeights[i]=weight;
            sum+=Math.Abs(weight);
        }
        if(!changed && !HasVerticalDrive && !turningDrive)return;
        bool driveAligned=Aligned(engines,engineResponses,flipped,false,available);
        bool liftAligned=Aligned(verticalEngines,verticalResponses,flipped,true,available);
        // A matched pair can turn every frame. When its relative shares
        // are unchanged the inverse is identical; only its scale changes.
        if((!changed || sameShares) && !driveUnavailable && driveAligned && liftAligned)
        {
            liveScale=sum;
            return;
        }
        weightsKnown=true;
        driveSnapshot=null;
        liveScale=sum;
        // Retain the nominal command map for demand-start pulses on idle feeds.
        bool idle=sum==0;
        var next=idle?drive:Combine(engineResponses,liveWeights);
        var mix=new ControlCoupling(idle?coupling.Drive:ControlCoupling.Weighted(engineCoupling,liveWeights),ballastCoupling);
        if(next==null || !mix.Stable(next,liveBallast,neutralLevel,flowControlled) ||
            !driveAligned ||
            !liftAligned)
        {
            if(!driveUnavailable)RequireValidation();
            driveUnavailable=true;
            PauseCommand=ReducedPowerStop(liveWeights);
            return;
        }
        if(driveUnavailable)RequireValidation();
        driveUnavailable=false;
        liveDrive=next;liveCoupling=mix;
        var stop=mix.Invert(next,liveBallast,0,pauseTarget);
        PauseCommand=new(stop.X,stop.Y);
    }

    // Conservative common bound for callers with no direction. Independent
    // worst cases cannot occur together when motors share the same command.
    internal float DriveCapacity(Dictionary<Engine,float> available)
    {
        RefreshDrive(available);
        if(driveUnavailable || liveScale==0)return 0;
        var limits=ClippedLimits();
        return Math.Min(limits.Forward,limits.Reverse);
    }

    private (float Forward,float Reverse) ClippedLimits()
    {
        float ahead=float.MaxValue,astern=float.MaxValue;
        foreach(float y in ballastBreakpoints)
        {
            float forward=0,reverse=0;
            for(int i=0;i<engines.Length;i++)
            {
                float weight=liveWeights[i];
                if(weight==0)continue;
                float bias=y*engineCoupling[i];
                forward+=weight*Math.Clamp(engineLimits[i].High+bias,-100,100);
                reverse-=weight*Math.Clamp(engineLimits[i].Low+bias,-100,100);
            }
            ahead=Math.Min(ahead,forward);
            astern=Math.Min(astern,reverse);
        }
        return (Math.Max(0,ahead/100),Math.Max(0,astern/100));
    }

    // The full two-command inverse may no longer exist. Keep the pumps at
    // neutral and find the smallest residual thrust on the surviving motors.
    private XVector ReducedPowerStop(float[] weights)
    {
        float target=pauseTarget;
        XVector best=default;
        float error=float.PositiveInfinity;
        float Evaluate(float x)
        {
            float y=liveBallast.Command(target-ballastCoupling*x);
            float force=0;
            for(int i=0;i<weights.Length;i++)
                force+=weights[i]*Math.Clamp(engineResponses[i].Output(x)+engineCoupling[i]*y,-100,100);
            if(Math.Abs(force)<error){error=Math.Abs(force);best=new(x,y);}
            return force;
        }
        float initial=Evaluate(0);
        if(initial==0)return best;
        foreach(float end in new[]{-100f,100f})
        {
            if(Evaluate(end)*initial>=0)continue;
            float a=0,b=end;
            for(int i=0;i<16;i++)
            {
                float mid=(a+b)*.5f;
                if(Evaluate(mid)*initial>0)a=mid;else b=mid;
            }
            break;
        }
        return best;
    }

    // A profile describes the complete tested installation. If a relay opens
    // or a device breaks, derive a working subset without changing that profile.
    // Reuse the same inverse, coupling, common neutral and directional tests
    // as the original calibration. Never renormalize an unsteerable remainder.
    internal ControlCalibration? SelectAvailable(Func<Connection,bool> available)
    {
        if(DriveInputs.All(available) && BallastInputs.All(available))return this;
        int[] Select(Connection[] pins)=>Enumerable.Range(0,pins.Length).Where(i=>available(pins[i])).ToArray();
        var driveIndex=Select(HorizontalInputs);
        var liftIndex=Select(VerticalInputs[BallastInputs.Length..]);
        var pumpIndex=Select(BallastInputs);
        if(driveIndex.Length==0 || liftIndex.Length==0 && pumpIndex.Length==0)return null;
        // A flow regulator needs tank feedback even when assisted by thrusters.
        if(flowControlled && pumpIndex.Length==0)return null;
        static T[] Keep<T>(T[] source,int[] indices)=>indices.Select(i=>source[i]).ToArray();
        var view=Create(Keep(engineResponses,driveIndex),Keep(pumpResponses,pumpIndex),
            Keep(engines,driveIndex),Keep(pumps,pumpIndex),flipped,neutralLevel,responseSeconds,flowControlled,
            Keep(engineCoupling,driveIndex),Keep(pumpCoupling,pumpIndex),Keep(regulators,pumpIndex),
            Keep(speedLoss,driveIndex),Keep(verticalEngines,liftIndex),Keep(verticalResponses,liftIndex),Keep(corrections,driveIndex));
        if(view!=null)
        {
            // Hardware loss is not a new measurement. Keep the original
            // reference even for turns small enough to pass DirectionFault.
            for(int i=0;i<driveIndex.Length;i++)view.directions[i]=directions[driveIndex[i]];
            for(int i=0;i<liftIndex.Length;i++)view.directions[driveIndex.Length+i]=directions[engines.Length+liftIndex[i]];
            view.reducedHardware=reducedHardware || pumpIndex.Length<pumps.Length || liftIndex.Length<verticalEngines.Length;
            view.FeedbackDepth=FeedbackDepth;
            view.physicalNeutral=physicalNeutral;
            if(vectors.Length!=0 && !view.AttachVectors(vectors.Where(v=>available(v.Motor.Item.connections["set_force"])).ToArray()))return null;
            view.RequireValidation();
        }
        return view;
    }

    // A selector changes only the currently available authority. Never
    // persist the temporary curve in place of the original measurements.
    internal bool CanScaleDrive()
    {
        if(vectors.Length!=0 || engines.Length!=1 || Regulated(0) || CompensateDrive || !DriveDirection.IsStandard(engines[0]) ||
            engineCoupling[0]!=0 || pumpCoupling.Any(c=>c!=0))return false;
        var curve=engineResponses[0];
        foreach(float x in curve.SampleCommands)
            if(Math.Abs(curve.Output(x)-x*curve.Maximum/100)>.1f)return false;
        return curve.Maximum is >=8 and <=100;
    }

    internal bool MatchesGain(float gain) => Math.Abs(engineResponses[0].Maximum-gain*100)<.01f;

    // At a proven gain change the motor itself can confirm the transfer
    // under load. A zero command, stale sample or an uncertain depth loop
    // cannot distinguish the two paths. Keep the ordinary neutral check.
    internal bool TryTransferGainFrom(ControlCalibration previous,double now)
    {
        static bool Usable(ControlCalibration p) => p.CanScaleDrive() && !p.driveUnavailable &&
            !p.ReducedBallast && p.ballastReady && !p.flowControlled && !p.HasVerticalDrive &&
            p.FeedbackDepth==null && p.pumps.Length>0 && p.DirectionFault()==null;
        if(ReferenceEquals(this,previous) || !PendingValidation || previous.PendingValidation ||
            !Usable(this) || !Usable(previous) || flipped!=previous.flipped ||
            neutralLevel!=previous.neutralLevel || engines[0]!=previous.engines[0] ||
            !pumps.SequenceEqual(previous.pumps) || !pumpResponses.SequenceEqual(previous.pumpResponses) ||
            previous.mismatchDeadline.HasValue || previous.verifyDepthBy.HasValue ||
            previous.previousFeedback is not double seen || !(now-seen is >=0 and <=.30) ||
            !(now-previous.latest.Time is >=0 and <=.10) || previous.measured[0] is not float before ||
            !(Math.Abs(previous.driveBias)<=.01f) || !previous.DepthConfirmed(now))return false;
        var motor=engines[0];
        if(!motor.HasPower || !ControlWiring.Serviceable(HorizontalInputs[0]) || !float.IsFinite(motor.Force) ||
            motor.lastReceivedTargetForce is not float raw)return false;
        float x=previous.latest.Command.X;
        float old=previous.engineResponses[0].Output(x), next=engineResponses[0].Output(x);
        if(!(raw*motor.Force>0 && Math.Abs(old-next)>2*Tolerance && Math.Abs(old-before)<=.5f &&
            Math.Abs((flipped?-raw:raw)-next)<=.5f))return false;
        bool stable=false;
        foreach(var sample in previous.expected)
        {
            double age=now-sample.Time;
            if(age>.25)continue;
            if(!(age>=0 && Math.Abs(sample.Command.X-x)<=.5f))return false;
            stable|=age>=.10;
        }
        if(!stable)return false;
        PendingValidation=false;
        return true;
    }

    internal ControlCalibration? WithDriveGain(float gain)
    {
        if(!CanScaleDrive() || gain is not (>=.08f and <=1) || DirectionFault()!=null)return null;
        if(MatchesGain(gain))return this;
        var curve=ControlResponseCurve.Fit([-100,0,100],[-gain*100,0,gain*100]);
        if(curve==null)return null;
        var view=Create([curve],pumpResponses,engines,pumps,flipped,neutralLevel,responseSeconds,flowControlled,
            engineCoupling,pumpCoupling,regulators,speedLoss,verticalEngines,verticalResponses,corrections);
        if(view!=null)
        {
            directions.CopyTo(view.directions,0);
            view.FeedbackDepth=FeedbackDepth;
            view.physicalNeutral=physicalNeutral;
            view.RequireValidation();
        }
        return view;
    }

    internal SavedCalibration? Save(CalibrationWiring wiring)
    {
        string[] engineKeys = engines.Select(engine => wiring.Key(engine.Item)).ToArray();
        string[] liftKeys = verticalEngines.Select(engine => wiring.Key(engine.Item)).ToArray();
        string[]? vectorKeys=vectors.Length==0?null:vectors.Select(v=>wiring.Key(v.Motor.Item)).ToArray();
        if(vectorKeys!=null && vectors.Where((v,i)=>vectorKeys[i].Length==0 || wiring.Resolve(vectorKeys[i])!=v.Motor.Item).Any())return null;
        string[] pumpKeys = pumps.Select(pump => wiring.Key(pump.Item)).ToArray();
        if (engineKeys.Concat(liftKeys).Concat(pumpKeys).Any(key => key.Length == 0 || wiring.Resolve(key) == null)) return null;
        var (driveCommands, driveReadings) = drive.Measurements();
        // Persist only the original probes. The limit intersections can be
        // rebuilt for each motor even after its share of power has changed.
        if(engineResponses.Any(curve=>curve.Refined))
        {
            driveCommands=engineResponses[0].ProbeCommands();
            driveReadings=driveCommands.Select(drive.Output).ToArray();
        }
        var (ballastCommands, ballastReadings) = ballast.Measurements();
        if(pumps.Length==0 && verticalResponses.Any(curve=>curve.Refined))
        {
            ballastCommands=verticalResponses[0].ProbeCommands();
            ballastReadings=ballastCommands.Select(ballast.Output).ToArray();
        }
        return new(driveCommands, driveReadings, ballastCommands, ballastReadings, engineKeys, pumpKeys,
            engineResponses.Select(curve => driveCommands.Select(curve.Output).ToArray()).ToArray(),
            pumpResponses.Select(curve => ballastCommands.Select(curve.Output).ToArray()).ToArray(), responseSeconds, flowControlled,
            EngineCoupling:engineCoupling,PumpCoupling:pumpCoupling,
            ValvePumps:regulators.Any(v=>v!=null)?regulators.Select(v=>v!=null).ToArray():null,
            SpeedLoss:speedLoss.Any(k=>k>0)?speedLoss:null,
            Corrections:corrections.Any(k=>k.Valid)?corrections:null,
            VerticalEngines:HasVerticalDrive?liftKeys:null,
            VerticalResponses:HasVerticalDrive?verticalResponses.Select(curve=>ballastCommands.Select(curve.Output).ToArray()).ToArray():null,
            ThrustAngles:directions.Select(v=>MathF.Atan2(v.Y,v.X)).ToArray(),
            DepthGain:FeedbackDepth?.Gain,DepthNeutral:FeedbackDepth?.Neutral,VectorEngines:vectorKeys,
            VectorGains:vectorKeys==null?null:vectors.SelectMany(v=>new[]{v.X,v.Y}).ToArray());
    }

    internal static ControlCalibration? Load(SavedCalibration saved, CalibrationWiring wiring, Steering helm, bool flipped,
        Dictionary<Pump,Door[]>? valveControls=null,HashSet<Engine>? governed=null,HashSet<Engine>? feedback=null)
    {
        if (saved.DriveCommands is not { Length: 5 or 7 } || saved.DriveReadings is not { Length: 5 or 7 } ||
            saved.BallastCommands is not { Length: 5 or 7 or 8 } || saved.BallastReadings is not { Length: 5 or 7 or 8 } ||
            (saved.DriveCommands.Length!=saved.BallastCommands.Length &&
                !(saved.DriveCommands.Length==7 && saved.BallastCommands.Length==8 &&
                  (saved.VerticalEngines is {Length:>0} || !saved.FlowControlled && saved.Pumps is {Length:>0} &&
                   saved.BallastCommands.Contains(0) && saved.BallastCommands.Any(y=>
                       Math.Abs(y-ZeroDepthSignal(helm.NeutralBallastLevel))<.01f)))) ||
            saved.Engines is not { Length: > 0 } || saved.Pumps == null ||
            (saved.VerticalEngines==null)!=(saved.VerticalResponses==null) ||
            saved.Pumps.Length==0 && (saved.FlowControlled || saved.VerticalEngines is not {Length:>0}) ||
            !saved.DriveCommands.Contains(-100) || !saved.DriveCommands.Contains(100) ||
            saved.DriveCommands.Any(command => Math.Abs(command) > 100) ||
            saved.BallastCommands.Any(command => Math.Abs(command) > 65) ||
            saved.DriveReadings.Any(reading => Math.Abs(reading) > 100) ||
            saved.BallastReadings.Any(reading => reading < (saved.FlowControlled ? -100 : 0) || reading > 100))
            return null;
        var drive = ControlResponseCurve.Fit(saved.DriveCommands, saved.DriveReadings);
        var ballast = ControlResponseCurve.Fit(saved.BallastCommands, saved.BallastReadings);
        DepthLoop? loop=null;
        if(saved.DepthGain.HasValue || saved.DepthNeutral.HasValue || ControlWiring.DepthController(helm)!=null)
        {
            if(saved.DepthGain is not (>=0 and <=25) || saved.DepthNeutral is not (>.04f and <.96f) ||
                saved.FlowControlled || saved.Pumps.Length==0 || saved.VerticalEngines!=null ||
                ControlWiring.DepthController(helm) is not {} receiver ||
                receiver.NeutralBallastLevel!=saved.DepthNeutral)return null;
            loop=new(receiver,saved.DepthNeutral.Value,saved.DepthGain.Value);
        }
        float neutral=loop?.Neutral??helm.NeutralBallastLevel;
        if(drive==null || ballast==null || !(neutral is >=0 and <=1))return null;
        var engines = saved.Engines.Select(key => key == null ? null : wiring.Resolve(key)?.GetComponent<Engine>())
            .OfType<Engine>().Distinct().Where(e => e.Item.connections?.ContainsKey("set_force") == true).ToArray();
        var pumps = saved.Pumps.Select(key => key == null ? null : wiring.Resolve(key)?.GetComponent<Pump>())
            .OfType<Pump>().Distinct().ToArray();
        var lift=(saved.VerticalEngines??[]).Select(key=>key==null?null:wiring.Resolve(key)?.GetComponent<Engine>())
            .OfType<Engine>().Distinct().Where(e=>e.Item.connections?.ContainsKey("set_force")==true).ToArray();
        if(lift.Length!=(saved.VerticalEngines?.Length??0) || engines.Intersect(lift).Any())return null;
        NVector[]? tested=null;
        if(saved.ThrustAngles is {} angles)
        {
            if(angles.Length!=engines.Length+lift.Length)return null;
            tested=new NVector[angles.Length];
            for(int i=0;i<angles.Length;i++)
            {
                if(!float.IsFinite(angles[i]))return null;
                tested[i]=new(MathF.Cos(angles[i]),MathF.Sin(angles[i]));
            }
        }
        else if(engines.Any(e=>e.turret!=null) || lift.Any(e=>e.turret!=null))return null;
        var liftCurves=RestoreResponses(saved.VerticalResponses,saved.BallastCommands,ballast!,lift.Length,false,driveStroke:65);
        if(liftCurves==null)return null;
        if (engines.Length != saved.Engines.Length || pumps.Length != saved.Pumps.Length ||
            (saved.EngineResponses == null) != (saved.PumpResponses == null)) return null;
        if(saved.ValvePumps!=null && (saved.FlowControlled || saved.ValvePumps.Length!=pumps.Length))return null;
        var regulators=new ValveBallast?[pumps.Length];
        for(int i=0;i<pumps.Length;i++)
        {
            bool valve=saved.ValvePumps?[i]==true;
            if(pumps[i].Item.connections?.ContainsKey(saved.FlowControlled || valve?"set_speed":"set_targetlevel")!=true)return null;
            if(!valve)continue;
            if(valveControls==null || !valveControls.TryGetValue(pumps[i],out var doors) || doors.Length==0 ||
                doors.Any(door=>door.Item.Removed))return null;
            regulators[i]=new(pumps[i],doors);
        }
        var engineCurves = RestoreResponses(saved.EngineResponses, saved.DriveCommands, drive!, engines.Length, false,driveStroke:100);
        var pumpCurves = RestoreResponses(saved.PumpResponses, saved.BallastCommands, ballast!, pumps.Length, !saved.FlowControlled);
        double delay = saved.ResponseSeconds ?? CalibrationSampleWindow.ExtendedLimit;
        if (engineCurves == null || pumpCurves == null || !double.IsFinite(delay) || delay < .4 || delay > CalibrationSampleWindow.TravelLimit + 1)
            return null;
        if((saved.EngineCoupling==null)!=(saved.PumpCoupling==null))return null;
        if(saved.SpeedLoss is {} rates && (rates.Length!=engines.Length ||
            engines.Where((e,i)=>rates[i]!=0 && governed?.Contains(e)!=true).Any()))return null;
        if(saved.Corrections is {} fixes && (fixes.Length!=engines.Length ||
            engines.Where((e,i)=>fixes[i]!=default && feedback?.Contains(e)!=true).Any()))return null;
        var restored = Create(engineCurves,pumpCurves,engines,pumps,flipped,neutral,delay,saved.FlowControlled,
            saved.EngineCoupling,saved.PumpCoupling,regulators,saved.SpeedLoss,lift,liftCurves,saved.Corrections,
            hullVolume:loop==null && pumps.Length>1 && !saved.FlowControlled ? HullVolume(wiring.Vessels) : 0);
        if(restored!=null)
        {
            if(!Usable(drive,ballast,restored.neutralLevel,saved.FlowControlled))return null;
            tested?.CopyTo(restored.directions,0);
            restored.FeedbackDepth=loop;
            if(saved.VectorEngines is {} keys)
            {
                if(tested==null || keys.Length==0 || saved.VectorGains is not {} gains || gains.Length!=keys.Length*2)return null;
                var vectors=new VectorDrive[keys.Length];
                for(int i=0;i<keys.Length;i++)
                {
                    if(string.IsNullOrEmpty(keys[i]) || wiring.Resolve(keys[i])?.GetComponent<Engine>() is not {} motor)return null;
                    vectors[i]=new(motor,gains[2*i],gains[2*i+1]);
                }
                if(!restored.AttachVectors(vectors))return null;
            }
            else if(saved.VectorGains!=null)return null;
            if(restored.DirectionFault()!=null)return null;
            restored.PendingValidation=true;
        }
        return restored;
    }

    private static ControlResponseCurve[]? RestoreResponses(float[][]? readings, float[] commands, ControlResponseCurve legacy,
        int count, bool ballast,float driveStroke=0)
    {
        if (readings == null) return Enumerable.Repeat(legacy, count).ToArray();
        if (readings.Length != count) return null;
        var curves = new ControlResponseCurve[count];
        for (int i = 0; i < count; i++)
        {
            if (readings[i] is not {} values || values.Any(value => value > 100 || value < (ballast ? 0 : -100)) ||
                (driveStroke>0?ControlResponseCurve.FitDrive(commands,values,driveStroke):ControlResponseCurve.FitActuator(commands, values)) is not {} curve) return null;
            curves[i] = curve;
        }
        return curves;
    }

    internal static ControlCalibration? Create(ControlResponseCurve[] engineCurves, ControlResponseCurve[] pumpCurves,
        Engine[] engines, Pump[] pumps, bool flipped, float neutral, double delay, bool flowControlled=false,
        float[]? engineCoupling=null,float[]? pumpCoupling=null,ValveBallast?[]? regulators=null,float[]? speedLoss=null,
        Engine[]? verticalEngines=null, ControlResponseCurve[]? verticalResponses=null,SpeedCorrection[]? corrections=null,
        Action<string>? onRejected=null,float hullVolume=0)
    {
        verticalEngines??=[];
        verticalResponses??=[];
        if(engines.Length!=engineCurves.Length || pumps.Length!=pumpCurves.Length ||
            verticalEngines.Length!=verticalResponses.Length ||
            pumps.Length==0 && (verticalEngines.Length==0 || flowControlled))return null;
        regulators??=new ValveBallast?[pumps.Length];
        if(regulators.Length!=pumps.Length || flowControlled && regulators.Any(v=>v!=null))return null;
        engineCoupling??=new float[engines.Length]; pumpCoupling??=new float[pumps.Length];
        if(engineCoupling.Length!=engines.Length || pumpCoupling.Length!=pumps.Length ||
            engineCoupling.Concat(pumpCoupling).Any(c=>!float.IsFinite(c)||Math.Abs(c)>2))return null;
        var engineWeights = engines.Select(e => e.MaxForce * DriveDirection.ForHelm(e,flipped).X).ToArray();
        if(!Aligned(engines,engineCurves,flipped,false) || !Aligned(verticalEngines,verticalResponses,flipped,true))
        {
            onRejected?.Invoke("AnalysisDriveMisaligned");
            return null;
        }
        speedLoss??=new float[engines.Length];
        corrections??=new SpeedCorrection[engines.Length];
        if(speedLoss.Length!=engines.Length || corrections.Length!=engines.Length)return null;
        for(int i=0;i<speedLoss.Length;i++)
        {
            if(speedLoss[i]==0 && corrections[i]==default)continue;
            if(corrections[i]!=default && (!corrections[i].Valid || speedLoss[i]!=0))return null;
            if(!float.IsFinite(speedLoss[i]) || speedLoss[i] is <0 or >1 || engineWeights[i]<=0 ||
                engineCoupling[i]!=0 || engineCurves[i].Measurements().Commands.Any(x=>Math.Abs(engineCurves[i].Output(x)-x)>Tolerance))return null;
            if(corrections[i].Continuous)
            {
                // Invert only a single measured, independent feedback loop.
                // Two motors with different feedback cannot share this command.
                if(engines.Length!=1 || !DriveDirection.IsStandard(engines[i]) ||
                    pumpCoupling.Any(k=>k!=0))return null;
            }
            else engineWeights[i]=0;
        }
        // A linked ballast compartment contributes its volume once. Multiple pumps sharing that water
        // divide its weight according to their pumping capacity.
        var hullPumps=GroupTanks(pumps);
        if(hullPumps==null)return null;
        var drive = Combine(engineCurves,engineWeights);
        var pumpWeights=pumps.Select(p=>p.MaxFlow).ToArray();
        if(!flowControlled)pumpWeights=TankWeights(hullPumps,pumpWeights);
        float helmNeutral=neutral;
        if(hullVolume>0 && !flowControlled && pumps.Length>1 && verticalEngines.Length==0 &&
            regulators.All(r=>r==null) && pumpCoupling.All(c=>c==0) && engineCoupling.All(c=>c==0))
            neutral=LevelReference(neutral,hullVolume,pumpWeights,pumpCurves.Select(c=>c.Output(0)).ToArray());
        var ballast = Combine(pumpCurves,pumpWeights);
        ControlResponseCurve? lift=null;
        if(verticalEngines.Length>0)
        {
            var weights=verticalEngines.Select(e=>e.MaxForce*DriveDirection.ForHelm(e,flipped).Y).ToArray();
            lift=Combine(verticalResponses,weights);
            if(lift==null)return null;
            if(pumps.Length==0)
            {
                if(lift.Minimum> -8 || lift.Maximum<8)return null;
                // In the absence of tanks, map the measured signed thrust to
                // the existing depth control interface with a virtual neutral.
                neutral=.5f;
                var (commands,thrust)=lift.Measurements();
                ballast=ControlResponseCurve.Fit(commands,thrust.Select(x=>
                    50-50*x/(x<0 ? -lift.Minimum : lift.Maximum)).ToArray());
            }
        }
        if(!Usable(drive,ballast,neutral,flowControlled))return null;
        var coupling=new ControlCoupling(ControlCoupling.Weighted(engineCoupling,engineWeights),
            pumps.Length==0?0:ControlCoupling.Weighted(pumpCoupling,pumpWeights));
        if(!coupling.Stable(drive!,ballast!,neutral,flowControlled))return null;
        float pause=flowControlled?0:neutral*100;
        if(lift!=null)
        {
            if(coupling.Ballast!=0){onRejected?.Invoke("AnalysisCoupledControls");return null;}
            float drain=ballast!.Command(ballast.Minimum),fill=ballast.Command(ballast.Maximum);
            if(lift.Output(drain)< -Tolerance || lift.Output(fill)>Tolerance)
            {
                onRejected?.Invoke("AnalysisLiftConflict");
                return null;
            }
            float stop=ballast.Command(pause);
            if(verticalResponses.Any(c=>Math.Abs(c.Output(stop))>.05f))
            {
                // Only level control has a persistent target independent of
                // pump speed. Accept a different motor stop only when observed
                // on every branch, including after loading a saved profile.
                if(!flowControlled && pumps.Length>0 && SameLevelResponse(pumpCurves,pumpCoupling) &&
                    pumpCoupling.All(v=>v==0) && regulators.All(r=>r==null) &&
                    TryLiftStop(ballast,verticalEngines,verticalResponses,flipped,drain,fill,out float measured))
                    pause=measured;
                else if(verticalResponses.Any(c=>Math.Abs(c.Output(stop))>Tolerance))
                {
                    onRejected?.Invoke("AnalysisLiftNeutral");
                    return null;
                }
            }
        }
        if(flowControlled)
        {
            // Opposing speeds can cancel in the aggregate while steadily
            // flooding one tank and draining another. Require a common stop.
            var stops=new List<float>{-100,0,100};
            if(coupling.Ballast!=0)
                foreach(float reading in ballast!.Measurements().Readings)
                    if(Math.Abs(reading/coupling.Ballast)<100)stops.Add(-reading/coupling.Ballast);
            for(int i=0;i<pumpCurves.Length;i++)
            {
                var curve=pumpCurves[i];
                if(curve.Output(ballast!.Command(ballast.Maximum))<curve.Output(ballast.Command(ballast.Minimum)))return null;
                foreach(float x in stops)
                    if(Math.Abs(curve.Output(ballast.Command(-coupling.Ballast*x))+pumpCoupling[i]*x)>1)return null;
            }
        }
        return new(drive!, ballast!, engines, pumps, flipped, engineCurves,pumpCurves,
            delay,flowControlled,hullPumps,neutral,engineCoupling,pumpCoupling,coupling,regulators,speedLoss,
            verticalEngines,verticalResponses,corrections,pause){physicalNeutral=neutral!=helmNeutral};
    }

    private static bool TryLiftStop(ControlResponseCurve tank,Engine[] motors,ControlResponseCurve[] responses,
        bool flipped,float drain,float fill,out float target)
    {
        target=0;
        foreach(float wire in tank.SampleCommands)
        {
            float level=tank.Output(wire);
            if(level<=tank.Minimum || level>=tank.Maximum || Math.Abs(tank.Command(level)-wire)>.01f)continue;
            bool up=false,down=false,stopped=true;
            for(int i=0;i<motors.Length;i++)
            {
                var response=responses[i];
                if(!response.SampleCommands.Contains(wire) || Math.Abs(response.Output(wire))>.05f)
                {
                    stopped=false;
                    break;
                }
                float vertical=DriveDirection.ForHelm(motors[i],flipped).Y;
                float high=vertical*response.Output(drain),low=vertical*response.Output(fill);
                if(high<-.05f || low>.05f)return false;
                up|=high>2;
                down|=low< -2;
            }
            if(!stopped || !up || !down)continue;
            target=level;
            return true;
        }
        return false;
    }

    // Two tilted motors can form a straight drive. Do not silently drop a
    // significant perpendicular force that the two independent controls
    // cannot reproduce. The same test applies after a power redistribution.
    private static bool Aligned(Engine[] motors,ControlResponseCurve[] curves,bool flipped,bool vertical,
        Dictionary<Engine,float>? available=null)
    {
        if(motors.Length==0)return true;
        float total=0;
        bool oblique=false,steep=false;
        float projected=0;
        for(int i=0;i<motors.Length;i++)
        {
            var d=DriveDirection.ForHelm(motors[i],flipped);
            float cross=vertical?d.X:d.Y;
            if(d==NVector.Zero)return false;
            float along=Math.Abs(vertical?d.Y:d.X);
            if(along<.01f)return false;
            steep|=Math.Abs(cross)>.70711f;
            if(!DriveDirection.CanReverse(motors[i]) &&
                (flipped ? curves[i].Maximum>Tolerance : curves[i].Minimum< -Tolerance))return false;
            oblique|=Math.Abs(cross)>.01f;
            float rating=available==null?motors[i].MaxForce:available.GetValueOrDefault(motors[i]);
            total+=rating;
            projected+=rating*along;
        }
        if(!oblique || total==0)return true;
        foreach(float command in JointCommands(curves))
        {
            float cross=0;
            for(int i=0;i<motors.Length;i++)
            {
                var d=DriveDirection.ForHelm(motors[i],flipped);
                var force=available==null?motors[i].MaxForce:available.GetValueOrDefault(motors[i]);
                cross+=curves[i].Output(command)*force*(vertical?d.X:d.Y);
            }
            // A steep pair has less usable thrust. Its residual must stay
            // small relative to that projection, including partial power.
            if(Math.Abs(cross)>(steep?projected:total)*1.5f)return false;
        }
        return true;
    }

    // The total slope can change at the saturation point of any motor.
    private static ReadOnlySpan<float> JointCommands(ControlResponseCurve[] curves)
    {
        foreach(var curve in curves)
            if(curve.Refined)return curves.SelectMany(c=>c.SampleCommands.ToArray()).Distinct().ToArray();
        return curves[0].SampleCommands;
    }

    internal static ControlResponseCurve? Combine(ControlResponseCurve[] curves, float[] weights)
    {
        if (curves.Length == 0 || curves.Length != weights.Length) return null;
        float weight = weights.Sum(value => Math.Abs(value));
        if (!float.IsFinite(weight) || weight <= 0) return null;
        var inputs = JointCommands(curves).ToArray();
        var output = new float[inputs.Length];
        for (int i = 0; i < curves.Length; i++)
            for (int j = 0; j < inputs.Length; j++) output[j] += curves[i].Output(inputs[j]) * (weights[i] / weight);
        return ControlResponseCurve.Fit(inputs,output);
    }

    internal static bool Usable(ControlResponseCurve? drive, ControlResponseCurve? ballast, float neutral,bool flowControlled=false) =>
        drive is { Minimum: <= -8, Maximum: >= 8 } && ballast != null && neutral is >= 0 and <= 1 &&
        (flowControlled ? ballast.Minimum <= -8 && ballast.Maximum >= 8 :
            ballast.Minimum <= neutral * 100 - 3 && ballast.Maximum >= neutral * 100 + 3);

    // When one side of an opposed pair is cold DriveForces must return zero:
    // there is no braking authority. A probe can use the measured full map
    // only if it excites a missing branch without driving a live motor.
    private bool ColdBranch(float demand,out XVector wire)
    {
        wire=PauseCommand;
        if(!driveUnavailable || liveScale<=0 || demand==0 || !float.IsFinite(demand) ||
            Math.Abs(demand)>StartupPowerCommand.RecoveryEnginePercent || !ballastReady)return false;
        float force=demand*(demand<0?-drive.Minimum:drive.Maximum)/100;
        float x=drive.Command(force-coupling.Drive*PauseCommand.Y);
        if(!float.IsFinite(x) || Math.Abs(ballastCoupling*(x-PauseCommand.X))>.1f)return false;
        bool excited=false;
        for(int i=0;i<engines.Length;i++)
        {
            float value=engineResponses[i].Output(x)+engineCoupling[i]*PauseCommand.Y;
            if(Math.Abs(value)<.1f)continue;
            if(liveWeights[i]!=0 || Regulated(i) || value*directions[i].X*(flipped?-1:1)*demand<0 ||
               Math.Abs(value)>StartupPowerCommand.RecoveryEnginePercent+.01f)return false;
            excited|=Math.Abs(value)>1;
        }
        if(excited)wire=new(x,PauseCommand.Y);
        return excited;
    }

    internal float StartupDirection(float forward,float reverse,float route,float drift)
    {
        if(driveUnavailable)
        {
            forward=ColdBranch(StartupPowerCommand.RecoveryEnginePercent,out _)?0:1;
            reverse=ColdBranch(-StartupPowerCommand.RecoveryEnginePercent,out _)?0:1;
        }
        return StartupPowerCommand.MotorProbe(forward,reverse,route,drift);
    }

    internal bool EncodeProbe(XVector command,float neutral,double now,StartupProbe probe,out XVector wire)
    {
        if(driveUnavailable)
        {
            wire=PauseCommand;
            return (probe & StartupProbe.Drive)!=0 && ColdBranch(command.X,out wire);
        }
        wire=Encode(command,neutral,now);
        if((probe & StartupProbe.Drive)!=0 && Math.Abs(wire.X-PauseCommand.X)>.01f)return true;
        if((probe & StartupProbe.Lift)!=0 && Math.Abs(wire.Y-PauseCommand.Y)>.01f)return true;
        // A neutral target level still starts a pump if the tank has drifted.
        return (probe & StartupProbe.Pump)!=0 && ballastReady &&
            (!flowControlled || Math.Abs(wire.Y-PauseCommand.Y)>.01f);
    }

    internal XVector Encode(XVector command, float neutral, double now,bool idle=false)
    {
        var drive=liveDrive;
        var coupling=liveCoupling;
        var ballast=liveBallast;
        neutral=DepthNeutral(neutral);
        if (driveUnavailable || !float.IsFinite(command.X) || !float.IsFinite(command.Y) || !float.IsFinite(neutral)) return PauseCommand;
        float target = command.Y >= 0 ? neutral * (1 - command.Y / 100) : neutral - (1 - neutral) * command.Y / 100;
        // A profile requests a fraction of the thrust still available in the
        // requested direction. The opposing direction can have more headroom.
        float requested = command.X * DriveAuthority(command.X<0) / 100;
        float pumpRequest=idle && !flowControlled?pauseTarget:target*100;
        if(flowControlled)
        {
            float water=0,volume=0;
            foreach(var hull in ballastHulls){water+=hull.WaterVolume;volume+=hull.Volume;}
            pumpRequest=ControlResponseCurve.FlowRequest(target,water,volume,Math.Min(-ballast.Minimum,ballast.Maximum)-coupling.BallastReserve);
        }
        var solution=coupling.Invert(drive,ballast,requested-driveBias,pumpRequest);
        var encoded = new XVector(solution.X,solution.Y);
        var wire=encoded;
        if(CompensateDrive)
        {
            float bias=DriveOffset;
            if(!float.IsFinite(bias))return IdleWire;
            // If neutral is unreachable keep the circuit's own braking
            // instead of pushing in the wrong direction. Keep depth control.
            wire=new(Math.Abs(bias)>=100 ? 0 : Math.Clamp(encoded.X+bias,-100,100),wire.Y);
            // Validate against achievable force after the wire saturates.
            encoded=new(Math.Clamp(wire.X-bias,-100,100),encoded.Y);
        }
        if(FeedbackDepth is {} feedback)
        {
            if(!feedback.Live)return PauseCommand;
            wire=new(wire.X,feedback.Send(encoded.Y,out float reachable));
            encoded=new(encoded.X,reachable);
        }
        float output=drive.Output(encoded.X)+coupling.Drive*encoded.Y;
        if(expected.Count==0 || Math.Abs(output-latest.Drive)>3)driveChangedAt=now;
        // Writes can outnumber feedback polls. Start a step at the first
        // changed actuator request, even if the helm repeats it every tick.
        if(!PendingValidation && (encoded.X!=latest.Command.X || encoded.Y!=latest.Command.Y))
            for(int i=0;i<responses.Length;i++)
            {
                ref var lag=ref responses[i].Lag;
                if(lag.Tracking)lag.Send(now,ResponseTarget(i,encoded));
            }
        latest=(now,output,encoded);
        expected.Enqueue(latest);
        while (expected.Count > 1 && now - expected.Peek().Time > responseSeconds) expected.Dequeue();
        return wire;
    }

    private static bool MatchesDirection(Engine engine,NVector tested) =>
        NVector.DistanceSquared(DriveDirection.World(engine),tested)<=.0004f;

    internal string? DirectionFault()=>DirectionFault(null);

    internal string? DirectionFault(Func<Connection,bool>? available)
    {
        bool checkDrive=false,checkLift=false;
        int turningX=0,turningY=0;
        for(int i=0;i<directions.Length;i++)
        {
            if(available!=null && !available(DriveInputs[i]))continue;
            var engine=i<engines.Length?engines[i]:verticalEngines[i-engines.Length];
            if(engine.Item.Removed)return "AnalysisWiringChanged";
            bool vertical=i>=engines.Length;
            if(engine.turret!=null)
            {
                if(vertical)turningY++;else turningX++;
            }
            if(MatchesDirection(engine,directions[i]))continue;
            var d=DriveDirection.World(engine);
            if(engine.turret==null || (vertical?d.Y*directions[i].Y:d.X*directions[i].X)<=0)
                return "AnalysisDriveDirectionChanged";
            if(vertical)checkLift=true;else checkDrive=true;
        }
        if(checkDrive && (turningX<2 || !Aligned(engines,engineResponses,flipped,false)) ||
            checkLift && (turningY<2 || !Aligned(verticalEngines,verticalResponses,flipped,true)))
            return "AnalysisDriveDirectionChanged";
        foreach(var helper in vectors)
        {
            if(!helper.Valid)return "AnalysisWiringChanged";
            if(DriveDirection.World(helper.Motor)==NVector.Zero)return "AnalysisDriveDirectionChanged";
        }
        return null;
    }

    internal bool FeedbackMatches(double now, float speed,IIdleSupply? idle=null)
    {
        if(DirectionFault()!=null)return false;
        // A powered-down helper can still receive and expose its whole
        // command curve. Recheck that curve when its feed returns. Never
        // use this shortcut for a branch with no observations.
        if(pumps.Length>0)
            for(int i=0;i<verticalEngines.Length;i++)
            {
                bool powered=verticalEngines[i].HasPower || idle?.Confirmed(verticalEngines[i])==true;
                if(powered && !liftSupplied[i] && !PendingValidation)RequireValidation();
                liftSupplied[i]=powered;
            }
        foreach(var pump in pumps)if(pump.Item.Removed)return false;
        if(verifyDepthBy is double due)
        {
            if(DepthConfirmed(now))verifyDepthBy=null;
            else if(now>=due || now<due-.11)RequireValidation();
        }
        if (expected.Count == 0 || now - latest.Time > .5)
        {
            ClearCommands();
            if (Math.Abs(speed) < .07f) driveBias = 0;
            return DriveFraction >= .08f;
        }
        if(vectors.Length>0)
        {
            bool follows=true;
            for(int i=0;i<vectors.Length;i++)
            {
                var helper=vectors[i];
                bool matches=helper.Follows(expected,out var observed);
                if(!helper.Motor.HasPower)
                {
                    follows&=matches;
                    slews[i]=default;
                    vectorAxes[2*i]=vectorAxes[2*i+1]=default;
                    continue;
                }
                var requested=helper.Project(latest.Command);
                bool approaching=slews[i].Approaching(now,requested,observed,matches);
                follows&=matches || !PendingValidation && approaching;
                // A stale direction can coincide with an older request on
                // every tick while alternating between two opposite commands.
                follows&=vectorAxes[2*i].Observe(now,responseSeconds,requested.X,observed.X,PendingValidation);
                follows&=vectorAxes[2*i+1].Observe(now,responseSeconds,requested.Y,observed.Y,PendingValidation);
            }
            if(follows)vectorMismatch=null;
            else if(now-(vectorMismatch??=now)>=responseSeconds)return false;
        }
        // A demand-fed branch can read zero volts at rest. Ignore its missing
        // feedback without restarting verification for every other device.
        // PhysicsCapture separately gates motion on available force and flow.
        static bool Powered(Pump p) => BallastCoverage.Voltage(p,p.Voltage)>0;
        if (PendingValidation)
        {
            bool responsive=ResponsesMoving(now,validating:true);
            if (now - expected.Peek().Time < .25) return true;
            var (low,high)=ExpectedRange();
            bool driveSeen=false, ballastSeen=false, valvesReady=true, mismatch=vectorMismatch.HasValue;
            for(int i=0;i<engines.Length;i++)
            {
                var engine=engines[i];
                if(!engine.HasPower && idle?.Confirmed(engine)!=true)continue;
                if(Regulated(i))
                {
                    if(engine.lastReceivedTargetForce is not float value ||
                        !MatchesRegulator(i,speed,low.X,high.X,flipped?-value:value))mismatch=true;
                    continue;
                }
                if(engine.lastReceivedTargetForce is float force && MatchesDevice(i,false,low,high,flipped ? -force : force))
                    driveSeen=true;
                else mismatch=true;
            }
            for(int i=0;i<pumps.Length;i++)
            {
                var pump=pumps[i];
                if(!BallastCoverage.CanCommand(pump) || !Powered(pump) && idle?.Confirmed(pump)!=true)
                {
                    regulators[i]?.ForgetMotion();
                    continue;
                }
                if(PumpMatches(i,low,high,now))ballastSeen=true;
                else mismatch=true;
                if(regulators[i] is {Observed:false})valvesReady=false;
            }
            if(!VerticalMatches(low,high,out bool liftSeen,idle))mismatch=true;
            if(pumps.Length==0)ballastSeen=liftSeen;
            if (!mismatch && responsive)
            {
                validationStarted=null;
                if (driveSeen && ballastSeen && valvesReady)
                {
                    PendingValidation = false;
                    ClearCommands();
                }
                return true;
            }
            validationStarted ??= now;
            return now - validationStarted.Value < Math.Max(1.5,responseSeconds+.4);
        }

        for(int i=0;i<engines.Length;i++)
        {
            var engine=engines[i];
            measured[i]=!engine.HasPower ? null : engine.lastReceivedTargetForce is float force ?
                (flipped?-force:force) : float.NaN;
        }
        bool tracked=!CompensateDrive && TrackSpeedBias(now,speed);
        float learnedBias=SpeedBias(speed);
        bool changingSpeed=previousFeedback.HasValue && Math.Abs(speed-previousSpeed)>=.003f;
        bool settling=changingSpeed && now-driveChangedAt<.4;
        // A delayed or ramped signal may lie between two recent command values.
        // Monotone curves let us check each actuator's range without scanning the command history per device.
        var (lowCommand,highCommand)=ExpectedRange();
        bool driveMatches=true;
        for(int i=0;i<measured.Length;i++)
        {
            if(measured[i] is not float value)continue;
            driveMatches&=Regulated(i)
                ? MatchesRegulator(i,speed,lowCommand.X,highCommand.X,value)
                : tracked || MatchesDevice(i,false,lowCommand,highCommand,value,driveBias) ||
                    MatchesDevice(i,false,lowCommand,highCommand,value,learnedBias);
        }
        bool ballastMatches=VerticalMatches(lowCommand,highCommand,out _);
        for(int i=0;i<pumps.Length && ballastMatches;i++)
            if(BallastCoverage.CanCommand(pumps[i]) && Powered(pumps[i]))
                ballastMatches=PumpMatches(i,lowCommand,highCommand,now);
        if(!tracked && speedResponse.Count>1 && changingSpeed)driveBias=learnedBias;
        previousSpeed=speed;
        previousFeedback=now;
        // Grant the motor its settling interval once per uninterrupted mismatch.
        // Repeated course adjustments must not hide a stuck or disconnected input.
        if(!ResponsesMoving(now,validating:false))return false;
        if(driveMatches && ballastMatches)mismatchDeadline=null;
        else mismatchDeadline??=now+Math.Max(.8,responseSeconds)+(settling && ballastMatches ? .4 : 0);
        return mismatchDeadline==null || now<mismatchDeadline;
    }

    // Measure transport only on a distinct step from a confirmed level.
    // The last unchanged observation bounds the lag from below, excluding
    // the sampling interval and the time needed to settle a moving signal.
    private struct SignalLag
    {
        private bool settled, measuring;
        private float origin, target, previous;
        private double sent, unchanged;
        internal float Seconds { get; private set; }
        internal bool Tracking=>settled || measuring;

        internal void Send(double now,float request)
        {
            if(measuring)
            {
                // A different target, even one replaced again before the
                // next poll, needs its own confirmed starting level.
                if(Math.Abs(request-target)>Tolerance)measuring=false;
                return;
            }
            float change=Math.Abs(request-origin);
            if(change<=Tolerance)return;
            settled=false;
            if(change<=2*Tolerance)return;
            sent=unchanged=now;
            target=request;
            measuring=true;
        }

        internal void Observe(double now,double limit,float request,float value)
        {
            if(measuring && (now<unchanged || now-unchanged>limit || Math.Abs(request-target)>Tolerance))
                measuring=false;
            if(measuring)
            {
                // The first moving sample can fall one poll past the window.
                // Only the confirmed stationary interval counts as transport.
                if(Math.Abs(value-origin)<=Tolerance)
                {
                    unchanged=now;
                    if(unchanged-sent>limit+1e-6)measuring=false;
                }
                else
                {
                    if((value-origin)*(target-origin)>0)
                    {
                        float sample=(float)Math.Max(0,unchanged-sent);
                        // A single late frame must not derate a healthy boat.
                        Seconds=Math.Min(previous,sample);
                        previous=sample;
                    }
                    measuring=false;
                }
            }
            settled=!measuring && Math.Abs(value-request)<=Tolerance;
            if(settled)origin=value;
        }
    }

    // A flat signal can stay inside the range of two alternating commands
    // indefinitely. Require movement per powered actuator, allowing delayed
    // and smoothed responses, unchanged targets and clipped outputs.
    private struct ResponseWatch
    {
        internal SignalLag Lag;
        private double? waitingSince;
        private double lastMismatch;
        private float stationary,requested;

        internal bool Observe(double now,double delay,float expected,float observed,bool validating)
        {
            if(!float.IsFinite(observed) || !float.IsFinite(expected))return false;
            // Two readings on opposite sides of one fixed value can be
            // two tolerances apart. Smaller moves still count if they
            // reach the outstanding request (including a delayed step).
            float movement=Math.Abs(observed-stationary);
            if(waitingSince.HasValue && movement>Tolerance &&
                (movement>2*Tolerance || Math.Abs(observed-requested)<=Tolerance))
            {
                waitingSince=null;
                return true;
            }
            if(Math.Abs(expected-observed)>Tolerance)
            {
                if(!waitingSince.HasValue){waitingSince=now;stationary=observed;requested=expected;}
                lastMismatch=now;
            }
            else if(now-lastMismatch>=delay)waitingSince=null;
            return !waitingSince.HasValue || (!validating && now-waitingSince.Value<Math.Max(1.2,2*delay+.4));
        }
    }

    // Cross-feed compensation can change both wires while just one
    // actuator changes its target. Time the same clipped value we validate.
    private float ResponseTarget(int index,XVector wire)
    {
        if(index<engines.Length)
            return Math.Clamp(engineResponses[index].Output(wire.X)+engineCoupling[index]*wire.Y+driveBias,-100,100);
        index-=engines.Length;
        if(index<verticalEngines.Length)return verticalResponses[index].Output(wire.Y);
        index-=verticalEngines.Length;
        return Math.Clamp(pumpResponses[index].Output(wire.Y)+pumpCoupling[index]*wire.X,flowControlled?-100:0,100);
    }

    private bool ResponsesMoving(double now,bool validating)
    {
        int index=0;
        bool ok=true;
        SignalDelayX=SignalDelayY=0;
        for(int i=0;i<engines.Length;i++,index++)
        {
            var engine=engines[i];
            if(Regulated(i) || !engine.HasPower || engine.lastReceivedTargetForce is not float value)
            {responses[index]=default;continue;}
            ok&=ObserveResponse(index,now,flipped?-value:value,validating);
        }
        for(int i=0;i<verticalEngines.Length;i++,index++)
        {
            var engine=verticalEngines[i];
            if(!engine.HasPower || engine.lastReceivedTargetForce is not float value)
            {responses[index]=default;continue;}
            ok&=ObserveResponse(index,now,flipped?-value:value,validating);
        }
        for(int i=0;i<pumps.Length;i++,index++)
        {
            var pump=pumps[i];
            if(regulators[i]!=null || !BallastCoverage.CanCommand(pump) ||
               BallastCoverage.Voltage(pump,pump.Voltage)<=0 || PumpReading(pump) is not float value)
            {responses[index]=default;continue;}
            ok&=ObserveResponse(index,now,value,validating);
        }
        return ok;
    }

    internal float SignalDelayX { get; private set; }
    internal float SignalDelayY { get; private set; }

    private bool ObserveResponse(int index,double now,float observed,bool validating)
    {
        ref var watch=ref responses[index];
        float request=ResponseTarget(index,latest.Command);
        if(!watch.Observe(now,responseSeconds,request,observed,validating))return false;
        if(!validating)
        {
            watch.Lag.Observe(now,responseSeconds,request,observed);
            if(index<engines.Length)SignalDelayX=Math.Max(SignalDelayX,watch.Lag.Seconds);
            else SignalDelayY=Math.Max(SignalDelayY,watch.Lag.Seconds);
        }
        return true;
    }

    private bool VerticalMatches(XVector low,XVector high,out bool seen,IIdleSupply? idle=null)
    {
        seen=false;
        for(int i=0;i<verticalEngines.Length;i++)
        {
            var engine=verticalEngines[i];
            if(!engine.HasPower && idle?.Confirmed(engine)!=true)continue;
            if(engine.lastReceivedTargetForce is float value &&
                Matches(verticalResponses[i],low.Y,high.Y,flipped?-value:value))
                seen=true;
            else return false;
        }
        return true;
    }

    private bool PumpMatches(int index,XVector low,XVector high,double now)
    {
        if(regulators[index] is {} regulator)
            return regulator.Matches(pumpResponses[index].Output(high.Y),pumpResponses[index].Output(low.Y),now);
        return PumpReading(pumps[index]) is float level && MatchesDevice(index,true,low,high,level);
    }

    private (XVector Low,XVector High) ExpectedRange()
    {
        var low=latest.Command; var high=low;
        foreach (var recent in expected) { low=XVector.Min(low,recent.Command); high=XVector.Max(high,recent.Command); }
        return (low,high);
    }

    private bool MatchesDevice(int index,bool pump,XVector low,XVector high,float observed,float bias=0)
    {
        var curve=pump?pumpResponses[index]:engineResponses[index];
        float cross=pump?pumpCoupling[index]:engineCoupling[index];
        float a=pump?low.Y:low.X, b=pump?high.Y:high.X;
        if(cross==0)return Matches(curve,a,b,observed,bias);
        float c=cross*(pump?low.X:low.Y), d=cross*(pump?high.X:high.Y);
        float first=curve.Output(a)+bias, last=curve.Output(b)+bias;
        int floor=pump&&!flowControlled?0:-100;
        return observed>=Math.Clamp(Math.Min(first,last)+Math.Min(c,d),floor,100)-Tolerance &&
            observed<=Math.Clamp(Math.Max(first,last)+Math.Max(c,d),floor,100)+Tolerance;
    }

    private static bool Matches(ControlResponseCurve curve,float low,float high,float observed,float bias=0)
    {
        float a=Math.Clamp(curve.Output(low)+bias,-100,100), b=Math.Clamp(curve.Output(high)+bias,-100,100);
        return observed>=Math.Min(a,b)-Tolerance && observed<=Math.Max(a,b)+Tolerance;
    }

    private float SpeedBias(float speed)
    {
        var speeds=speedResponse.Keys;
        if(speed<=speeds[0])return speedResponse.Values[0];
        if(speed>=speeds[^1])return speedResponse.Values[^1];
        for(int i=1;i<speeds.Count;i++)
        {
            if(speed>speeds[i])continue;
            float fraction=(speed-speeds[i-1])/(speeds[i]-speeds[i-1]);
            return speedResponse.Values[i-1]*(1-fraction)+speedResponse.Values[i]*fraction;
        }
        return 0;
    }

    private bool TrackSpeedBias(double now,float speed)
    {
        if(previousFeedback is not double previous || now-previous>.35 ||
           Math.Abs(speed-previousSpeed)<.003f)return false;

        // Learn a common adjustment only during a settled command. Its measured
        // dependence on speed is used when the helm subsequently starts braking.
        double first=now;
        float min=latest.Drive,max=latest.Drive;
        int recent=0;
        foreach(var sample in expected)
        {
            if(now-sample.Time>.3)continue;
            if(recent++==0)first=sample.Time;
            min=Math.Min(min,sample.Drive);
            max=Math.Max(max,sample.Drive);
        }
        if(recent<2 || now-first<.15 || max-min>3)return false;
        int count=0;
        double total=0;
        min=float.MaxValue;
        max=float.MinValue;
        for(int i=0;i<measured.Length;i++)
        {
            if(Regulated(i) || measured[i] is not float value)continue;
            float delta=value-engineResponses[i].Output(latest.Command.X)-engineCoupling[i]*latest.Command.Y;
            if(!float.IsFinite(delta) || Math.Abs(delta+latest.Drive)>99)return false;
            min=Math.Min(min,delta);
            max=Math.Max(max,delta);
            if(max-min>Tolerance)return false;
            total+=delta;
            count++;
        }
        if(count==0)return false;
        float offset=(float)(total/count);
        float predicted=SpeedBias(speed);
        if(Math.Abs(offset-driveBias)>3 && Math.Abs(offset-predicted)>Tolerance)return false;
        driveBias=offset;
        float bin=MathF.Round(Math.Clamp(speed,-25,25)*4)/4;
        if(bin!=0)speedResponse[bin]=offset;
        return true;
    }

    // An X selector can switch back as soon as validation sends neutral.
    // Keep the command and its watchdogs only when every independent drive
    // confirms the last nonzero request, not just the recent command range.
    internal bool VerifyDriveTransition(double now)
    {
        if(PendingValidation || expected.Count==0 || !(now-latest.Time is >=0 and <=.10) ||
            mismatchDeadline.HasValue || verifyDepthBy.HasValue || driveUnavailable ||
            !ballastReady || ReducedBallast || FeedbackDepth!=null || HasVerticalDrive ||
            vectors.Length!=0 || CompensateDrive || BrakingInput!=null ||
            !(Math.Abs(driveBias)<=.01f) || latest.Command.X==0 || !(Math.Abs(latest.Drive)>.5f) ||
            engines.Length==0 || pumps.Length==0 || DirectionFault()!=null)return false;
        for(int i=0;i<engines.Length;i++)
        {
            var motor=engines[i];
            if(Regulated(i) || engineCoupling[i]!=0 || !DriveDirection.IsStandard(motor) ||
                !motor.HasPower || !float.IsFinite(motor.Force) || !ControlWiring.Serviceable(HorizontalInputs[i]) ||
                motor.lastReceivedTargetForce is not float raw)return false;
            float target=engineResponses[i].Output(latest.Command.X);
            float observed=flipped?-raw:raw;
            if(!(target*observed>0 && Math.Abs(target-observed)<=.5f))return false;
        }
        return DepthConfirmed(now);
    }

    // A selector may be part of the transfer function (for example one
    // slope for filling tanks and another for draining). Sending neutral
    // to check it can itself flip the selector back. Keep the continuous
    // watchdog, including its original deadlines, only if the independent
    // depth receivers still confirm one actual recent command. Allow for
    // component update order without accepting the whole min/max interval.
    internal void VerifyDepthTransition(double now)
    {
        if(PendingValidation)return;
        if(expected.Count==0 || now<latest.Time || now-latest.Time>.2 ||
            HasVerticalDrive || coupling.Drive!=0 || DirectionFault()!=null)
        {RequireValidation();return;}
        // A relay and its calculator can run in successive updates. Do not
        // send neutral before that calculator can publish the new target.
        // Repeated gate changes must not renew this deadline.
        verifyDepthBy??=now+.10;
    }

    private bool DepthConfirmed(double now)
    {
        if(expected.Count==0)return false;
        for(int i=0;i<pumps.Length;i++)
        {
            var pump=pumps[i];
            if(regulators[i]!=null || pumpCoupling[i]!=0 || !BallastCoverage.CanCommand(pump) ||
                BallastCoverage.Voltage(pump,pump.Voltage)<=0)return false;
        }
        bool Matches(XVector wire)
        {
            for(int i=0;i<pumps.Length;i++)if(!PumpMatches(i,wire,wire,now))return false;
            return true;
        }
        if(Matches(latest.Command))return true;
        foreach(var sample in expected)
            if(now-sample.Time<=.1 && Matches(sample.Command))return true;
        return false;
    }

    internal void RequireValidation(bool preserveBrake=false)
    {
        PendingValidation = true;
        // A saved view may be used again after a selector change. Its old
        // speed bins must not reintroduce a correction on a new circuit.
        speedResponse.Clear();
        speedResponse[0]=0;
        driveBias = 0;
        if(preserveBrake && BrakingInput!=null)ClearCommands();
        else ClearFeedback();
    }

    internal void ClearFeedback()
    {
        Brake?.Reset();
        BrakingInput=null;
        ClearCommands();
    }

    // Completing a neutral check discards previous commands. Physics still
    // needs the independently measured brake force from this same update.
    private void ClearCommands()
    {
        verifyDepthBy=null;
        foreach(var regulator in regulators)regulator?.ForgetMotion();
        expected.Clear();
        vectorMismatch=null;
        if(vectorAxes.Length!=0)
        {
            Array.Clear(vectorAxes);
            Array.Clear(slews);
        }
        Array.Clear(responses);
        SignalDelayX=SignalDelayY=0;
        mismatchDeadline = null;
        previousFeedback = null;
        validationStarted = null;
    }
}
