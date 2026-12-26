using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal sealed partial class ControlPaths
{
    internal SavedControlPath[]? Save(CalibrationWiring wiring)
    {
        var result=new List<SavedControlPath>(routes.Count);
        foreach(var (pin,kind) in routes)
        {
            string key=wiring.Key(pin.Item);
            if(key.Length==0 || wiring.Resolve(key)!=pin.Item)return null;
            result.Add(new(key,pin.Name,kind,mounts?.Contains(pin)==true));
        }
        return result.ToArray();
    }

    internal static ControlPaths? Restore(SavedControlPath[]? saved,CalibrationWiring wiring,
        ControlCalibration profile,ControlPaths active)
    {
        var known=new ControlPaths();
        if(saved==null)
        {
            // Older profiles only identify the devices actually measured.
            // Do not infer cross-input wiring from a different pump mode.
            foreach(var pin in profile.HorizontalInputs)known.routes[pin]=active.routes.GetValueOrDefault(pin,(byte)5);
            foreach(var pin in profile.VerticalInputs)known.routes[pin]=active.routes.GetValueOrDefault(pin,(byte)10);
            if(active.mounts!=null)
                foreach(var pin in active.mounts)
                    if(known.routes.ContainsKey(pin))(known.mounts??=[]).Add(pin);
            if(!known.Covers(active))return null;
        }
        else
        {
            foreach(var entry in saved)
            {
                if(entry==null || string.IsNullOrEmpty(entry.Device) ||
                    entry.Input is not ("set_force" or "set_targetlevel" or "set_speed") ||
                    entry.Sources is not (1 or 2 or 3 or 5 or 7 or 10 or 11 or 15) ||
                    wiring.Resolve(entry.Device)?.connections is not {} pins ||
                    !pins.TryGetValue(entry.Input,out var pin) || !known.routes.TryAdd(pin,entry.Sources))return null;
                // A legacy horizontal direct input (bit 1 without bit 4)
                // proves the wire. An old code 5 by itself cannot prove it.
                if(entry.DirectMount)
                {
                    if(pin.Name!="set_force" || (entry.Sources&1)==0)return null;
                    (known.mounts??=[]).Add(pin);
                }
                // Legacy code 1 proves a direct path even behind a currently
                // open relay. Code 5 alone cannot distinguish a signal mixer.
                else if((entry.Sources&5)==1 && ControlWiring.RotatingMount(pin))
                    (known.mounts??=[]).Add(pin);
            }
        }
        if(!profile.VectorPathsMatch(pin=>known.routes.GetValueOrDefault(pin)) ||
            profile.HorizontalInputs.Any(pin=>(known.routes.GetValueOrDefault(pin)&1)==0) ||
            profile.VerticalInputs.Any(pin=>(known.routes.GetValueOrDefault(pin)&2)==0))return null;
        return known;
    }

    // A native reserve is allowed only after the actual command arrived on
    // both independent paths, with no unexplained contribution elsewhere.
    internal ControlCalibration? Reserve(ControlCalibrationTrial trial,float neutral)
    {
        if(!HasDirectPair || !RequiresTest)return null;
        foreach(var pin in Pins)
            if(!IsDirect(pin) && !trial.ProvedIdle(pin))return null;
        return trial.DirectResponse(Pins.Where(IsDirect),neutral);
    }

    internal bool MissingDepthControl(HashSet<Item> used) =>
        routes.Any(p=>(p.Value&2)!=0 && !used.Contains(p.Key.Item));

    internal bool CoversExceptDrive(ControlPaths current,Connection motor)
    {
        if(DepthSource(motor)!=false || current.DepthSource(motor)!=false)return false;
        foreach(var (pin,kind) in current.routes)
            if(pin!=motor && !SameInput(pin,routes.GetValueOrDefault(pin)^kind,current.mounts?.Contains(pin)==true))
                return false;
        return true;
    }
}

internal enum CoverageState { Ready, Interrupted, Unmeasured }

// Keep the complete calibration unchanged across relay and power changes.
// Rebuild its working inverse only when the set of connected inputs changes.
internal sealed class ControlCoverage(ControlPaths measured,ControlCalibration source)
{
    private ControlPaths? last;
    private ControlCalibration? working;
    private bool angleBlocked;
    private LinearDrivePath? throttle;
    private int driveRevision,depthRevision;
    private bool trackingScale;
    private readonly bool canScale=source.CanScaleDrive();
    private Connection[] standby=[],disconnected=[];
    private HashSet<Connection>? awakened;
    private Dictionary<Connection,(float? Level,float Flow,double? Released)>? hijacked;
    private int revision;
    internal string Interruption { get; private set; }="";
    private bool covered;
    internal bool Reduced=>working!=null && (!ReferenceEquals(working,source) || standby.Length>0);
    internal void ObserveBrake(double now)=>working?.Brake?.Observe(now);
    internal bool CanRecover(Steering helm,HashSet<Submarine> owned)
    {
        if(Select(helm,owned,out _)!=CoverageState.Ready)return false;
        // A failed probe sends neutral. A zero reading on the same live
        // branch isn't a switch-off and must not renew the retry budget.
        if(awakened==null)return true;
        foreach(var pin in awakened)
            if(last!.Contains(pin) && ControlStandby.Supplied(pin))return false;
        awakened.Clear();
        return true;
    }

    // A pump can retain the setpoint imposed by flora after the game clears
    // Hijacked. Keep sending the calibrated idle wire while the circuit catches
    // up. A new reading or a bounded wait hands control to normal validation.
    private bool WaitingForPump(ControlCalibration active,double now)
    {
        if(hijacked is not {Count:>0})return false;
        bool waiting=false;
        foreach(var pin in active.BallastInputs)
        {
            if(!hijacked.TryGetValue(pin,out var prior))continue;
            var pump=pin.Item.GetComponent<Pump>();
            if(pump==null || pump.TargetLevel!=prior.Level ||
                !prior.Level.HasValue && pump.FlowPercentage!=prior.Flow ||
                prior.Released is double start && (now<start || now-start>=1.5))
            {
                hijacked.Remove(pin);
                continue;
            }
            if(!prior.Released.HasValue)hijacked[pin]=(prior.Level,prior.Flow,now);
            waiting=true;
        }
        return waiting;
    }

    internal CoverageState Select(Steering helm,HashSet<Submarine> owned,out ControlCalibration? active)
    {
        bool changed=last==null || !last.Matches(helm,owned);
        int currentDrive=ControlWiring.DriveRevision(helm);
        bool driveChanged=driveRevision!=currentDrive;
        bool directBefore=throttle is {Direct:true,Gain:not null};
        bool scaleChanged=false;
        if(!changed && canScale &&
            (throttle is {Unchanged:false} || driveChanged))
        {
            var next=LinearDrivePath.Capture(helm,source.HorizontalInputs[0]);
            // Compare against the curve actually in use, not the last memory
            // string. Small consecutive changes can add up to a real step.
            scaleChanged=next?.Gain is float nextGain && throttle?.Gain!=null && working!=null
                ? !working.MatchesGain(nextGain)
                : next?.Gain!=throttle?.Gain || (next==null)!=(throttle==null);
            if(!scaleChanged && next?.Gain!=null)throttle=next;
        }
        if(changed || scaleChanged || angleBlocked && source.DirectionFault(last!.Contains)==null)
        {
            bool switching=last!=null;
            var previous=working;
            bool sameReceivers=previous!=null &&
                standby.Length==0 && disconnected.Length==0 && awakened is not {Count:>0};
            bool transfer=sameReceivers && throttle?.Gain!=null;
            last=ControlPaths.Capture(helm,owned);
            // Matches may have returned early on X. Capture has now visited Y.
            transfer &= depthRevision==ControlWiring.DepthRevision(helm);
            depthRevision=ControlWiring.DepthRevision(helm);
            revision=ControlWiring.SignalRevision(helm);
            driveRevision=ControlWiring.DriveRevision(helm);
            covered=measured.Covers(last);
            working=covered?source.SelectAvailable(last.Contains):null;
            throttle=null;
            if(canScale && measured.CoversExceptDrive(last,source.HorizontalInputs[0]))
            {
                throttle=LinearDrivePath.Capture(helm,source.HorizontalInputs[0]);
                trackingScale|=throttle!=null;
                if(trackingScale)
                {
                    covered=throttle?.Gain!=null;
                    var subset=covered?source.SelectAvailable(last.Contains):null;
                    working=throttle?.Gain is float gain?subset?.WithDriveGain(gain):null;
                }
            }
            angleBlocked=covered && working==null && source.DirectionFault(last.Contains)!=null;
            if(working!=null)
            {
                // Both pump inputs can be wired. FeedbackMatches verifies which
                // mode is in control. A distinct silent motor/pump is monitored.
                var used=working.DriveInputs.Concat(working.BallastInputs).Select(p=>p.Item).ToHashSet();
                // Idle tanks still carry water. The remaining ballast must
                // be able to cross neutral with that fixed load on board.
                if(measured.MissingDepthControl(used))working.RequireDepthCheck();
                standby=last.Pins.Where(p=>!used.Contains(p.Item)).ToArray();
                // Flow from another, still measured input on the same pump
                // is verified by FeedbackMatches, not by an idle-flow check.
                disconnected=measured.Pins.Where(p=>!last.Contains(p) && !used.Contains(p.Item)).ToArray();
                working.Brake=BrakeAssist.Capture(helm,owned,last,working,standby);
                if(switching)
                {
                    // Closing an unused input on a live pump leaves the
                    // measured input unchanged. Keep its confirmation window
                    // and timeout even if the secondary pin pulses constantly.
                    if(sameReceivers && ReferenceEquals(previous,working) && !driveChanged && !scaleChanged &&
                        standby.Length==0 && disconnected.Length==0)
                        working.VerifyDepthTransition(Timing.TotalTime);
                    else working.RequireValidation();
                    if(transfer && throttle?.Gain is float next && !previous!.MatchesGain(next) &&
                        standby.Length==0 && disconnected.Length==0)
                        working.TryTransferGainFrom(previous,Timing.TotalTime);
                }
            }
            else disconnected=measured.Pins.Where(p=>!last.Contains(p)).ToArray();
        }
        else if(revision!=ControlWiring.SignalRevision(helm))
        {
            // Different circuits may feed the same physical receiver.
            revision=ControlWiring.SignalRevision(helm);
            // Do not keep restarting a pending check when an unrelated
            // auxiliary relay toggles faster than the feedback window.
            driveRevision=currentDrive;
            bool depthChanged=depthRevision!=ControlWiring.DepthRevision(helm);
            depthRevision=ControlWiring.DepthRevision(helm);
            if(working is {PendingValidation:false})
            {
                // A proven, unchanged linear drive and independent Y inputs
                // cannot be interrupted by a selector on an auxiliary motor.
                if(driveChanged && (working.HasVerticalDrive || working.BallastInputs.Any(p=>last!.DepthSource(p)!=true)))
                    working.RequireValidation();
                else if(driveChanged && (!directBefore || throttle is not {Direct:true,Gain:not null}))
                {
                    // A selector can switch between two measured X paths as
                    // soon as X leaves neutral. Never infer a successful
                    // transfer from neutral, another receiver or a Y change.
                    if(depthChanged || standby.Length!=0 || disconnected.Length!=0 || awakened is {Count:>0} ||
                        !working.VerifyDriveTransition(Timing.TotalTime))working.RequireValidation();
                }
                else if(depthChanged)working.VerifyDepthTransition(Timing.TotalTime);
            }
        }
        active=working;
        Interruption="";
        if(!covered)return CoverageState.Unmeasured;
        if(disconnected.Length>0)
            foreach(var pin in source.BallastInputs)
                if(owned.Contains(pin.Item.Submarine) && pin.Item.GetComponent<Pump>() is {Hijacked:true} pump)
                    (hijacked??=[])[pin]=(pump.TargetLevel,pump.FlowPercentage,null);
        if(working?.DirectionFault()=="AnalysisDriveDirectionChanged")
        {
            Interruption="ИЗМЕНИЛОСЬ НАПРАВЛЕНИЕ ТЯГИ";
            return CoverageState.Interrupted;
        }
        if(working==null)
        {
            if(angleBlocked)
            {
                Interruption="ИЗМЕНИЛОСЬ НАПРАВЛЕНИЕ ТЯГИ";
                return CoverageState.Interrupted;
            }
            foreach(var pin in disconnected)
            {
                if(owned.Contains(pin.Item.Submarine) && ControlWiring.Serviceable(pin))continue;
                Interruption=pin.Name=="set_force"?"ДВИГАТЕЛЬ НЕДОСТУПЕН":"БАЛЛАСТНЫЕ НАСОСЫ НЕДОСТУПНЫ";
                return CoverageState.Interrupted;
            }
            Interruption=ControlWiring.TemporarilyUnavailableRecipients(helm,ControlPaths.Drive).Any(measured.Contains) ||
                ControlWiring.TemporarilyUnavailableRecipients(helm,ControlPaths.Depth).Any(measured.Contains)
                ?"ЦЕПЬ УПРАВЛЕНИЯ ПЕРЕКРЫТА РЕЛЕ":"НЕТ СВЯЗИ С ПРИЁМНИКОМ WI-FI";
            return CoverageState.Interrupted;
        }
        foreach(var pin in disconnected)
            // An undocked craft may be driving independently, even on the
            // same radio channel. Its thrust no longer acts on this hull.
            if(owned.Contains(pin.Item.Submarine) && ControlWiring.Serviceable(pin) && !ControlStandby.Settled(pin))
            {
                Interruption="ПРОВЕРКА СОХРАНЁННОЙ КАЛИБРОВКИ";
                return CoverageState.Interrupted;
            }
        bool idle=true;
        var brake=working.Brake;
        working.BrakingInput=null;
        foreach(var pin in standby)
        {
            if(brake?.Pin==pin && brake.TakeViolation())
            {
                (awakened??=[]).Add(pin);
                idle=false;
                continue;
            }
            if(ControlStandby.Idle(pin))
            {
                if(brake?.Pin==pin)brake.Reset();
                continue;
            }
            if(brake?.Pin==pin && brake.Confirmed(Timing.TotalTime))
                working.BrakingInput=pin;
            else
            {
                (awakened??=[]).Add(pin);
                idle=false;
            }
        }
        if(!idle)return CoverageState.Unmeasured;
        if(WaitingForPump(working,Timing.TotalTime))
        {
            Interruption="ПРОВЕРКА СОХРАНЁННОЙ КАЛИБРОВКИ";
            return CoverageState.Interrupted;
        }
        return CoverageState.Ready;
    }
}
