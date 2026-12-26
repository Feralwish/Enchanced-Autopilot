using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;
namespace EnhancedAutopilot.Prototype;

using IceNavigationResult=EnhancedAutopilot.Prototype.IceController.IceNavigationResult;
using IceRequests=EnhancedAutopilot.Prototype.ClearanceRequests<Barotrauma.DestructibleLevelWall>;

internal static partial class IceClearanceController
{
    private static int nextIceToken;
    internal static int NewIceToken()
    {if(nextIceToken==int.MaxValue)nextIceToken=0;return ++nextIceToken;}

    internal static void PublishClearance(Context c,PhysicsSnapshot snapshot)
    {
        PublishTargets(c,snapshot);
        c.IceTraffic.Execution.Observe(c);
    }

    private static void PublishTargets(Context c,PhysicsSnapshot snapshot)
    {
        var traffic=c.IceTraffic;
        CancelPassableIce(c);
        foreach(var wall in traffic.Requests.Targets)
            if(Level.Loaded==null || !Level.Loaded.ExtraWalls.Contains(wall) || !WorldSurvey.ClearableIce(wall))traffic.Requests.Complete(wall);
        if(Mod.Settings.Options.Profile==FlightProfile.Silent)return;
        // Recreate the published set from live claims. A wall from yesterday's
        // route or this tick's unconfirmed prediction cannot hitch a ride.
        c.Ice.Clear();
        foreach(var wall in traffic.Requests.Targets)
            if(CurrentClaims(c,wall)!=IceClaim.None && WorldSurvey.NearIce(wall,snapshot.State.Position,220))
                c.Ice.Add(wall);
        if(c.Ice.Count==0)
        {
            traffic.FireAllowed=false;
            c.IceAims.Clear();
            if(c.IceMotion=="РАЗРЕШЕНА РАСЧИСТКА ЛЬДА")c.IceMotion="";
            return;
        }
        traffic.FireAllowed=true;c.IceFireToken=0;
        c.IceMotion="РАЗРЕШЕНА РАСЧИСТКА ЛЬДА";
    }

    private static bool WorkAllowed(Context c)=>
        Mod.Settings.Options.ClearMissionIce && c.Missions.KnownCrewOutside()==0;

    private static IceClaim CurrentClaims(Context c,DestructibleLevelWall wall)
    {
        var claims=c.IceTraffic.Requests.Claims(wall);
        return IceRequests.NeedsCrewCheck(claims) ? IceRequests.Effective(claims,WorkAllowed(c)) : claims;
    }

    // Retire the published work immediately. Only a new survey can grant it
    // again. Keep cached aim identity for the final native input check.
    internal static void ObserveWorkCrew(Context c)
    {
        var traffic=c.IceTraffic;
        if(!traffic.FireAllowed || traffic.Silent)return;
        for(int index=0;index<c.Ice.Count;index++)
        {
            if(!IceRequests.NeedsCrewCheck(traffic.Requests.Claims(c.Ice[index])))continue;
            if(WorkAllowed(c))return;
            traffic.Requests.Cancel(IceRequests.Work);
            for(int i=c.Ice.Count-1;i>=0;i--)
                if(traffic.Requests.Claims(c.Ice[i])==IceClaim.None)c.Ice.RemoveAt(i);
            if(c.Ice.Count==0)
            {
                traffic.FireAllowed=false;
                if(c.IceMotion=="РАЗРЕШЕНА РАСЧИСТКА ЛЬДА")c.IceMotion="";
            }
            traffic.Execution.Observe(c);
            return;
        }
    }

    internal static bool IcePassable(Context c,DestructibleLevelWall wall)=>
        c.IceTraffic.PassableWalls.Contains(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wall)) &&
        (CurrentClaims(c,wall)&~IceClaim.Route)==0;

    internal static void CancelPassableIce(Context c)
    {
        var traffic=c.IceTraffic;
        if(traffic.PassableWalls.Count==0)return;
        foreach(var wall in traffic.Requests.Targets)
            if(traffic.PassableWalls.Contains(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wall)))
                traffic.Requests.Release(wall,IceClaim.Route);
        traffic.ApprovedWalls.RemoveWhere(w=>IcePassable(c,w));
        traffic.RequestedWalls.RemoveWhere(w=>IcePassable(c,w));
        if(traffic.Approved is {} approved&&IcePassable(c,approved))traffic.Approved=null;
        c.Ice.RemoveAll(w=>IcePassable(c,w));
        foreach(var turret in c.IceAims.Where(pair=>pair.Value.Wall is {} wall&&IcePassable(c,wall)).Select(pair=>pair.Key).ToArray())
            c.IceAims.Remove(turret);
        if(traffic.Wall is {} blocker&&IcePassable(c,blocker))
        {c.IceFireToken=0;traffic.Token=0;traffic.DefenceClearing=false;}
        if(c.Ice.Count==0)traffic.FireAllowed=false;
    }

    internal static bool InterferesWithDeparture(Context c,PhysicsSnapshot snapshot,DestructibleLevelWall wall)
    {
        foreach(var cell in wall.Cells)
        {
            if(!WorldSurvey.IsRouteIceCell(wall,cell))continue;
            foreach(var edge in cell.Edges)
            {
                if(!edge.IsSolid)continue;
                var a=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)));
                var b=GameVector.Num(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)));
                var intent=c.Navigation.Active?c.Navigation.Goal-snapshot.State.Position:c.IceRoute;
                if(IceHazard.Interferes(c.Hull,snapshot.State.Position,snapshot.State.Velocity,intent,
                    new(a,b,GameVector.Num(wall.Body.LinearVelocity))))return true;
            }
        }
        return false;
    }

    internal static bool ApproveIceFire(Steering terminal,int token)
    {
        if(!PrototypeRuntime.IsAuthority||!Mod.Active||!AutopilotScope.Allows(terminal)||!PrototypeRuntime.Selected(terminal)||!terminal.HasPower||terminal.ControlledSub is not {} vessel||
            !PrototypeRuntime.TryContext(vessel,out var c)||c.Owner!=terminal||Timing.TotalTime-c.LastUpdate>.6||
            Mod.Settings.Options.Profile!=FlightProfile.Silent||token<=0||c.IceFireToken!=token)return false;
#if CLIENT
        if(terminal.DisableControls)return false;
#endif
        var traffic=c.IceTraffic;
        if(!traffic.FireAllowed||traffic.Token!=token||traffic.BlockedAge<10||traffic.Wall is not {} wall||Level.Loaded==null||
            !Level.Loaded.ExtraWalls.Contains(wall)||!WorldSurvey.ClearableIce(wall)||!c.Ice.Contains(wall))return false;
        traffic.Approved=wall;traffic.ApprovedWalls.Clear();traffic.ApprovedWalls.UnionWith(c.Ice);
        c.IceFireToken=0;c.IceAims.Clear();traffic.Execution.Observe(c);return true;
    }

    internal static bool IceApproved(Context c,DestructibleLevelWall wall)=>
        !IcePassable(c,wall)&&(Mod.Settings.Options.Profile!=FlightProfile.Silent
            ? CurrentClaims(c,wall)!=IceClaim.None
            : c.IceTraffic.DefenceClearing||c.IceTraffic.Approved==wall||c.IceTraffic.ApprovedWalls.Contains(wall));

    internal static bool IcePermissionCurrent(Context c)=>
        c.Owner is {} owner&&AutopilotScope.Allows(owner)&&
        (Mod.Settings.Options.Profile==FlightProfile.Silent)==c.IceTraffic.Silent&&
        (c.IceTraffic.Silent||c.IceTraffic.Protocol==Mod.Settings.Options.IceProtocol);

    private static bool TrackingAllowed(Context c)=>
        c.IceTraffic.FireAllowed && !c.Suspended && c.Owner is {HasPower:true} helm &&
#if CLIENT
        !helm.DisableControls &&
#endif
        PrototypeRuntime.Selected(helm) && IcePermissionCurrent(c);

    // Permission to request a silent clearance is not the operator's approval.
    internal static bool HasApprovedIce(Context c)
    {
        if(!TrackingAllowed(c) || Level.Loaded is not {} level)return false;
        foreach(var wall in c.Ice)
            if(IceApproved(c,wall) && level.ExtraWalls.Contains(wall) && WorldSurvey.ClearableIce(wall))return true;
        return false;
    }

    internal static void Apply(Context c,PhysicsSnapshot snapshot,IceNavigationResult result,float elapsed)
    {
        var traffic=c.IceTraffic;
        var decision=result.Decision;var walls=result.Geometry.Walls;
        var departureIntent=result.DepartureIntent;
        bool travelling=result.Travelling,planning=result.Planning,defending=result.Defending;
        bool corridorTravel=result.CorridorTravel,corridorUncertain=result.CorridorUncertain,staticObstruction=result.StaticObstruction;
        bool silent=traffic.Silent;var protocol=traffic.Protocol;
        bool PredictedBlocker(DestructibleLevelWall wall)=>corridorTravel&&
            traffic.CorridorDecision.ComparisonComplete&&!traffic.CorridorDecision.BudgetLimited&&
            traffic.CorridorDecision.BlockerId==System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wall)&&!IcePassable(c,wall);
        var blocking=walls.FirstOrDefault(w=>System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(w)==decision.WallId);
        if(traffic.Wall!=blocking)
        {
            traffic.Wall=blocking;traffic.Approved=null;traffic.ApprovedWalls.Clear();traffic.Token=blocking==null?0:NewIceToken();
            traffic.WasBlocking=false;c.IceAims.Clear();
        }
        if(traffic.WasBlocking&&!decision.PassageBlocked&&!decision.BudgetLimited)
        {
            traffic.Approved=null;traffic.ApprovedWalls.Clear();traffic.Token=blocking==null?0:NewIceToken();
            c.IceAims.Clear();
        }
        if(!decision.BudgetLimited)traffic.WasBlocking=decision.PassageBlocked;
        c.Ice.Clear();if(blocking!=null)c.Ice.Add(blocking);
        c.IceFireToken=0;
        if(decision.Mode==IceTrafficMode.Clear)
        {
            traffic.Approved=null;traffic.FireAllowed=false;c.IceAims.Clear();traffic.BlockedAge=0;c.IceMotion="";
            traffic.Blockage.Reset();traffic.DefenceClearing=false;traffic.ApprovedWalls.Clear();traffic.RequestedWalls.Clear();
            traffic.SearchAge=0;
            // The proactive protocol considers the route ahead even when the
            // immediate command has a safe stopping forecast.
            if(travelling&&!silent&&protocol==IceProtocol.ProactiveClearance&&!decision.BudgetLimited)
                foreach(var wall in walls.Where(PredictedBlocker))traffic.Requests.Request(wall,IceClaim.Route);
            PublishClearance(c,snapshot);return;
        }
        c.IceMotion=decision.Motion;
        if(staticObstruction&&decision.Mode==IceTrafficMode.Yield)c.IceMotion="УДЕРЖАНИЕ (ОБХОД ПРЕПЯТСТВИЯ НЕ НАЙДЕН)";
        // A predicted bypass is not actual progress. If it cannot move the real
        // vessel, the same ten-second escape rule still applies.
        bool obstructed=blocking!=null&&decision.PassageBlocked;
        // A freshly simulated collision identifies a real obstruction even
        // while optional distant comparisons are unfinished. Budget limits
        // alone never nominate ice or start a clearance countdown.
        bool verified=obstructed&&decision.BlockerVerified;
        bool searchUncertain=!verified&&(decision.BudgetLimited||corridorUncertain);
        // A transient local escape is not the destination. Keep the progress axis
        // pointed at the route/mission goal for this group of blocking chunks.
        var progressGoal=c.MissionPathGoal is {} missionGoal ? GameVector.Num(ConvertUnits.ToSimUnits(missionGoal)) :
            c.Route.GeometryPath is {Length:>0} routePath ? routePath[^1] : GameVector.Num(ConvertUnits.ToSimUnits(Level.Loaded.EndExitPosition));
        traffic.Blockage.Update(travelling||defending||planning&&departureIntent.LengthSquared()>1,obstructed,searchUncertain,
            snapshot.State.Position,elapsed,progressGoal-snapshot.State.Position,decision.Mode==IceTrafficMode.Bypass);
        traffic.BlockedAge=traffic.Blockage.Seconds;
        if(corridorTravel)
        {
            // The accelerated protocol measures unsuccessful completed search,
            // including while a safe short command still advances toward the ice.
            if(!searchUncertain)
                traffic.SearchAge=(verified||traffic.CorridorDecision.BlockerId!=0)&&!decision.SafePassage?
                    traffic.SearchAge+Math.Clamp(float.IsFinite(elapsed)?elapsed:0,0,.5f):0;
        }
        else traffic.SearchAge=traffic.BlockedAge;
        traffic.DefenceClearing=defending&&obstructed&&!searchUncertain&&
            (staticObstruction?decision.ProvedBlocked:traffic.Policy.NoSafeExit);
        bool noSafeExit=staticObstruction?decision.ProvedBlocked:traffic.Policy.NoSafeExit;
        bool allow=blocking!=null&&IceClearancePolicy.Begin(silent,protocol==IceProtocol.ClearRoute,
            protocol==IceProtocol.ProactiveClearance,travelling||defending,obstructed,
            searchUncertain||!verified&&!silent&&protocol==IceProtocol.ClearRoute&&!staticObstruction&&!traffic.Policy.ComparisonComplete&&
                !(corridorTravel&&traffic.CorridorDecision.ComparisonComplete)||
                corridorTravel&&protocol==IceProtocol.ProactiveClearance&&blocking!=null&&!verified&&!PredictedBlocker(blocking),
            blocking!=null&&IcePassable(c,blocking),traffic.BlockedAge,traffic.SearchAge,decision.UnsafeHold,noSafeExit,defending);
        if(traffic.FireAllowed!=allow)c.IceAims.Clear();
        traffic.FireAllowed=allow;
        if(!allow){traffic.Approved=null;traffic.ApprovedWalls.Clear();traffic.RequestedWalls.Clear();c.IceAims.Clear();}
        if(allow)
        {
            if(!silent||traffic.DefenceClearing)c.IceMotion="РАЗРЕШЕНА РАСЧИСТКА ЛЬДА";
            // Different turrets may reach different members of the obstruction.
            // Never authorize the entire local ice collection just because one chunk blocks.
            foreach(var wall in walls)
                if(wall!=blocking && !IcePassable(c,wall) && InterferesWithDeparture(c,snapshot,wall)&&
                    (protocol!=IceProtocol.ProactiveClearance||!corridorTravel||PredictedBlocker(wall)))c.Ice.Add(wall);
            if(!silent && !result.WorkSite)
                foreach(var wall in c.Ice)traffic.Requests.Request(wall,defending?IceClaim.Maneuver:IceClaim.Route);
        }
        if(silent&&!traffic.DefenceClearing&&blocking!=null&&c.Ice.Any(w=>!IceApproved(c,w))&&traffic.FireAllowed)
        {
            if(!traffic.RequestedWalls.SetEquals(c.Ice))
            {traffic.RequestedWalls.Clear();traffic.RequestedWalls.UnionWith(c.Ice);traffic.Token=NewIceToken();}
            c.IceFireToken=traffic.Token;c.IceMotion="УДЕРЖАНИЕ (ТРЕБУЕТСЯ РАЗРЕШЕНИЕ НА ОГОНЬ ПО ЛЬДУ)";
        }
        if(silent&&traffic.FireAllowed&&blocking!=null&&traffic.Approved==blocking&&c.IceFireToken==0)c.IceMotion="УДЕРЖАНИЕ (УНИЧТОЖЕНИЕ РАЗРЕШЁННОЙ ЛЕДЯНОЙ ГЛЫБЫ)";
        PublishClearance(c,snapshot);
        c.Detail+=$"; iceTraffic={decision.Mode}; immediate={decision.Immediate}; collisionSeconds={decision.CollisionSeconds:0.00}; wall={decision.WallId}; noPass={decision.ProvedBlocked}; blocked={traffic.BlockedAge:0.0}; bounded={decision.BudgetLimited}; comparison={traffic.Policy.CompletedCandidates}/{traffic.Policy.CandidateCount}; escape={traffic.Policy.HasEscape}; clearing={traffic.FireAllowed}; defenceClearing={traffic.DefenceClearing}; approval={traffic.Approved!=null}; iceProtocol={protocol}; clearanceTasks={traffic.Requests.Targets.Count}; bypassSearch={traffic.SearchAge:0.0}; unsafeHold={decision.UnsafeHold}";
    }
}
