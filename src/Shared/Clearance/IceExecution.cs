using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using System.Runtime.CompilerServices;

namespace EnhancedAutopilot.Prototype;

internal static partial class IceClearanceController
{
    // One instance per controlled vessel. Permission is republished after the
    // survey, whereas crew callbacks may arrive several times between surveys.
    internal sealed class ExecutionState
    {
        private readonly Dictionary<DestructibleLevelWall,ClearanceAttempt> attempts=new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Turret,Station> guns=new(ReferenceEqualityComparer.Instance);
        private sealed class Station
        {
            public double Seen;
            public DestructibleLevelWall? Wall;
            public IceTrigger Trigger;
        }

        private Steering? owner;
        private bool silent;
        private IceProtocol protocol;
        private double lastUpdate;
        // A single salvo can remove several walls between diagnostic samples.
        // Keep only value summaries, never references to retired game objects.
        private const int RetiredLimit=4;
        private Queue<string>? retired;
        private int omitted;

        internal void Reset()
        {
            attempts.Clear();guns.Clear();owner=null;retired?.Clear();omitted=0;
        }

        internal ClearanceAttempt? Attempt(DestructibleLevelWall wall)=>attempts.GetValueOrDefault(wall);
        internal bool Failed(DestructibleLevelWall wall)=>Attempt(wall) is {Fault:not ClearanceFault.None};

        // This runs before the native early returns for battery and loader work.
        // A bot assigned to a gun is not necessarily ready to engage a wall.
        internal void Attend(Turret turret,double now)
        {
            if(!guns.TryGetValue(turret,out var station))guns.Add(turret,station=new());
            station.Seen=now;
        }

        internal void Detach(Turret turret)=>guns.Remove(turret);

        internal void Triggered(Turret turret,Character actor,DestructibleLevelWall wall,bool safe)
        {
            if(Attempt(wall) is not {} attempt || !guns.TryGetValue(turret,out var station))return;
            if(!safe){attempt.Lanes|=IceLane.Fleet;station.Wall=null;return;}
            double now=Timing.TotalTimeUnpaused;
            station.Wall=wall;
            station.Trigger=new(attempt,actor.ID,now);
            attempt.Trigger(now,turret.Item.ID);
        }

        internal bool Launched(Context c,Turret turret,Character actor)
        {
            // A hitscan projectile can already have destroyed its wall before
            // the postfix runs. Use the still-live grant, not post-impact health.
            double now=Timing.TotalTimeUnpaused;
            if(c.Owner!=owner || !guns.TryGetValue(turret,out var station) || station.Wall is not {} wall ||
                Attempt(wall) is not {} attempt || !station.Trigger.Matches(attempt,actor.ID,now) ||
                !c.Ice.Contains(wall) || !IceApproved(c,wall))return false;
            attempt.Launched(now,turret.Item.ID);
            return true;
        }

        internal void Observe(Context c)
        {
            var traffic=c.IceTraffic;
            if(attempts.Count==0 && !traffic.FireAllowed && retired is not {Count:>0})return;
            double now=Timing.TotalTimeUnpaused;
            if(owner!=c.Owner || silent!=traffic.Silent || protocol!=traffic.Protocol ||
                now-lastUpdate is <0 or >.6)Reset();
            owner=c.Owner;silent=traffic.Silent;protocol=traffic.Protocol;lastUpdate=now;
            bool permitted=TrackingAllowed(c);
            foreach(var (wall,attempt) in attempts)
            {
                if(permitted && c.Ice.Contains(wall) && IceApproved(c,wall))continue;
                string end=wall.Destroyed?"destroyed":IcePassable(c,wall)?"bypassed":"withdrawn";
                retired??=new(RetiredLimit);
                if(retired.Count==RetiredLimit){retired.Dequeue();omitted++;}
                retired.Enqueue($"{RuntimeHelpers.GetHashCode(wall)}/{end}/{attempt.Launches}/{attempt.Failures}");
                attempts.Remove(wall);
            }
            if(permitted)
            {
                foreach(var wall in c.Ice)
                {
                    if(!IceApproved(c,wall))continue;
                    if(!attempts.TryGetValue(wall,out var attempt))
                        attempts.Add(wall,attempt=new(now,wall.Health));
                    attempt.Observe(now,wall.Health);
                }
            }
            if(attempts.Count==0)guns.Clear();
            foreach(var (turret,station) in guns)
                if(turret.Item.Removed || now-station.Seen>1 || !c.Connected.Contains(turret.Item.Submarine))
                    guns.Remove(turret);
            if(owner==null || !PrototypeDiagnostics.Due(owner))return;
            if(retired is {Count:>0})
            {
                c.Detail+="; iceEnd="+string.Join("|",retired);
                if(omitted!=0)c.Detail+="; iceEndOmitted="+omitted;
                retired.Clear();omitted=0;
            }
            if(attempts.Count==0)return;
            // Only inspect observed crew stations, once per diagnostic sample.
            // GetLoadedProjectiles includes linked loaders. No inventory edits.
            IceStations stations=default;
            foreach(var turret in guns.Keys)
            {
                if(!turret.IsActive || turret.Item.Condition<=0 || turret.ProjectileCount<=0)continue;
                try
                {
                    stations.Add(turret.HasPowerToShoot(),
                        turret.LaunchWithoutProjectile || turret.GetLoadedProjectiles().Any(),turret.currentTarget!=null);
                }
                catch(Exception error){PrototypeDiagnostics.Error("ice-station",error);}
            }
            c.Detail+=$"; iceCrew={guns.Count}; icePowered={stations.Powered}; iceLoaded={stations.Loaded}; iceReady={stations.Ready}; iceBusy={stations.Busy}";
            int logged=0;
            foreach(var (wall,attempt) in attempts)
            {
                if(logged++<4)c.Detail+=$"; iceWatch={RuntimeHelpers.GetHashCode(wall)}/{now-attempt.Started:0.0}s"+
                    $"/{attempt.Lanes}/gun={attempt.Gun}/trigger={attempt.LastTrigger>=attempt.Started}"+
                    $"/launch={attempt.Launches}/damage={attempt.Damage:0.0}/fault={attempt.Fault}"+
                    $"/failures={attempt.Failures}/{attempt.LastFailure}/seen={stations.Evidence(attempt,now)}";
                attempt.Lanes=IceLane.None;
            }
        }
    }

    private static bool Watches(Context c,Turret turret)=>
        c.IceTraffic.FireAllowed && c.Connected.Contains(turret.Item.Submarine) &&
        Timing.TotalTime-c.LastUpdate is >=0 and <=.6 && TrackingAllowed(c);

    internal static void ObserveGunner(Turret turret,Character? actor,bool launch)
    {
        if(!Mod.Active || !PrototypeRuntime.IsAuthority || actor is not {IsBot:true,IsPlayer:false} ||
            turret.Item.Submarine==null || !AutopilotScope.Allows(turret.Item.Submarine))return;
        foreach(var c in PrototypeRuntime.ActiveContexts)
        {
            if(!Watches(c,turret))continue;
            var state=c.IceTraffic.Execution;
            if(!launch)state.Attend(turret,Timing.TotalTimeUnpaused);
            else if(turret.currentTarget==null && state.Launched(c,turret,actor))return;
        }
    }
}
