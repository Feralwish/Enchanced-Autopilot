using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using EnhancedAutopilot.Prototype;

namespace EnhancedAutopilot;

public static class SteeringPatches
{
    private const string HorizontalPin = "velocity_x_out", VerticalPin = "velocity_y_out";
    private static bool warnedAboutClamp;

    public static void Install(Harmony harmony)
    {
        var update = AccessTools.Method(typeof(Steering), "Update", new[] { typeof(float), typeof(Camera) })
            ?? throw new MissingMethodException("Steering.Update");
        // Bind the two commands before normal-priority signal optimizers can
        // fold the entire steering output block into a single cached call.
        warnedAboutClamp = false;
        harmony.Patch(update, transpiler: new HarmonyMethod(typeof(SteeringPatches), nameof(SpeedTranspiler))
            { priority = Priority.High });
        harmony.Patch(update, postfix: new HarmonyMethod(typeof(SteeringPatches), nameof(AfterOptionsUpdate)));
        var auto = AccessTools.Method(typeof(Steering), "UpdateAutoPilot", new[] { typeof(float) })
            ?? throw new MissingMethodException("Steering.UpdateAutoPilot");
        harmony.Patch(auto, prefix: new HarmonyMethod(typeof(SteeringPatches), nameof(BeforeAutoPilot)));
        harmony.Patch(AccessTools.Method(typeof(Steering), "UpdatePath", Type.EmptyTypes)
            ?? throw new MissingMethodException("Steering.UpdatePath"),
            prefix: new HarmonyMethod(typeof(SteeringPatches), nameof(BeforePath)));
        harmony.Patch(AccessTools.Method(typeof(SubmarineBody),"OnCollision"),postfix:new HarmonyMethod(typeof(SteeringPatches),nameof(AfterCollision)));
        harmony.Patch(AccessTools.Method(typeof(SubmarineBody),"Update",new[]{typeof(float)}),postfix:new HarmonyMethod(typeof(SteeringPatches),nameof(AfterBodyUpdate)));
        QuietOutput.Install(harmony);
        IceGunnerPatch.Install(harmony);
        SilentGunnerPatch.Install(harmony);
        FlightProfiles.Install(harmony);
#if CLIENT
        harmony.Patch(AccessTools.Method(typeof(GUI),nameof(GUI.TogglePauseMenu),Type.EmptyTypes),
            postfix:new HarmonyMethod(typeof(ModSettingsMenu),nameof(ModSettingsMenu.AfterTogglePauseMenu)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ItemComponent),nameof(ItemComponent.Select),new[]{typeof(Character)}),
            postfix:new HarmonyMethod(typeof(PrototypeGui),nameof(PrototypeGui.AfterSelect)));
        harmony.Patch(AccessTools.Method(typeof(HUD),nameof(HUD.CloseHUD),new[]{typeof(Microsoft.Xna.Framework.Rectangle)}),
            prefix:new HarmonyMethod(typeof(PrototypeGui),nameof(PrototypeGui.BeforeCloseHUD)));
        harmony.Patch(update,postfix:new HarmonyMethod(typeof(PrototypeGui),nameof(PrototypeGui.AfterUpdate)));
        harmony.Patch(AccessTools.Method(typeof(Steering), "CreateGUI", Type.EmptyTypes)
            ?? throw new MissingMethodException("Steering.CreateGUI"),
            postfix: new HarmonyMethod(typeof(PrototypeGui), nameof(PrototypeGui.AfterCreate)));
        harmony.Patch(AccessTools.Method(typeof(Steering),"UpdateHUDComponentSpecific")
            ?? throw new MissingMethodException("Steering.UpdateHUDComponentSpecific"),
            postfix:new HarmonyMethod(typeof(PrototypeGui),nameof(PrototypeGui.AfterUpdateHUD)));
#endif
    }
    private static void AfterOptionsUpdate(Steering __instance)
    {
        HelmCycle.Poll(__instance);
    }

    private static void AfterCollision(SubmarineBody __instance,FarseerPhysics.Dynamics.Fixture f1,FarseerPhysics.Dynamics.Fixture f2,FarseerPhysics.Dynamics.Contacts.Contact contact,bool __result)
    {
        if(!Mod.Active || !AutopilotScope.Allows(__instance.Submarine))return;
        try{EmergencyController.GroundCollision(__instance.Submarine,f1,f2,contact,__result);}
        catch(Exception error){PrototypeDiagnostics.Error("ground-contact",error);}
    }
    private static void AfterBodyUpdate(SubmarineBody __instance,float deltaTime)
    {
        if(!Mod.Active || !AutopilotScope.Allows(__instance.Submarine))return;
        try{EmergencyController.GroundUpdate(__instance.Submarine,deltaTime);}
        catch(Exception error){PrototypeDiagnostics.Error("ground-confirm",error);}
    }
    private static bool BeforePath(Steering __instance)
    {
        if (!Mod.Active || !PrototypeRuntime.Selected(__instance)) return true;
        try { PrototypeRuntime.NativePathRequested(__instance); }
        catch (Exception error) { PrototypeRuntime.FailSafe(__instance, error); }
        return false;
    }
    private static bool BeforeAutoPilot(Steering __instance, float deltaTime) => !HelmCycle.TryDrive(__instance, deltaTime);

    private static void SendHorizontalDrive(Item item, Signal signal, Steering terminal)
        => SendDriveSignal(item, signal, HorizontalPin, terminal);

    private static void SendVerticalDrive(Item item, Signal signal, Steering terminal)
        => SendDriveSignal(item, signal, VerticalPin, terminal);

    private static void SendDriveSignal(Item item, Signal signal, string pin, Steering terminal)
    {
        if (!terminal.AutoPilot || !PrototypeRuntime.Standby(terminal)) item.SendSignal(signal, pin);
    }

    // Replace only the post-autopilot skill clamp. Native setter still bounds each
    // actuator axis to 100; diagonal commands must match the physics forecast.
    private static Microsoft.Xna.Framework.Vector2 ClampCommand(Microsoft.Xna.Framework.Vector2 command, float limit, Steering terminal)
    {
        if (Mod.Active && (PrototypeRuntime.Selected(terminal) || PrototypeRuntime.RunningControlTrial(terminal))) return command;
        float length = command.Length();
        return length > limit ? command * (limit / length) : command;
    }
    private static IEnumerable<CodeInstruction> SpeedTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var send = AccessTools.Method(typeof(Item), nameof(Item.SendSignal), new[] { typeof(Signal), typeof(string) })
            ?? throw new MissingMethodException("Item.SendSignal(Signal, string)");
        var horizontal = FindDriveOutput(code, send, HorizontalPin);
        var vertical = FindDriveOutput(code, send, VerticalPin);

        // Consume the pin AND call together. No stale pin token is left for a
        // later optimizer to mistake for an unguarded vanilla signal block.
        BindDriveOutput(code, horizontal, nameof(SendHorizontalDrive));
        BindDriveOutput(code, vertical, nameof(SendVerticalDrive));
        BindSpeedLimit(code);
        return code;
    }

    private static (int Pin, int Call) FindDriveOutput(List<CodeInstruction> code, MethodInfo send, string pin)
    {
        int at = -1;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].opcode != OpCodes.Ldstr || !Equals(code[i].operand, pin)) continue;
            if (at >= 0) throw Unsupported("ambiguous output");
            at = i;
        }
        if (at < 0) throw Unsupported("missing output");
        int call = at + 1;
        while (call < code.Count && code[call].opcode == OpCodes.Nop) call++;
        if (call >= code.Count || !code[call].Calls(send)) throw Unsupported("unknown signal sender");
        // No other branch may reach the call with a string in place of Steering.
        for (int i = at + 1; i <= call; i++)
            if (code[i].labels.Count != 0 || code[i].blocks.Count != 0) throw Unsupported("shared signal path");
        return (at, call);

        InvalidOperationException Unsupported(string reason) => new(
            $"Steering.Update ({typeof(Steering).Assembly.GetName().Version}): cannot guard {pin} ({reason}). " +
            "Check for conflicting steering patches. Native steering retained.");
    }

    private static void BindDriveOutput(List<CodeInstruction> code, (int Pin, int Call) site, string handler)
    {
        code[site.Pin] = new CodeInstruction(code[site.Pin]) { opcode = OpCodes.Ldarg_0, operand = null };
        code[site.Call] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SteeringPatches), handler));
    }

    private static void BindSpeedLimit(List<CodeInstruction> code)
    {
        // The skill limit is optional. Only replace a known clamp feeding the
        // steering setter after UpdateAutoPilot, never an unrelated vector clamp.
        var auto = AccessTools.Method(typeof(Steering), "UpdateAutoPilot", new[] { typeof(float) });
        var clamp = AccessTools.Method(typeof(MathUtils), "ClampLength", new[] { typeof(Microsoft.Xna.Framework.Vector2), typeof(float) });
        var setter = AccessTools.PropertySetter(typeof(Steering), nameof(Steering.TargetVelocity));
        // Later writes belong to other steering modes, even if they also clamp.
        int start = code.FindIndex(c => c.Calls(auto));
        int write = start >= 0 && start == code.FindLastIndex(c => c.Calls(auto)) && setter != null
            ? code.FindIndex(start + 1, c => c.Calls(setter)) : -1;
        int at = write - 1;
        while (at > start && code[at].opcode == OpCodes.Nop) at--;
        if (at <= start || clamp == null || !code[at].Calls(clamp) || code[at].blocks.Count != 0)
        {
            if (!warnedAboutClamp)
            {
                warnedAboutClamp = true;
                Mod.Log("Unrecognized Steering.Update speed limit. Leaving the existing limit unchanged.");
            }
            return;
        }
        var load = new CodeInstruction(OpCodes.Ldarg_0);
        load.labels.AddRange(code[at].labels);
        code[at] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SteeringPatches), nameof(ClampCommand)));
        code.Insert(at, load);
    }
}
