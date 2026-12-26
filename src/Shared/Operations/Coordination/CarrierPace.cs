using System.Numerics;

namespace EnhancedAutopilot.Prototype;

// Owned by a single return order. Only a fresh physical observation renews
// the request. Replaying a helm command must never keep a reservation alive.
internal sealed class RecoveryRequest
{
    private double joined, renewed;
    internal int CraftId { get; private set; } = -1;
    internal PhysicsModel? Drive { get; private set; }
    internal float Range { get; private set; }
    internal bool Near { get; private set; }
    internal double JoinedAt=>joined;
    internal double SampleAt=>renewed;
    private Vector2? verifiedCarrierVelocity;
    private Vector2 verifiedCraftVelocity;

    internal bool Fresh(double now) => Drive!=null && now>=renewed && now-renewed<=.8;
    internal bool Before(RecoveryRequest? other) => other==null || joined<other.joined ||
        joined==other.joined && CraftId<other.CraftId;

    internal void Withdraw()
    {
        verifiedCarrierVelocity=null;
        Drive=null;
        CraftId=-1;
    }

    // Clearance belongs to a single docking forecast. A new measurement
    // always revokes it, including a failed approach or a change of berth.
    internal void ConfirmClosing(Vector2 carrier,Vector2 craft)
    {
        if(!Near || Drive==null)return;
        verifiedCarrierVelocity=carrier;
        verifiedCraftVelocity=craft;
    }

    internal bool ClosingAsPredicted(Vector2 carrier,Vector2 craft,double now) =>
        verifiedCarrierVelocity is {} predicted && Fresh(now) && now-renewed<=.35 &&
        Vector2.DistanceSquared(predicted,carrier)<=.25f &&
        Vector2.DistanceSquared(verifiedCraftVelocity,craft)<=.25f;

    internal bool Renew(int craftId, PhysicsModel drive, float range, bool near, double now)
    {
        verifiedCarrierVelocity=null;
        if(!double.IsFinite(now) || !float.IsFinite(range) || range<0 || !drive.CanControlDepth())
        {
            Withdraw();
            return false;
        }
        if(!Fresh(now) || CraftId!=craftId)joined=now;
        renewed=now;
        CraftId=craftId;
        Drive=drive;
        Range=range;
        Near=near;
        return true;
    }
}

// Owned by the carrier. Constrain the desired progress along the course,
// never its braking authority, selected profile, destination or helm output.
internal sealed class CarrierPace
{
    internal int ActiveId=-1;
    internal bool Limited;
    internal float TargetSpeed;
    private RecoveryRequest? tracking;
    private double joined, sampleAt;
    private float sampleRange, pursuitLimit;

    internal void Reset()
    {
        ActiveId=-1;
        Limited=false;
        TargetSpeed=0;
        tracking=null;
    }

    // The tender brakes for the moving staging point as if it were stationary.
    // A speed margin based on rated thrust alone can therefore settle at zero
    // closure. Measure progress of the queue head over distinct observations.
    // Keep the correction until the approach changes, so gaining a few metres
    // does not immediately cause the carrier to race away again.
    private float PursuitSpeed(RecoveryRequest request,float cruise,float close,float actual)
    {
        if(tracking!=request || joined!=request.JoinedAt || request.SampleAt<sampleAt)
        {
            tracking=request;
            joined=request.JoinedAt;
            sampleAt=request.SampleAt;
            sampleRange=request.Range;
            pursuitLimit=float.PositiveInfinity;
        }
        float interval=(float)(request.SampleAt-sampleAt);
        if(interval>=3)
        {
            float gain=(sampleRange-request.Range)/interval;
            float running=Math.Min(actual,Math.Min(cruise,pursuitLimit));
            float margin=Math.Min(1.5f,.3f*running);
            if(running>close && gain<margin)
                pursuitLimit=Math.Max(close,running-margin+Math.Max(0,gain));
            sampleAt=request.SampleAt;
            sampleRange=request.Range;
        }
        return Math.Min(cruise,pursuitLimit);
    }

    internal Vector2 Advance(PhysicsSnapshot carrier, Vector2 desired, RecoveryRequest? request,
        double now, float elapsed, bool capturing=false)
    {
        var (model,state)=carrier;
        float speed=desired.Length();
        if(!model.CanPredict || !state.IsFinite || !float.IsFinite(speed) || speed<=.001f ||
            !float.IsFinite(elapsed) || elapsed<0)
        {
            Reset();
            return desired;
        }
        if(request?.Fresh(now)!=true)request=null;
        if(request==null || request.Near || capturing)tracking=null;
        if(!capturing)ActiveId=request?.CraftId ?? -1;
        float target=speed;
        if(capturing && ActiveId>=0)
            target=Math.Min(speed,TargetSpeed);
        else if(request?.Drive is {} drive)
        {
            // Preserve a closing margin in both directions. The return
            // controller resumes below 70% of sustainable component speed.
            float scale=1;
            if(desired.X!=0)scale=Math.Min(scale,.65f*drive.HorizontalSpeedFor(desired.X)/Math.Abs(desired.X));
            if(desired.Y!=0)scale=Math.Min(scale,.65f*drive.VerticalSpeedFor(desired.Y)/Math.Abs(desired.Y));
            float chase=speed*scale;
            // Reach matching speed before entry into the fine approach.
            // Latch the close limit while the craft is inside the outer ring.
            float close=Math.Min(chase,1.2f);
            if(!request.Near)
                chase=PursuitSpeed(request,chase,close,Vector2.Dot(state.Velocity,desired)/speed);
            float reserve=model.BrakingReserveX(state)+Math.Abs(state.Velocity.Y)*model.FillSeconds;
            float remaining=request.Range-(CarrierApproachPolicy.ApproachRadius+12);
            float blend=request.Near ? 0 : Math.Clamp(remaining/Math.Max(12,reserve),0,1);
            target=close+(chase-close)*blend;
        }
        if(Limited && target>TargetSpeed)
        {
            // Release gradually after cancellation, handover or capture.
            // The route may still demand a lower speed at any time.
            float ramp=Math.Clamp(model.ForceFor(desired.X)/model.Mass,.35f,1.5f);
            target=Math.Min(target,TargetSpeed+ramp*Math.Min(elapsed,.5f));
        }
        Limited=target<speed-.001f;
        TargetSpeed=Limited?target:speed;
        return Limited ? desired*(target/speed) : desired;
    }
}
