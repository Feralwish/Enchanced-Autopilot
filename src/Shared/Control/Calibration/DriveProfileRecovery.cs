using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// A selector may change the power supply, the signal gain, or both.
// Only a rejected response can park a previously verified profile.
internal sealed class DriveProfileRecovery(ControlCalibration profile,Steering helm)
{
    private readonly bool[] supplied=profile.HorizontalInputs.Select(ControlStandby.Supplied).ToArray();
    private readonly IReadOnlyList<Func<bool>> relays=ControlWiring.DriveRelays(helm);
    private IReadOnlyList<Func<bool>>? equivalent;
    private int revision=ControlWiring.DriveRevision(helm);
    private double? changedAt;
    internal bool Parked { get; private set; }

    private bool SameSupply()
    {
        for(int i=0;i<supplied.Length;i++)
            if(ControlStandby.Supplied(profile.HorizontalInputs[i])!=supplied[i])return false;
        return true;
    }

    private static bool Matches(IReadOnlyList<Func<bool>> checks)
    {
        for(int i=0;i<checks.Count;i++)if(!checks[i]())return false;
        return true;
    }

    private bool OriginalDrive()=>SameSupply() && (Matches(relays) || equivalent!=null && Matches(equivalent));

    // Keep at most one alternate, proven under load. A zero reading after
    // a gain change, or a stale sample on the switching tick, proves nothing.
    internal void ObserveDrive(double now)
    {
        if(relays.Count==0 || Parked)return;
        int current=ControlWiring.DriveRevision(helm);
        if(current!=revision)
        {
            revision=current;
            changedAt=OriginalDrive()?null:now;
            return;
        }
        if(changedAt is not double start || now-start<.25 || !SameSupply() ||
            !profile.VerifyDriveTransition(now))return;
        var selectors=ControlWiring.DriveRelays(helm);
        if(selectors.Count>0)equivalent=selectors;
        changedAt=null;
    }

    internal bool WaitingForDrive=>Parked && !OriginalDrive();

    internal bool Accepts(ControlCalibration? active,ControlPaths? paths,Steering terminal,HashSet<Submarine> owned) =>
        ReferenceEquals(helm,terminal) && ReferenceEquals(active,profile) && !WaitingForDrive && paths?.Matches(terminal,owned)==true;

    internal bool TryPark(ControlCalibration rejected)
    {
        if(!ReferenceEquals(rejected,profile))return false;
        // Two branches can agree only at saturation. A later rejection on
        // the alternate revokes that branch, not the measured baseline.
        if(SameSupply() && !Matches(relays) && equivalent!=null && Matches(equivalent))
            equivalent=null;
        else if(Parked || OriginalDrive())return false;
        changedAt=null;
        Parked=true;
        profile.RequireValidation();
        return true;
    }

    internal void Confirmed()
    {
        if(!profile.PendingValidation)Parked=false;
    }
}
