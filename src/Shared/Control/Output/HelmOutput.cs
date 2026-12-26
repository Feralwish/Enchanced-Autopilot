using Barotrauma;
using Barotrauma.Items.Components;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

// Each helm owner has a separate command path. A repeated frame reuses the
// motion request, never the signal already encoded for the vessel wiring.
internal sealed class HelmOutput
{
    internal XVector Requested { get; private set; }
    internal XVector Sent { get; private set; }
    internal ControlCalibration? Calibration { get; private set; }
    internal bool CalibrationPaused { get; private set; }

    internal void Request(XVector command) => Requested = command;

    internal bool BindCalibration(ControlCalibration? calibration, bool paused)
    {
        bool changed = !ReferenceEquals(Calibration, calibration);
        Calibration = calibration;
        CalibrationPaused = paused;
        return changed;
    }

    internal bool SendDriveCommand(Steering terminal,StartupPowerWindow? startup=null,bool attached=false)
    {
        var now=Timing.TotalTime;
        var probe=startup?.Pending??StartupProbe.None;
        bool sent=false;
        XVector wire;
        if(CalibrationPaused || probe!=StartupProbe.None && !startup!.CanProbe(now))
            wire=Calibration?.IdleWire??default;
        else if(Calibration is {} calibration)
        {
            // Still register expected feedback during validation. An actual
            // motion request with Y=0 may legitimately use nonzero lift.
            if(probe==StartupProbe.None)wire=calibration.Encode(Requested,terminal.NeutralBallastLevel,now,
                idle:attached || calibration.PendingValidation && Requested==default);
            else sent=calibration.EncodeProbe(Requested,terminal.NeutralBallastLevel,now,probe,out wire);
        }
        else
        {
            wire=Requested;
            sent=((probe & StartupProbe.Drive)!=0 && wire.X!=0) ||
                ((probe & StartupProbe.Lift)!=0 && wire.Y!=0) || (probe & StartupProbe.Pump)!=0;
        }
        NativeHelm.Write(terminal, wire);
        RecordSent(terminal, wire);
        if(sent)startup!.RecordCommand(now);
        return sent;
    }

    private void RecordSent(Steering helm, XVector wire)
    {
        Sent = wire;
        // Tactical Sonar publishes through its own adapter.
        if (!TacticalBridge.IsTactical(helm)) PrototypeNetwork.Publish(helm, wire);
    }

    // A client receives the encoded signal. It owns neither the calibration nor publication.
    internal static void ApplyReplicated(Steering helm) => NativeHelm.Write(helm, PrototypeNetwork.Read(helm));

    internal static void SendTrial(Steering helm, Submarine vessel, bool automatic, XVector command)
    {
        NativeHelm.Write(helm, command);
        if (automatic && PrototypeRuntime.TryContext(vessel, out var context) && context.Owner == helm)
            context.Output.RecordSent(helm, command);
    }

    internal void SetIdle(Steering helm, XVector idle)
    {
        NativeHelm.Write(helm, idle);
        Requested = Sent = idle;
    }

    internal void ClearCommand() => Requested = Sent = default;

    internal void Suspend()
    {
        Calibration?.ClearFeedback();
        BindCalibration(null, false);
        Sent = default;
    }
}
