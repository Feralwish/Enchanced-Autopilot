using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace EnhancedAutopilot.Prototype;

// Tactical deliberately keeps the vanilla Sonar passive. Its own controller authorizes
// emission, handles power debounce and holds the authoritative auto-ping selection.
internal static class TacticalSonarModes
{
    private delegate bool GetAutoState(Item item, out bool enabled, out float interval);
    private static GetAutoState? getAutoState;
    private static Func<Item, bool>? hasPower;
    private static Type? controllerType;
    private static MethodInfo? getPorts;
    private const float ManualScanSeconds = 4;

    private sealed class Observation
    {
        internal double ScanUntil = double.NegativeInfinity;
        internal double NextPortCheck = double.NegativeInfinity;
        internal ItemComponent? Controller;
    }

    private static readonly ConditionalWeakTable<Item, Observation> observations = new();

    internal static void Install(Harmony harmony, Type controller, Type? tacticalUiType)
    {
        static MethodInfo Required(Type type, string name) =>
            AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);

        void Prefix(Type type, string target, string patch) =>
            harmony.Patch(Required(type, target), prefix: new HarmonyMethod(typeof(TacticalSonarModes), patch));

        getAutoState = Required(controller, "TryGetAutoSonarState").CreateDelegate<GetAutoState>();
        hasPower = Required(controller, "HasOperationalPower").CreateDelegate<Func<Item, bool>>();
        getPorts = Required(controller, "GetTerminalConnectedDockingPorts");
        controllerType = controller;
        Prefix(controller, "UpdateServerOwnedAutoSonar", nameof(BeforeAutoPing));
        Prefix(controller, "UpdateSonarNoise", nameof(BeforeNoiseUpdate));
        Prefix(controller, "NoteServerAutoSonarClientNoise", nameof(BeforeReceivedNoise));
        Prefix(controller, "SetServerSonarPingPlayback", nameof(BeforePlayback));
        Prefix(controller, "SetClientSonarNoise", nameof(BeforeClientNoise));
#if CLIENT
        if (tacticalUiType != null)
        {
            foreach (string trigger in new[] { "TriggerPulsePing", "TriggerWavePing", "TriggerFrequencyModulatedPing",
                         "TriggerFmSectorSonarNoise", "ApplyRemoteSonarPingVisual", "PlayRemoteSonarPingSound" })
                Prefix(tacticalUiType, trigger, nameof(AllowClientEmission));
        }
#endif
    }

    internal static void Reset()
    {
        observations.Clear();
        getAutoState = null;
        hasPower = null;
        getPorts = null;
        controllerType = null;
    }

    internal static bool TryNavigationState(Item item, out bool powered, out bool scanning)
    {
        powered = scanning = false;
        if (getAutoState == null || hasPower == null || !getAutoState(item, out bool automatic, out _))
            return false;
        powered = hasPower(item);
        scanning = automatic || observations.TryGetValue(item, out var state) &&
            Timing.TotalTime < state.ScanUntil;
        return true;
    }

    internal static void RefreshDockingSources(Steering helm, bool force = false)
    {
        if (getPorts == null || controllerType == null) return;
        var state = observations.GetOrCreateValue(helm.Item);
        if (!force && Timing.TotalTime < state.NextPortCheck) return;
        state.NextPortCheck = Timing.TotalTime + 1;
        state.Controller ??= helm.Item.GetComponents<ItemComponent>().FirstOrDefault(controllerType.IsInstanceOfType);
        if (state.Controller == null) return;
        // Match the exact wiring traversal, relay state and controlled vessel used by
        // Tactical's own manual docking button, even after in-round rewiring.
        if (getPorts.Invoke(state.Controller, null) is List<DockingPort> ports)
        {
            helm.DockingSources.Clear();
            helm.DockingSources.AddRange(ports);
        }
    }

    private static bool IsQuiet(Item item)
    {
        if (!Mod.Active || item.Removed || item.Submarine is not {} sub || !AutopilotScope.Allows(sub))
            return false;
#if CLIENT
        if (GameMain.Client != null) return TacticalBridge.RemoteQuiet(item);
#endif
        if (Mod.Settings.Options.Profile != FlightProfile.Silent) return false;
        return FlightProfiles.IsSilent(sub) ||
            TacticalBridge.GetHelm(item) is {} helm && TacticalBridge.Mode(helm) > 0 && PrototypeRuntime.QuietSignal(helm);
    }

    private static bool BeforeAutoPing(ItemComponent __instance, bool ___autoSonarEnabled,
        ref double ___nextServerAutoSonarFallbackPingTime)
    {
        if (!___autoSonarEnabled || !IsQuiet(__instance.Item)) return true;
        // Keep the user's auto setting and interval. A fresh interval starts upon release.
        ___nextServerAutoSonarFallbackPingTime = -1;
        return false;
    }

    private static void RememberScan(Item item, float duration)
    {
        if (duration > 0)
            observations.GetOrCreateValue(item).ScanUntil = Timing.TotalTime + Math.Max(ManualScanSeconds, duration);
    }

    private static bool BeforeClientNoise(ItemComponent __instance, float duration)
    {
        if (IsQuiet(__instance.Item)) return false;
        RememberScan(__instance.Item, duration);
        return true;
    }

    private static void BeforeReceivedNoise(ItemComponent __instance, ref float ___sonarNoiseTimer)
    {
        if (IsQuiet(__instance.Item)) ___sonarNoiseTimer = 0;
        else RememberScan(__instance.Item, ___sonarNoiseTimer);
    }

    private static bool BeforePlayback(ItemComponent __instance, byte modeCode)
    {
        if (IsQuiet(__instance.Item)) return false;
        if (modeCode != 0) RememberScan(__instance.Item, ManualScanSeconds);
        return true;
    }

    private static void BeforeNoiseUpdate(ItemComponent __instance, ref float ___sonarNoiseTimer)
    {
        if (___sonarNoiseTimer > 0 && IsQuiet(__instance.Item)) ___sonarNoiseTimer = 0;
    }

#if CLIENT
    private static bool AllowClientEmission(Item item) => item == null || !IsQuiet(item);
#endif
}
