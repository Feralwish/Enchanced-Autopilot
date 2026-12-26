using Barotrauma;
using FarseerPhysics;
using Vector2=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;

internal sealed record AcousticScene(AcousticSource[] Sources,AcousticListener[] Listeners);
internal static class SilentRouteCapture
{
    internal static AcousticScene Capture(Submarine vessel,Submarine[] connected)
    {
        Vector2 Sim(Microsoft.Xna.Framework.Vector2 p){var v=ConvertUnits.ToSimUnits(p);return new(v.X,v.Y);}
        var owned=connected.Where(sub=>!sub.Removed&&!sub.Info.IsOutpost).Append(vessel).ToHashSet();
        var all=new List<AcousticSource>();
        foreach(var target in AITarget.List)
        {
            var entity=target.Entity;
            if(entity==null||entity.Removed||target.Type==AITarget.TargetType.HumanOnly||
                entity.Submarine==null||!owned.Contains(entity.Submarine)||target.ShouldBeIgnored())continue;
            float range=target.SoundRange;
            if(!float.IsFinite(range)||range<=0)continue;
            var offset=Sim(target.WorldPosition-vessel.WorldPosition);
            if(!GeometrySweep.Finite(offset))continue;
            all.Add(new(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(target),offset,ConvertUnits.ToSimUnits(range)));
        }
        var sources=all.OrderByDescending(source=>source.SoundRange).Take(64).ToArray();
        if(all.Count>64)
        {
            // A conservative union bound for overflow, not a sum of sound levels.
            // Preserve 63 actual source positions and cover every omitted sound disc.
            var overflow=all.OrderByDescending(source=>source.SoundRange).Skip(63).ToArray();
            sources[63]=new(-1,Vector2.Zero,overflow.Max(source=>source.SoundRange),overflow.Max(source=>source.Offset.Length()));
        }
        float maximumOffset=sources.Length==0?0:sources.Max(source=>source.Offset.Length()+source.Spread);
        float maximumRange=sources.Length==0?0:sources.Max(source=>source.SoundRange);
        var listeners=new List<AcousticListener>();
        foreach(var creature in Character.CharacterList)
        {
            if(creature.Removed||creature.IsDead||!creature.Enabled||creature.Submarine!=null||
                Character.IsOnFriendlyTeam(vessel.TeamID,creature.TeamID)||creature.AIController is not EnemyAIController ai)continue;
            bool attacking=CreatureIntentCapture.AttackingUs(creature,vessel,owned.ToArray());
            if(!attacking && !CreatureIntentCapture.PotentialThreat(ai))continue;
            // Native EnemyAIController.CanPerceive: distance <= SoundRange*Hearing,
            // additionally capped by AIParams.MaxPerceptionDistance. Hearing includes
            // native hiding/play-dead modifiers through GetPerceptionRange.
            float hearing=ai.Hearing;
            if(!float.IsFinite(hearing)||hearing<=0)continue;
            float cap=ai.AIParams.MaxPerceptionDistance<0?-1:ConvertUnits.ToSimUnits(ai.AIParams.MaxPerceptionDistance);
            var position=Sim(creature.WorldPosition);var body=creature.AnimController?.Collider;
            var velocity=body==null?Vector2.Zero:new Vector2(body.LinearVelocity.X,body.LinearVelocity.Y);
            if(!GeometrySweep.Finite(position)||!GeometrySweep.Finite(velocity))continue;
            float hearingReach=maximumRange*hearing;
            if(cap>=0)hearingReach=Math.Min(hearingReach,cap);
            float reach=maximumOffset+hearingReach;
            float horizon=reach+Math.Max(100,vessel.Velocity.Length()*10)+velocity.Length()*10;
            if(Vector2.DistanceSquared(position,Sim(vessel.WorldPosition))>horizon*horizon)continue;
            listeners.Add(new(creature.ID,position,velocity,hearing,cap,attacking));
        }
        Vector2 boat=Sim(vessel.WorldPosition);
        return new(sources,listeners.OrderBy(listener=>Vector2.Distance(listener.Position,boat)-maximumOffset-
            (listener.MaximumDistance>=0?Math.Min(maximumRange*listener.Hearing,listener.MaximumDistance):maximumRange*listener.Hearing)).Take(16).ToArray());
    }
}
