using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using NVector=System.Numerics.Vector2;
using XVector=Microsoft.Xna.Framework.Vector2;

namespace EnhancedAutopilot.Prototype;

/// <summary>Game-thread-only inventory and immutable preference capture. Never operates native entities.</summary>
internal static class EnvironmentCapture
{
    private sealed record Inventory(Level Level,LevelObject[] Objects,Item[] Crystals,LevelTrigger[] Currents,int ItemCount,double BuiltAt);
    private readonly record struct ForceProbe(NVector Force,bool MassDependent)
    {
        internal float Cost(PhysicsModel model)=>EnvironmentRoute.ForceCost(model,
            MassDependent?Force/Math.Max(1,model.Mass):Force);
    }
    private sealed record LocalCache(NVector[] Hull,PhysicsModel Model,NVector Position,bool IgnoreWeb,
        float Range,NVector? Goal,double Time,EnvironmentRoute Route,ForceProbe[] Forces);
    private static Inventory? inventory;
    private static readonly List<LocalCache> local=new();
    internal static int InventoryObjectCount=>inventory?.Objects.Length??0;
    internal static int InventoryCrystalCount=>inventory?.Crystals.Length??0;

    internal static EnvironmentRoute Capture(NVector[] hull,PhysicsSnapshot snapshot,bool ignoreWeb,
        float range=float.PositiveInfinity,NVector? finalGoal=null)
    {
        var level=Level.Loaded;
        if(level==null || hull.Length<3 || snapshot.Model==null || !snapshot.State.IsFinite ||
            float.IsNaN(range) || range<=0)return EnvironmentRoute.Empty;
        double now=Timing.TotalTime;
        bool rebuild=inventory==null || inventory.Level!=level ||
            now-inventory.BuiltAt>=10 || (inventory.ItemCount!=Item.ItemList.Count && now-inventory.BuiltAt>=1);
        if(rebuild)
        {
            // Only relevant object references survive this scan. The immutable record
            // is replaced, never modified while a route snapshot is being consumed.
            var objects=new List<LevelObject>();var crystals=new List<Item>();
            foreach(var obj in level.LevelObjectManager?.GetAllObjects()??Enumerable.Empty<LevelObject>())
            {
                string identifier=obj.Prefab.Identifier.Value;
                if(IsVent(identifier) || obj.Triggers?.Any(Relevant)==true)objects.Add(obj);
            }
            foreach(var item in Item.ItemList)
                if(!item.Removed && item.Prefab.Identifier.Value=="piezocrystal")crystals.Add(item);
            var currents=new List<LevelTrigger>();
            foreach(var obj in objects)
                if(obj.Triggers!=null && !IsVent(obj.Prefab.Identifier.Value))
                    foreach(var trigger in obj.Triggers)
                        if(trigger.ForceMode==LevelTrigger.TriggerForceMode.Acceleration && trigger.ForceFalloff &&
                            trigger.triggeredBy.HasFlag(LevelTrigger.TriggererType.Submarine) &&
                            trigger.conditionals==null && trigger.PhysicsBody?.BodyShape==PhysicsBody.Shape.Circle)
                            currents.Add(trigger);
            inventory=new(level,objects.ToArray(),crystals.ToArray(),currents.ToArray(),Item.ItemList.Count,now);local.Clear();
        }
        if(!float.IsPositiveInfinity(range))
        {
            foreach(var cached in local)
                if(now-cached.Time<1 && cached.IgnoreWeb==ignoreWeb && cached.Range==range && cached.Goal==finalGoal &&
                    NVector.DistanceSquared(cached.Position,snapshot.State.Position)<=25 &&
                    hull.AsSpan().SequenceEqual(cached.Hull) && CapabilityCompatible(cached,snapshot.Model))return cached.Route;
        }
        var zones=new List<EnvironmentHazard>();
        var forces=new HashSet<ForceProbe>();
        NVector origin=snapshot.State.Position;
        float hullRadius=hull.Select(p=>p.Length()).DefaultIfEmpty(0).Max();
        bool Nearby(EnvironmentHazard z)
        {
            float extent=z.Radius+z.HalfSize.Length()+z.Margin+hullRadius;
            return float.IsPositiveInfinity(range) || NVector.DistanceSquared(z.Center,origin)<=(range+extent)*(range+extent);
        }
        foreach(var obj in inventory!.Objects)
        {
            if(obj.Prefab.HideWhenBroken && obj.Health<=0)continue;
            if(IsVent(obj.Prefab.Identifier.Value))
            {
                // The mouth is at localY700 in both native vent prefabs. Keep an
                // eight-metre local buffer; the broad upper plume is not a wall.
                var mouth=Sim(obj.LocalToWorld(new XVector(0,700)));
                var zone=new EnvironmentHazard(EnvironmentKind.Vent,EnvironmentShape.Circle,mouth,NVector.Zero,
                    2.5f*Math.Max(.1f,obj.Scale),0,8,2);
                if(Nearby(zone))zones.Add(zone);
                continue;
            }
            if(obj.Triggers==null)continue;
            foreach(var trigger in obj.Triggers)
            {
                if(trigger.PhysicsBody is not {} body || body.Removed ||
                    !trigger.triggeredBy.HasFlag(LevelTrigger.TriggererType.Submarine))continue;
                bool slows=trigger.ForceMode==LevelTrigger.TriggerForceMode.LimitVelocity && trigger.Force.LengthSquared()>.01f;
                // LevelTrigger only evaluates PropertyConditional on ISerializableEntity.
                // A submarine is not one. Do not lose its actual drag zone on modded maps.
                if(!slows && trigger.conditionals!=null)continue;
                EnvironmentKind kind;float cost,margin;ForceProbe? probe=null;
                if(slows)
                {
                    kind=EnvironmentKind.Web;margin=3;
                    cost=EnvironmentRoute.WebCost(snapshot.Model,trigger.Force.Length(),trigger.ForceVelocityLimit);
                }
                else if(trigger.InfectIdentifier.Value=="ballastflora")
                {kind=EnvironmentKind.Flora;cost=.2f;margin=3;}
                else
                {
                    // Restrict force inference to actual native force triggers affecting
                    // boats. Decorative emitters and character-only cave currents vanish.
                    if(trigger.Force.LengthSquared()<=.01f || trigger.ForceMode==LevelTrigger.TriggerForceMode.LimitVelocity)continue;
                    if(trigger.ForceMode is not (LevelTrigger.TriggerForceMode.Acceleration or LevelTrigger.TriggerForceMode.Force))continue;
                    probe=new ForceProbe(Num(trigger.Force),trigger.ForceMode==LevelTrigger.TriggerForceMode.Force);
                    // Use the maximum normal envelope for route cost: a current's
                    // temporarily off or negative phase is not a safe long-term guarantee.
                    cost=probe.Value.Cost(snapshot.Model);
                    kind=EnvironmentKind.Force;margin=0;
                }
                var zone=BodyZone(body,kind,margin,cost);
                if(zone is {} found && Nearby(found))
                {
                    // Include cost-zero forces in validation: an engine/pump failure
                    // must re-evaluate a previously controllable current immediately.
                    if(probe is {} force)forces.Add(force);
                    if(cost>0)zones.Add(found);
                }
            }
        }
        foreach(var item in inventory.Crystals)
        {
            if(item.Removed || item.Condition<=0 || item.Submarine!=null || item.ParentInventory!=null ||
                item.body is not {} body || body.Removed)continue;
            // LevelResource.Attached is false for the native crystal (no Holdable).
            // Neither the discharge radius nor the visual explosion is navigation geometry.
            var zone=BodyZone(body,EnvironmentKind.Crystal,5,2);
            if(zone is {} found && Nearby(found))zones.Add(found);
        }
        var result=new EnvironmentRoute(hull,zones.ToArray(),ignoreWeb,finalGoal);
        if(!float.IsPositiveInfinity(range))
        {
            local.RemoveAll(c=>now-c.Time>=1);
            if(local.Count>=8)local.RemoveAt(0);
            local.Add(new(hull.ToArray(),snapshot.Model,origin,ignoreWeb,range,finalGoal,now,result,forces.ToArray()));
        }
        return result;
    }

    // Sample on the simulation thread. A cached route cost is intentionally
    // conservative, but can outlive a fluctuation or a completely idle phase.
    internal static void ReadCurrents(PhysicsSnapshot snapshot,Submarine vessel,Submarine[] connected,List<RouteFlow> result,
        NVector? forecastAt=null)
    {
        result.Clear();
        if(inventory==null || inventory.Level!=Level.Loaded || !snapshot.Model.CanPredict)return;
        var position=forecastAt ?? snapshot.State.Position;
        foreach(var trigger in inventory.Currents)
        {
            if(trigger.PhysicsBody is not {Removed:false} body || !(body.Radius>0) ||
                trigger.triggerOnce && trigger.triggeredOnce)continue;
            // LevelTrigger disables the body while a fluctuating current
            // is at zero. It can resume long after the route was planned.
            if(!RouteFlow.Include(body.Enabled,forecastAt.HasValue,trigger.ForceFluctuationStrength,
                trigger.ParentTrigger==null))continue;
            var center=Num(body.SimPosition);
            float range=body.Radius+130;
            if(connected.Length<=1 && NVector.DistanceSquared(position,center)>range*range)continue;
            var force=Num(trigger.Force);
            // The public flow vector is scaled and capped in display units
            // before the live fluctuation is applied. Recover only its phase.
            float peak=Math.Min(force.Length()*1000,ConvertUnits.ToDisplayUnits(trigger.ForceVelocityLimit));
            if(!(peak>0))continue;
            var acceleration=force;
            if(!forecastAt.HasValue)
            {
                var flow=Num(trigger.GetWaterFlowVelocity());
                if(!GeometrySweep.Finite(flow) || NVector.Dot(flow,force)<=0)continue;
                acceleration*=flow.Length()/peak;
            }
            if(!GeometrySweep.Finite(acceleration))continue;
            if(connected.Length<=1)result.Add(new(center,body.Radius,acceleration));
            else foreach(var sub in connected)
            {
                if(sub.Removed || sub.PhysicsBody==null)continue;
                var translated=center-Sim(sub.WorldPosition-vessel.WorldPosition);
                if(NVector.DistanceSquared(position,translated)<=range*range)
                    result.Add(new(translated,body.Radius,acceleration*(sub.PhysicsBody.Mass/snapshot.Model.Mass)));
            }
        }
    }

    private static bool CapabilityCompatible(LocalCache cached,PhysicsModel model)
    {
        static int Working(PhysicsModel m)=>
            (float.IsFinite(m.Mass) && m.Mass>0 && float.IsFinite(m.HorizontalForce) && m.HorizontalForce>0?1:0) |
            (float.IsFinite(m.PumpFlowPerSecond) && m.PumpFlowPerSecond>0 && float.IsFinite(m.BallastVolume) && m.BallastVolume>0 &&
             float.IsFinite(m.TotalHullVolume) && m.TotalHullVolume>0 && float.IsFinite(m.FixedWaterVolume)?2:0);
        if((Working(cached.Model)&~Working(model))!=0)return false;
        if((Working(cached.Model)&1)!=0 && (Working(model)&1)!=0 &&
            model.HorizontalForce/model.Mass<cached.Model.HorizontalForce/cached.Model.Mass*.8f)return false;
        // Water flow, voltage noise and improving authority may wait for the normal
        // one-second refresh. A material increase in any nearby force's inability
        // to be countered bypasses the cache. No native trigger query occurs here.
        foreach(var force in cached.Forces)
            if(force.Cost(model)-force.Cost(cached.Model)>=.08f)return false;
        return true;
    }

    private static bool IsVent(string id)=>id is "lavavent" or "lavavent2";
    private static bool Relevant(LevelTrigger trigger)=>!trigger.InfectIdentifier.IsEmpty ||
        trigger.triggeredBy.HasFlag(LevelTrigger.TriggererType.Submarine) && trigger.Force.LengthSquared()>.01f;
    private static NVector Num(XVector p)=>new(p.X,p.Y);
    private static NVector Sim(XVector p)=>Num(ConvertUnits.ToSimUnits(p));
    private static EnvironmentHazard? BodyZone(PhysicsBody body,EnvironmentKind kind,float margin,float cost)
    {
        NVector center=Num(body.SimPosition);float rotation=body.Rotation;
        return body.BodyShape switch
        {
            PhysicsBody.Shape.Circle=>new(kind,EnvironmentShape.Circle,center,NVector.Zero,body.Radius,rotation,margin,cost),
            PhysicsBody.Shape.Capsule=>new(kind,EnvironmentShape.Capsule,center,new(0,body.Height/2),body.Radius,rotation,margin,cost),
            PhysicsBody.Shape.HorizontalCapsule=>new(kind,EnvironmentShape.Capsule,center,new(0,body.Width/2),body.Radius,rotation+MathF.PI/2,margin,cost),
            PhysicsBody.Shape.Rectangle=>new(kind,EnvironmentShape.Box,center,new(body.Width/2,body.Height/2),0,rotation,margin,cost),
            _=>null
        };
    }
}
