using Barotrauma;
using Barotrauma.Items.Components;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeRuntime
{
    // Per-vessel state. A helm transfer invalidates the previous decision.
    internal sealed class Context
    {
        internal readonly DiagnosticTrail<DecisionChange> History=new();
        internal readonly SurveyCosts Costs=new();
        internal FlightRecorder? Recorder;
        internal ForecastConflict DirectConflict;
        internal int Candidates,Rejected;
        internal SurveyCost? RecordedCost;
        internal MotionPriority? ObservedPriority;
        internal CommandReason ObservedReason;
        internal HelmHandoff LastHandoff;
        internal void ObserveDecision()
        {
            bool driving=Director.Drives && !Suspended;
            // Attachment or a paused output can supersede the latest motion proposal.
            ObservedReason=CommandReasons.Committed(Director.Phase,driving,Output.CalibrationPaused,ObservedReason);
            History.Observe(Timing.TotalTime,new(Owner?.Item.ID??0,Director.Order,Director.Phase,
                driving?Demand.Source:DemandSource.None,driving?ObservedPriority:null,driving?LastPlannerMode:null,
                SonarProblem,CheckingPower,PowerHold,EmergencyStopped,IntentionalWait,Docking.DockReady,
                MissionSettled,Director.Order==NavigationOrder.Mission?ObjectiveId:-1,
                Route.Progress.RouteRetryFailures,Coordination.Limited,ControlProblem)
                {Reason=ObservedReason,DirectConflict=driving?DirectConflict.Reason:ForecastFailure.None}
                );
            FlightCapture.Decision(this);
        }
        public NavigationDirector Director;
        public NavigationDemand Demand;
        public CarrierNavigation.CarrierReturn? Return;
        public readonly CarrierCoordination Coordination=new();
        internal readonly RouteState Route = new();
        internal readonly DockingState Docking = new();
        public bool AtSelectedSite => Docking.AttachedMission is { Present:true } site && site==Missions.ActiveStop;
        public bool MissionSettled;
        public readonly HashSet<Voronoi2.VoronoiCell> CapturedCells=new();
        public readonly AvoidancePlanner Planner = new();
        public readonly LocalRoute Navigation = new();
        public EnvironmentRoute Environment=EnvironmentRoute.Empty;
        public readonly List<RouteFlow> Currents=new();
        public readonly List<RouteFlow> ForecastCurrents=new();
        public Func<NVector,NVector,float>? EnvironmentPenalty;
        public PlannerMode? LastPlannerMode;
        internal NVector? CrossingCommand;
        public bool MotionCheckPending;
        public bool MotionBudgetLimited;
        public readonly MissionNavigation Missions = new();
        internal readonly PassageMeter Meter = new();
        public readonly OperatorCallState OperatorCall=new();
        public readonly CommandSmoother Smoother=new();
        public readonly PhysicsCapture.BallastHistory BallastHistory=new();
        // Detached value from the last control update. Observers never need
        // to trigger a second physics capture to record a frame.
        public PhysicsSnapshot? LastPhysics;
        public float SmoothingFraction=1;
        public bool EmergencyStopped,Suspended;
        public double NextAutomaticCalibration;
        public bool? MissionMode;
        public int ObjectiveId=-1;
        public NVector? MissionAnchor;
        public MissionBerthRecovery? BerthRecovery;
        public NVector[]? MissionNodes;
        public XVector? MissionPathGoal;
        public double LastMissionPath=-100;
        public string MissionMotion="";
        public bool MissionApproachAttempted, MissionApproachUnavailable;
        public bool MissionKeepDistance;
        public readonly ApproachController.WreckApproach Wreck=new();
        public readonly StationController.MissionStandby Standby=new();
        public ApproachController.MissionApproachClearance? MissionIce;
        public string MissionApproachDetail="";
        public readonly MissionApproach.Search ApproachSearch=new();
        public float SurveyRadius=>Math.Max(Math.Max(ApproachSearch.RequestedRadius,MissionIce?.Survey.RequestedRadius??0),
            MissionMode==true?Missions.HeldAccessRadius:0);
        public readonly IceController.IceTrafficState IceTraffic=new();
        public string IceMotion="";
        public int IceFireToken;
        public readonly FlightProfiles Profiles = new();
        public bool ObstaclesCaptured, ObstaclesComplete, ObstacleCommitted;
        public DockingAlignment? ObstacleAlignment;
        public readonly GroundingMonitor Grounding = new();
        public Submarine? ImpactVessel;
        public readonly CombatDirector Combat = new();
        public readonly List<WeaponSector> Weapons = new(16);
        public readonly List<ObstacleEdge> Edges = new(512);
        public NVector[] Hull = Array.Empty<NVector>();
        public readonly VesselHullGeometry HullGeometry=new();
        public Submarine[] Connected = Array.Empty<Submarine>();
        public XVector[] Offsets = Array.Empty<XVector>();
        public readonly HelmOwnership<Steering> Posts=new();
        public Steering? Owner;
        internal readonly HelmOutput Output = new();
        public bool HoldingSettled, QuietHold;
        public readonly List<CreatureThreat> Threats = new(ContactSurvey.NearbyCount);
        internal List<CreatureThreat>? AllContacts;
        public readonly HashSet<int> MissionTargets = new();
        public readonly List<DestructibleLevelWall> Ice = new(4);
        public readonly Dictionary<Turret,IceClearanceController.IceAim> IceAims = new();
        public NVector IceRoute;
        public NVector[] IceRouteNodes=Array.Empty<NVector>();
        public float UntilPlan;
        public double GeometryMilliseconds,LastGeometryMilliseconds;
        public double LastUpdate = -100;
        internal XVector LastHelmPosition;
        internal double SelectorObservedAt=double.NegativeInfinity;
        internal XVector SelectorOrigin;
        public bool IntentionalWait;
        public string Detail = "";
        public string ControlProblem="";
        public bool UncontrolledDescent;
        public readonly DescentMonitor Descent = new();
        public NVector? DescentAnchor;
        public double DescentSample = double.NaN;
        public int DescentTopology;
        public readonly HashSet<ObstacleEdge> Seabed=new();
        public float? LandingX;
        public readonly StartupPowerWindow PowerWindow = new();
        public readonly StartupPowerReadings PowerReadings = new();
        public bool CheckingPower;
        public bool PowerHold;
        public (double Time, NVector Position)? PropulsionInterruption;
        public NVector? PowerHoldAnchor;
        public SonarNavigationProblem SonarProblem;
        public readonly SonarPowerWindow SonarPower = new();
        public NVector? SonarAnchor;
    }
}
