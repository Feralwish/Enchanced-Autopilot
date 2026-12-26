namespace EnhancedAutopilot.Prototype;

internal enum ClearanceFault { None, NoLaunch, NoDamage }

[Flags]
internal enum IceLane { None=0, OutOfSector=1, Obstructed=2, Fleet=4, Visible=8, Offered=16 }

// Evidence, not an inference that a gunner is at fault. In particular a
// loader with no ready projectile may still have spare ammunition in storage.
internal struct IceStations
{
    internal int Active,Powered,Loaded,Ready,Busy;

    internal void Add(bool power,bool loaded,bool busy)
    {
        Active++;
        if(power)Powered++;
        if(loaded)Loaded++;
        if(!power || !loaded)return;
        Ready++;
        if(busy)Busy++;
    }

    internal readonly string Evidence(ClearanceAttempt attempt,double now)
    {
        if(now-attempt.LastLaunch<=1)return "launch";
        if(now-attempt.LastTrigger<=1)return "trigger";
        if(Active==0)return "no-active-crew-gun";
        if(Powered==0)return "no-power";
        if(Loaded==0)return "no-loaded-round";
        if(Ready==0)return "no-ready-gun";
        if(Busy==Ready)return "other-target";
        if((attempt.Lanes&IceLane.Offered)!=0)return "offered";
        if((attempt.Lanes&IceLane.Visible)!=0)return "other-wall";
        if((attempt.Lanes&IceLane.Fleet)!=0)return "hull";
        if((attempt.Lanes&IceLane.Obstructed)!=0)return "sightline";
        return (attempt.Lanes&IceLane.OutOfSector)!=0?"range-or-sector":"not-observed";
    }
}

// One continuous grant for one wall on one vessel. Observations of damage
// (including a player's shots) cannot acknowledge a crew launch or open a route.
internal sealed class ClearanceAttempt(double now,float health)
{
    internal const double Window=10;
    internal readonly double Started=now;
    private double launchDue=now+Window, damageDue=double.PositiveInfinity;
    private double lastOffer=now,retrySince=now;
    private float previous=health;
    internal int Launches {get;private set;}
    internal int Failures {get;private set;}
    internal float Damage {get;private set;}
    internal ClearanceFault Fault {get;private set;}
    internal ClearanceFault LastFailure {get;private set;}
    internal double LastLaunch {get;private set;}=double.NegativeInfinity;
    internal double LastTrigger {get;private set;}=double.NegativeInfinity;
    internal ushort Gun {get;private set;}
    internal IceLane Lanes=IceLane.None;

    internal void Offered(double time)
    {lastOffer=time;Lanes|=IceLane.Offered;}

    internal void Trigger(double time,ushort gun)
    {LastTrigger=time;Gun=gun;}

    internal void Launched(double time,ushort gun)
    {
        // A late first shot between two planner ticks must not hide the timeout.
        if(time>launchDue)Fail(ClearanceFault.NoLaunch,time);
        LastLaunch=time;Gun=gun;Launches++;
        if(Fault==ClearanceFault.NoLaunch)Fault=ClearanceFault.None;
        launchDue=time+Window;
        // Repeated shots do not extend the deadline for the first effect.
        if(double.IsPositiveInfinity(damageDue))damageDue=time+Window;
    }

    internal void Observe(double time,float remaining)
    {
        if(float.IsFinite(remaining))
        {
            if(remaining<previous)
            {
                Damage+=previous-remaining;
                damageDue=double.PositiveInfinity;
                if(Fault==ClearanceFault.NoDamage)Fault=ClearanceFault.None;
            }
            previous=remaining;
        }
        if(time>=launchDue)Fail(ClearanceFault.NoLaunch,time);
        else if(time>=damageDue)Fail(ClearanceFault.NoDamage,time);
    }

    private void Fail(ClearanceFault fault,double time)
    {
        Fault=LastFailure=fault;Failures++;
        if(fault==ClearanceFault.NoLaunch)
        {
            // Freeze the most recent service at each deadline. Otherwise
            // simultaneously overdue walls either starve or swap every frame.
            retrySince=Math.Max(lastOffer,LastLaunch);
            launchDue=time+Window;
            damageDue=double.PositiveInfinity;
        }
        else damageDue=time+Window;
    }

    // Break ties only within a request class. A berth or emergency always
    // outranks route preparation. Keep the chosen point until another timeout.
    internal double RetrySince=>Fault==ClearanceFault.NoLaunch ? retrySince : double.PositiveInfinity;
}

// A trigger request does not prove a launch. Match the native launch callback
// to this exact crew member, turret (owner of this stamp), and grant instance.
internal readonly record struct IceTrigger(ClearanceAttempt Attempt,ushort Operator,double Time)
{
    internal bool Matches(ClearanceAttempt current,ushort actor,double now)=>
        ReferenceEquals(Attempt,current) && Operator==actor && now-Time is >=0 and <=.25;
}
