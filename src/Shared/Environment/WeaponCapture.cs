using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Vector2=System.Numerics.Vector2;
namespace EnhancedAutopilot.Prototype;
internal static class WeaponCapture
{
    public static void Capture(Submarine vessel,Submarine[] connected,List<WeaponSector> result)
    {
        result.Clear();
        foreach(var item in Item.ItemList)
        {
            if(item.Removed || item.Condition<=0 || item.Submarine==null || !AutopilotScope.Allows(item.Submarine) || !connected.Contains(item.Submarine))continue;
            var turret=item.GetComponent<Turret>();
            // Empty hardpoints also contain Turret, but launch zero projectiles.
            if(turret==null || !turret.IsActive || turret.ProjectileCount<=0 || turret.AIRange<=0)continue;
            // Active use is refreshed by native aiming/trigger signals and expires
            // after one second. The older `user` field is retained for ten seconds
            // for skill attribution and is not evidence of an operator still there.
            bool operated=turret.IsBeingActivelyUsed && turret.User is {Removed:false,IsDead:false,IsUnconscious:false};
            if(!turret.AutoOperate && !operated)continue;
            bool loaded=turret.LaunchWithoutProjectile || turret.GetLoadedProjectiles().Any();
            if(!loaded || !turret.HasPowerToShoot())continue;
            var limits=turret.RotationLimits;
            var offset=ConvertUnits.ToSimUnits(item.WorldPosition-vessel.WorldPosition);
            var muzzle=ConvertUnits.ToSimUnits(turret.GetBarrelFiringPosition(false)-vessel.WorldPosition);
            result.Add(new(item.ID,new(offset.X,offset.Y),new(muzzle.X,muzzle.Y),
                Microsoft.Xna.Framework.MathHelper.ToRadians(limits.X),Microsoft.Xna.Framework.MathHelper.ToRadians(limits.Y),
                ConvertUnits.ToSimUnits(turret.AIRange),1));
            if(result.Count>=16)break;
        }
    }
}
