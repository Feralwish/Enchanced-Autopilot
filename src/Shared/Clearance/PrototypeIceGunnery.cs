using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;
namespace EnhancedAutopilot.Prototype;

internal static partial class IceClearanceController
{
    internal readonly record struct IceAim(double Time,DestructibleLevelWall? Wall,XVector Point);

    internal static bool IceShotClearsFleet(Turret turret,Submarine[] connected,XVector targetWorld,bool useBarrelDirection)
    {
        float projectileSpread=0;
        foreach(var projectile in turret.GetLoadedProjectiles())
            projectileSpread=Math.Max(projectileSpread,Math.Abs(projectile.Spread)*
                (projectile.StaticSpread?Math.Max(0,projectile.HitScanCount-1):1));
        float spread=Math.Abs(turret.Spread)+projectileSpread;
        if(!float.IsFinite(spread))return false;
        var muzzle=turret.GetFiringPosition();
        if(turret.AlternatingFiringOffset&&!turret.useFixedFiringPos)
        {
            // Launch toggles the lateral firing offset before spawning a projectile.
            var offset=turret.FiringOffset;
            float nextX=turret.flipFiringOffset?offset.X:-offset.X;
            var next=turret.GetBarrelFiringPosition(false)+MathUtils.RotatePoint(
                new XVector(-offset.Y,-nextX)*turret.Item.Scale,-turret.BarrelRotation);
            if(!ClearsFrom(next))return false;
            if(turret.ProjectileCount==1)return true;
        }
        return ClearsFrom(muzzle);

        bool ClearsFrom(XVector position)=>IceShotClearsFleetFrom(turret,connected,
            ConvertUnits.ToSimUnits(position),targetWorld,useBarrelDirection,spread);
    }

    private static bool IceShotClearsFleetFrom(Turret turret,Submarine[] connected,XVector muzzle,XVector targetWorld,
        bool useBarrelDirection,float spread)
    {
        var delta=ConvertUnits.ToSimUnits(targetWorld)-muzzle;
        float range=delta.Length();
        if(!float.IsFinite(range)||range<=.0001f)return false;
        var direction=useBarrelDirection?turret.GetFiringDirection():delta/range;
        if(!float.IsFinite(direction.X)||!float.IsFinite(direction.Y))return false;
        Span<NVector> vertices=stackalloc NVector[8];
        foreach(var submarine in connected)
        {
            if(submarine.PhysicsBody?.FarseerBody is not {} body)return false;
            var localMuzzle=body.GetLocalPoint(muzzle);
            var localDirection=body.GetLocalVector(direction);
            var sector=new IceShotSector(new(localMuzzle.X,localMuzzle.Y),
                new(localDirection.X,localDirection.Y),range,spread);
            foreach(var fixture in body.FixtureList)
            {
                // SubmarineBody creates a rectangle per physical wall. Room
                // volumes and equipment mounts are not exterior plating.
                if(fixture.IsSensor||fixture.CollisionCategories==Category.None||fixture.CollidesWith==Category.None||
                    fixture.UserData is not Structure||fixture.Shape is not PolygonShape polygon)continue;
                int count=polygon.Vertices.Count;
                if(count>vertices.Length)return false;
                for(int i=0;i<count;i++)vertices[i]=new(polygon.Vertices[i].X,polygon.Vertices[i].Y);
                if(sector.Intersects(vertices[..count]))return false;
            }
        }
        return true;
    }

    // Called at the native crew gunner's final trigger input, after aiming.
    // A cached nomination can remain valid while the barrel or ship moves.
    internal static bool IceTriggerClear(Turret turret,XVector? target,Character actor)
    {
        if(!Mod.Active||!PrototypeRuntime.IsAuthority||turret.currentTarget!=null||target==null)return true;
        foreach(var c in PrototypeRuntime.ActiveContexts)
        {
            if(!c.IceAims.TryGetValue(turret,out var aim)||aim.Wall==null||aim.Point!=target.Value||
                Timing.TotalTime-aim.Time>.25)continue;
            if(!IcePermissionCurrent(c) || !IceApproved(c,aim.Wall) || !c.IceTraffic.FireAllowed ||
                !c.Ice.Contains(aim.Wall) || !WorldSurvey.ClearableIce(aim.Wall))return false;
            bool safe=IceShotClearsFleet(turret,c.Connected,aim.Point,true);
            c.IceTraffic.Execution.Triggered(turret,actor,aim.Wall,safe);
            return safe;
        }
        return true;
    }

    internal static bool CanFireIce(Turret turret)
    {
        if(!PrototypeRuntime.IsAuthority||!Mod.Active||!AutopilotScope.Allows(turret.Item.Submarine)||turret.Item.Submarine==null||Level.Loaded==null)return false;
        foreach(var c in PrototypeRuntime.ActiveContexts)
            if(c.Owner is {} owner&&PrototypeRuntime.Selected(owner)&&owner.HasPower&&Timing.TotalTime-c.LastUpdate<=.6&&
                c.Connected.Contains(turret.Item.Submarine)&&
                IcePermissionCurrent(c)&&c.IceTraffic.FireAllowed&&c.IceAims.TryGetValue(turret,out var aim)&&
                Timing.TotalTime-aim.Time<=.25&&aim.Wall is {} wall&&
                IceApproved(c,wall)&&c.Ice.Contains(wall)&&Level.Loaded.ExtraWalls.Contains(wall)&&WorldSurvey.ClearableIce(wall))return true;
        return false;
    }

    internal static void OfferIceTarget(Turret turret,Character character,ref XVector? target)
    {
        if(!Mod.Active || !PrototypeRuntime.IsAuthority || !AutopilotScope.Allows(turret.Item.Submarine) || !character.IsBot || character.IsPlayer ||
            turret.Item.Submarine==null || Level.Loaded==null)return;
        PrototypeRuntime.EnsureContext();
        Context? selectedOwner=null;
        int score=-1;
        foreach(var pair in PrototypeRuntime.ActiveVessels)
        {
            var candidate=pair.Value;
            if(candidate.Owner is not {} helm || helm.Item.Removed || !PrototypeRuntime.Selected(helm) ||
                !candidate.Connected.Contains(turret.Item.Submarine))continue;
            bool live=helm.HasPower && Timing.TotalTime-candidate.LastUpdate<=.6 && IcePermissionCurrent(candidate);
            int current=(live?2:0)+(live && candidate.IceTraffic.FireAllowed?4:0)+
                (pair.Key==turret.Item.Submarine?1:0);
            if(current<score || current==score && helm.Item.ID>=selectedOwner!.Owner!.Item.ID)continue;
            selectedOwner=candidate;score=current;
        }
        if(selectedOwner is {Owner:not null} c)
        {
            float best=float.PositiveInfinity;XVector? chosen=null;
            bool defensive=c.IceTraffic.FireAllowed&&c.IceTraffic.DefenceClearing;
            if(turret.currentTarget!=null&&!defensive)return;
            var originalTarget=target;
            target=null; // Native coordinate-only nomination here is ice, never a monster/item.
            if(!c.Owner.HasPower || Timing.TotalTime-c.LastUpdate>.6 || !c.IceTraffic.FireAllowed)
            {if(defensive)target=originalTarget;return;}
            // Authoritative options can change between planning ticks. Old
            // non-silent clearance tasks never become implicit silent approval.
            if(!IcePermissionCurrent(c))
            {c.IceAims.Clear();if(defensive)target=originalTarget;return;}
            if(c.IceAims.TryGetValue(turret,out var aim) && Timing.TotalTime-aim.Time<.2 &&
                (aim.Wall==null || !IcePassable(c,aim.Wall) && c.Ice.Contains(aim.Wall) && WorldSurvey.ClearableIce(aim.Wall)))
            {
                if(aim.Wall!=null&&
                    IceApproved(c,aim.Wall))
                {
                    c.IceTraffic.Execution.Attempt(aim.Wall)?.Offered(Timing.TotalTimeUnpaused);
                    target=aim.Point;if(defensive)turret.currentTarget=null;
                }
                else if(defensive)target=originalTarget;
                return;
            }
            DestructibleLevelWall? selected=null;
            int bestPriority=-1;
            double bestRetry=double.PositiveInfinity;
            foreach(var wall in c.Ice)
            {
                if(IcePassable(c,wall) || !Level.Loaded.ExtraWalls.Contains(wall) || !WorldSurvey.ClearableIce(wall))continue;
                if(!IceApproved(c,wall))continue;
                int priority=ClearanceRequests<DestructibleLevelWall>.Priority(CurrentClaims(c,wall));
                var attempt=c.IceTraffic.Execution.Attempt(wall);
                double retry=attempt?.RetrySince??double.PositiveInfinity;
                if(priority<bestPriority || priority==bestPriority && retry>bestRetry)continue;
                bool visible=VisibleIce(c,turret,wall,attempt?.Failures??0,out var candidate,out float wallDistance,out var lanes);
                if(attempt!=null)attempt.Lanes|=lanes;
                if(!visible)continue;
                float cost=wall.Health+wallDistance*.01f;
                if(priority==bestPriority && retry==bestRetry && cost>=best)continue;
                chosen=candidate;best=cost;bestPriority=priority;bestRetry=retry;selected=wall;
            }
            if(c.IceAims.Count>=64 && !c.IceAims.ContainsKey(turret))
            {
                var stale=c.IceAims.FirstOrDefault(e=>e.Key.Item.Removed || Timing.TotalTime-e.Value.Time>.25).Key;
                if(stale!=null)c.IceAims.Remove(stale);
            }
            // Docked vessels can share the same turret. An older nomination
            // must not veto (or authorize) the new owner's identical point.
            if(chosen.HasValue && PrototypeRuntime.ActiveVessels.Count>1)
                foreach(var previous in PrototypeRuntime.ActiveContexts)
                    if(previous!=c)
                    {
                        previous.IceAims.Remove(turret);
                        previous.IceTraffic.Execution.Detach(turret);
                    }
            c.IceAims[turret]=new(Timing.TotalTime,selected,chosen??default);
            if(selected!=null)c.IceTraffic.Execution.Attempt(selected)?.Offered(Timing.TotalTimeUnpaused);
            if(chosen.HasValue){target=chosen;if(defensive)turret.currentTarget=null;}
            else if(defensive)target=originalTarget;
            return;
        }
    }

    // A long ice face can cross the sector even when its nearest point lies
    // below the native minimum or behind the hull. Keep a bounded, spatially
    // diverse shortlist; the crew AI still owns the action and ammunition.
    private static bool VisibleIce(Context c,Turret turret,DestructibleLevelWall wall,int retries,
        out XVector point,out float distance,out IceLane lanes)
    {
        point=default;distance=0;lanes=IceLane.OutOfSector;
        var origin=turret.Item.WorldPosition;
        float range=turret.AIRange*turret.Item.OffsetOnSelectedMultiplier;
        float minimum=Math.Max(1,turret.AIMinAimDistance);
        if(!float.IsFinite(range) || !float.IsFinite(minimum) || range<=minimum)return false;
        float rotation=turret.FiringRotation;
        var heading=origin+new XVector(MathF.Cos(rotation),-MathF.Sin(rotation))*range;
        Span<(float Distance,XVector Point)> candidates=stackalloc (float,XVector)[6];
        int count=0;
        foreach(var cell in wall.Cells)
        {
            if(!WorldSurvey.IsRouteIceCell(wall,cell))continue;
            foreach(var edge in cell.Edges)
            {
                if(!edge.IsSolid)continue;
                var first=ConvertUnits.ToDisplayUnits(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point1)));
                var second=ConvertUnits.ToDisplayUnits(wall.Body.GetWorldPoint(ConvertUnits.ToSimUnits(edge.Point2)));
                var closest=MathUtils.GetClosestPointOnLineSegment(first,second,origin);
                if(XVector.DistanceSquared(closest,origin)>range*range)continue;
                Consider(closest,candidates);
                if(MathUtils.GetLineSegmentIntersection(first,second,origin,heading,out var hit))Consider(hit,candidates);
                int steps=Math.Clamp((int)(XVector.Distance(first,second)/250),2,12);
                for(int i=0;i<steps;i++)Consider(XVector.Lerp(first,second,(i+.5f)/steps),candidates);
            }
        }
        var start=ConvertUnits.ToSimUnits(turret.GetFiringPosition());
        if(count>0)lanes=IceLane.None;
        // On timeout try a different face from the same spatial shortlist.
        // Never skip the sightline and connected-hull checks, even on retry.
        int valid=0;
        for(int i=0;i<count;i++)
        {
            var candidate=candidates[i];
            if(turret.CheckLineOfSight(start,ConvertUnits.ToSimUnits(candidate.Point))!=wall.Body)
            {lanes|=IceLane.Obstructed;continue;}
            if(!IceShotClearsFleet(turret,c.Connected,candidate.Point,false))
            {lanes|=IceLane.Fleet;continue;}
            candidates[valid++]=candidate;
            if(valid>retries)break;
        }
        if(valid==0)return false;
        (distance,point)=candidates[retries%valid];
        lanes|=IceLane.Visible;
        return true;

        void Consider(XVector sample,Span<(float Distance,XVector Point)> list)
        {
            float d=XVector.Distance(sample,origin);
            if(!float.IsFinite(d) || d<minimum || d+1>range || !turret.IsWithinAimingRadius(sample))return;
            sample+=(sample-origin)/d;
            int index=0;
            while(index<count && list[index].Distance<=d)index++;
            if(index==list.Length)return;
            for(int i=0;i<index;i++)
                if(XVector.DistanceSquared(sample,list[i].Point)<2500)return;
            if(count<list.Length)count++;
            for(int i=count-1;i>index;i--)list[i]=list[i-1];
            list[index]=(d,sample);
        }
    }
}
