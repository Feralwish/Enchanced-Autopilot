using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot.Prototype;

// Restrict only the native crew operator's target selection. Repairing, charging,
// reloading, player controls and other submarines keep their native code paths.
internal static class SilentGunnerPatch
{
    private readonly record struct IdleAim(double Time, Vector2 World);
    private static readonly Dictionary<Turret, IdleAim> IdleAims = new();
    private static object? cachedLevel;

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Turret), nameof(Turret.CrewAIOperate),
            new[] { typeof(float), typeof(Character), typeof(AIObjectiveOperateItem) })
            ?? throw new MissingMethodException("Turret.CrewAIOperate"),
            transpiler: new HarmonyMethod(typeof(SilentGunnerPatch), nameof(Transpile)) { priority = Priority.Last });
    }

    internal static void Reset() { IdleAims.Clear(); cachedLevel = null; }

    private static bool Restricted(Turret turret, Character character)
    {
#if CLIENT
        if (GameMain.Client != null) return false;
#endif
        return Mod.Active && AutopilotScope.Allows(turret.Item.Submarine) && character.IsBot && !character.IsPlayer &&
            turret.Item.Submarine is { } vessel && FlightProfiles.IsSilent(vessel);
    }

    private static bool ValidTarget(ISpatialEntity target, Turret turret, Character character)
        => Turret.IsValidTarget(target) && (!Restricted(turret, character) ||
            target is Character enemy && FlightProfiles.CanFire(turret.Item.Submarine, enemy.ID));

    // Runs after vanilla and IceGunnerPatch nomination, before native aim/fire code.
    // A null target returns through vanilla's own idle branch, never skipping reloads.
    private static void Filter(Turret turret, Character character, ref Vector2? target)
    {
        if (!Restricted(turret, character)) return;
        if (turret.currentTarget is Character enemy &&
            FlightProfiles.CanFire(turret.Item.Submarine, enemy.ID)) return;
        if(turret.currentTarget==null&&target.HasValue&&PrototypeRuntime.CanFireIce(turret))return;
        turret.currentTarget = null;
        target = null; // Includes native ice and our floating-ice nomination.
        AimAway(turret, character);
    }

    private static void AimAway(Turret turret, Character character)
    {
        if (!ReferenceEquals(cachedLevel, Level.Loaded))
        {
            IdleAims.Clear();
            cachedLevel = Level.Loaded;
        }
        Vector2 aim;
        if (IdleAims.TryGetValue(turret, out var cached) && Timing.TotalTime - cached.Time < .5)
            aim = cached.World;
        else
        {
            var origin = turret.Item.WorldPosition;
            float range = Math.Max(1000, turret.AIRange * turret.Item.OffsetOnSelectedMultiplier);
            // Use native hostile-target and friendship predicates; do not point away
            // from our crew or dead bodies. Bound stored directions to 16 nearby actors.
            var directions = Character.CharacterList.Where(enemy => enemy != character &&
                    Turret.IsValidTarget(enemy) && !enemy.IsDead && !enemy.Removed &&
                    enemy.CurrentHull == null && !HumanAIController.IsFriendly(character, enemy,
                        onlySameTeam: false, ignoreHuskDisguising: true) &&
                    Vector2.DistanceSquared(origin, enemy.WorldPosition) <= range * range)
                .OrderBy(enemy => Vector2.DistanceSquared(origin, enemy.WorldPosition)).Take(16)
                .Select(enemy => enemy.WorldPosition - origin).Where(delta => delta.LengthSquared() > 1)
                .Select(Vector2.Normalize).ToArray();
            if (directions.Length == 0) return;
            float best = float.PositiveInfinity;
            float heading = turret.BarrelRotation;
            aim = origin + new Vector2(MathF.Cos(heading), -MathF.Sin(heading)) * range;
            // Include current heading first to keep equally safe headings stable.
            for (int sample = -1; sample < 64; sample++)
            {
                float angle = sample < 0 ? heading : sample * MathHelper.TwoPi / 64;
                var direction = new Vector2(MathF.Cos(angle), -MathF.Sin(angle));
                var candidate = origin + direction * range;
                if (!turret.IsWithinAimingRadius(candidate)) continue;
                float turn = Math.Abs(MathHelper.WrapAngle(angle - heading));
                float score = directions.Max(enemy => Vector2.Dot(direction, enemy)) + turn * .015f;
                if (score >= best) continue;
                best = score;
                aim = candidate;
            }
            IdleAims[turret] = new(Timing.TotalTime, aim);
        }
        // Character.Update calls selected-periscope SecondaryUse even without Shoot
        // (native periscope RequireAimToSecondaryUse=false). Controller.SecondaryUse
        // derives targetRotation from CursorWorldPosition; GetFocusTarget emits the
        // previous rotation through position_out, so the new angle follows next tick.
        // Never Use/trigger an item here,
        // and never change LightComponent.IsOn/Enabled or emit a light signal.
        character.CursorPosition = aim - (character.Submarine?.Position ?? Vector2.Zero);
    }

    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var nativeValid = AccessTools.Method(typeof(Turret), "IsValidTarget", new[] { typeof(ISpatialEntity) });
        var wrapper = AccessTools.Method(typeof(SilentGunnerPatch), nameof(ValidTarget));
        int wrapped = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (!code[i].Calls(nativeValid)) continue;
            // The original target is already on the stack. All labels remain on
            // the first appended argument, so branch destinations preserve the stack.
            var load = new CodeInstruction(OpCodes.Ldarg_0);
            load.labels.AddRange(code[i].labels); code[i].labels.Clear();
            if (code[i].blocks.Count > 0) throw new InvalidOperationException("Unexpected gunner target boundary.");
            code.InsertRange(i, new[] { load, new CodeInstruction(OpCodes.Ldarg_2) });
            i += 2;
            code[i] = new CodeInstruction(OpCodes.Call, wrapper);
            wrapped++;
        }
        if (wrapped != 3) throw new InvalidOperationException("Unsupported native gunner target validation IL.");

        var hasValue = AccessTools.PropertyGetter(typeof(Vector2?), nameof(Nullable<Vector2>.HasValue));
        var matches = Enumerable.Range(2, Math.Max(0, code.Count - 6)).Where(i =>
            code[i].Calls(hasValue) && code[i - 1].opcode == OpCodes.Ldflda &&
            code[i - 1].operand is FieldInfo { Name: "targetPos" } field && field.FieldType == typeof(Vector2?) &&
            code[i - 2].opcode == OpCodes.Ldloc_0 &&
            (code[i + 1].opcode == OpCodes.Brtrue || code[i + 1].opcode == OpCodes.Brtrue_S) &&
            code[i + 2].opcode == OpCodes.Ldc_I4_0 && code[i + 3].opcode == OpCodes.Ret).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("Unsupported native gunner final target IL.");
        int at = matches[0] - 2;
        if (code[at].blocks.Count > 0 || code[at + 1].blocks.Count > 0 || code[at + 1].labels.Count > 0)
            throw new InvalidOperationException("Unexpected native gunner final target boundary.");
        var first = new CodeInstruction(OpCodes.Ldarg_0);
        first.labels.AddRange(code[at].labels); code[at].labels.Clear();
        code.InsertRange(at, new[] { first, new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(code[at].opcode, code[at].operand), new CodeInstruction(code[at + 1].opcode, code[at + 1].operand),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SilentGunnerPatch), nameof(Filter))) });
        return code;
    }
}
