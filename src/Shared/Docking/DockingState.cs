using Barotrauma;
using Barotrauma.Items.Components;
using NVector=System.Numerics.Vector2;

namespace EnhancedAutopilot.Prototype;

// Only Docking changes the selected pair, its readiness and its timer.
// The physical attachment can outlive an order, a route or a helm transfer.
internal sealed class DockingState
{
    private readonly AutoDockingClock clock = new();
    internal int Remaining => clock.Remaining;
    internal DockingAlignment? Alignment { get; private set; }
    internal bool AlignmentAttempted { get; private set; }
    internal double NextDockSearch { get; private set; }
    internal bool DockReady { get; private set; }
    internal DockingController.MissionBerthing? MissionDock { get; private set; }
    internal DockingAlignment? MissionAttachment { get; private set; }
    internal MissionStopSource? AttachedMission { get; private set; }
    internal bool MissionSecured { get; private set; }
    internal bool DockingInProgress => Alignment != null || MissionDock?.Pair != null || MissionAttachment != null;

    internal void RevokeClearance()
    {
        DockReady = false;
        clock.Reset();
    }

    internal void SetReadiness(bool ready) => DockReady = ready;
    // A settings veto must interrupt a delayed auto-couple even if it is lifted
    // before the next navigation tick. Manual docking remains available.
    internal void InterruptAutomaticDocking()=>clock.Reset();
    internal bool AdvanceTimer(DockingMode mode, int seconds, long ports, bool ready, float dt, bool clearToCouple) =>
        clock.Update(mode, seconds, ports, ready, dt, clearToCouple);

    internal bool BeginSearch(double now)
    {
        if (now < NextDockSearch) return false;
        NextDockSearch = now + 1;
        return true;
    }

    internal void RetrySearch() => NextDockSearch = 0;

    internal void SelectArrival(DockingAlignment? pair, double now)
    {
        SelectPair(pair);
        AlignmentAttempted = true;
        NextDockSearch = now + 1;
    }

    internal void SelectPair(DockingAlignment? pair)
    {
        if (!ReferenceEquals(Alignment, pair)) RevokeClearance();
        Alignment = pair;
    }

    internal void LoseAlignment()
    {
        SelectPair(null);
        AlignmentAttempted = false;
    }

    internal void ResetApproach()
    {
        RevokeClearance();
        Alignment = null;
        AlignmentAttempted = false;
        NextDockSearch = 0;
        MissionDock = null;
    }

    internal void SetSurvey(DockingController.MissionBerthing? survey) => MissionDock = survey;

    internal void Attach(DockingAlignment pair, MissionStopSource mission)
    {
        MissionAttachment = pair;
        AttachedMission = mission;
        MissionSecured = false;
    }

    internal void MarkSecured() => MissionSecured = true;

    internal void Detach()
    {
        MissionAttachment = null;
        MissionSecured = false;
        AttachedMission = null;
    }
}

internal static partial class DockingController
{
    // Belongs to one objective on one vessel. A rejected berth is not a new
    // reason to recalculate the entire mission route on every planning tick.
    internal sealed class MissionBerthing
    {
        internal MissionStopSource Source;
        internal Queue<DockingAlignment>? Candidates;
        internal DockingAlignment? Pair;
        internal readonly MissionDockProgress Progress=new();
        internal bool Exhausted;
        internal float RetryWithin;
        internal NVector? BlockedFrom;
        internal MissionDockBlockage? Ice;
        internal MissionPortWatch? Ports;
        internal string? Rejection;
        internal string? Contact;
        internal void ReviewPorts(Steering helm,Submarine host,bool ready) =>
            Ports=MissionPortWatch.Capture(helm,host,ready,Ports);

        internal void NoOpening(float distance,float radius)
        {
            Exhausted=true;
            RetryWithin=BlockedFrom.HasValue && distance>radius+12?radius+10:0;
        }

        // Candidates also marks an active hull survey. Park the untried tail
        // while aligning so that live clearance checks cannot edit that survey.
        private Queue<DockingAlignment>? untried;
        internal void BeginAlignment()
        {
            untried=Candidates is {Count:>0}?Candidates:null;
            Candidates=null;
            Ice=null;BlockedFrom=null;Rejection=null;Contact=null;
        }

        internal MissionBerthing Interrupted()
        {
            // Transfer only the untried pairs, never the active or rejected ones.
            // Each must still pass live access, geometry and crew checks.
            var next=new MissionBerthing
            {
                Source=Source,Ports=Ports,Candidates=untried,Exhausted=untried==null,Rejection="alignment interrupted"
            };
            untried=null;
            return next;
        }

        internal bool Checking=>!Exhausted && Candidates is {Count:>0};
    }
}
