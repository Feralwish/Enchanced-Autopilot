using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using EnhancedAutopilot.Prototype;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

// A planner input owned by this adapter. It is never registered in the item's
// component list, power grid, native HUD, saves, or native component-event stream.
internal sealed class TacticalHelm : Steering
{
    internal readonly ItemComponent Controller;
    internal readonly Func<float> ReadNeutral;
    internal readonly Action<float, float> SendWire;
    internal readonly Action<byte> NativeDestination;
    internal Vector2 Wire;
    internal double RefreshAt;
    internal bool Owned;
    internal Character? LastPilot;
    internal string? LastPilotOption;
    internal Order? LastPilotOrder;

    internal TacticalHelm(ItemComponent controller, MethodInfo neutral, MethodInfo send, MethodInfo destination)
        : base(controller.Item, new ContentXElement(controller.Item.Prefab.ContentPackage, new XElement("Steering")))
    {
        Powered.poweredList.Remove(this);
        Controller = controller;
        ReadNeutral = neutral.CreateDelegate<Func<float>>(controller);
        SendWire = send.CreateDelegate<Action<float, float>>(controller);
        NativeDestination = destination.CreateDelegate<Action<byte>>(controller);
        sonar = Item.GetComponent<Sonar>();
    }

    public override bool HasPower => TacticalBridge.Powered(Item);
#if CLIENT
    public override void CreateGUI() { }
#endif
}

internal static partial class TacticalBridge
{
    private const string ControllerName = "EnhancedSonar.EnhancedSonarNavigationController";
    private static readonly ConditionalWeakTable<Item, TacticalHelm> helms = new();
    private static Harmony? integration;
    private static Type? controllerType;
    private static MethodInfo? neutral, send, destination;
    private static Func<Item, bool>? powered;
    private static Func<Item, Submarine?>? vessel;
    private static Func<object, Identifier>? pilotOption;
    private static ContentPackage? source;
    private static WeakReference<Type>? failed;

    // LuaCs may leave superseded dynamic assemblies in the process. Bind to a
    // real component after the round loads. Before that, a live item factory
    // can identify the current assembly without relying on loader internals.
    private static Type? LoadedController()
    {
        foreach (var item in Item.ItemList)
        {
            if (item.Removed || item.Submarine==null) continue;
            foreach (var component in item.Components)
            {
                var type=component.GetType();
                if (type.FullName==ControllerName && AutopilotScope.Allows(item.Submarine)) return type;
            }
        }
        return null;
    }

    private static Type? RegisteredController()
    {
        Type? found=null;
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        foreach (var factory in typeof(Item).GetConstructors(flags))
        {
            if (Harmony.GetPatchInfo(factory) is not {} patches) continue;
            foreach (var patch in patches.Postfixes)
            {
                var candidate=patch.PatchMethod.Module.Assembly.GetType(ControllerName,false);
                if (candidate==null || !typeof(ItemComponent).IsAssignableFrom(candidate)) continue;
                if (found!=null && candidate!=found) return null; // Wait for a real console.
                found=candidate;
            }
        }
        return found;
    }

    internal static void TryInstall() => Reconcile(componentsLoaded:false);
    internal static void BindLoadedHelm() => Reconcile(componentsLoaded:true);
    internal static void PackagesChanged()
    {
        failed=null;
        TryInstall();
    }

    private static void Reconcile(bool componentsLoaded)
    {
        try
        {
            var package=ContentPackageManager.EnabledPackages.All.FirstOrDefault(IsSonar);
            if (package==null)
            {
                if (integration!=null || failed!=null) Reset();
                return;
            }
            var type=(componentsLoaded ? LoadedController() : null) ?? RegisteredController();
            if (integration!=null)
            {
                if (type==controllerType && ReferenceEquals(package,source)) return;
                Reset();
            }
            if (type==null || failed!=null && failed.TryGetTarget(out var old) && old==type) return;
            Install(type,package);
        }
        catch (Exception ex)
        {
            Reset();
            Mod.Log("Tactical Sonar discovery unavailable: "+ex.Message,Color.Orange);
        }
    }

    private static void Install(Type type,ContentPackage package)
    {
        var h = new Harmony(Mod.PatchId + ".tactical.experimental1");
        integration=h;
        source=package;
        failed=null;
        try
        {
            MethodInfo Required(string name, params Type[] args) => AccessTools.DeclaredMethod(type, name, args)
                ?? throw new MissingMethodException(type.FullName, name);
            HarmonyMethod Own(string name) => new(typeof(TacticalBridge), name);
            powered = Required("HasOperationalPower", typeof(Item)).CreateDelegate<Func<Item, bool>>();
            vessel = Required("GetControlledSubmarine", typeof(Item)).CreateDelegate<Func<Item, Submarine?>>();
            neutral = Required("GetEffectiveNeutralBallastLevel");
            send = Required("SendOutputSignals", typeof(float), typeof(float));
            destination = Required("SetClientPlayerDestination", typeof(byte));
            controllerType = type;
            h.Patch(Required("Update", typeof(float), typeof(Camera)), transpiler: Own(nameof(ServerWriter)),
                postfix: Own(nameof(AfterUpdate)));
            h.Patch(Required("UpdateClientDisplayOnlyOutputs", typeof(float)), transpiler: Own(nameof(ClientWriter)));
            // These calls are actual navigation actions, not display refreshes or sonar pings.
            h.Patch(Required("SetClientNavigationAutopilotMode", typeof(bool)), prefix: Own(nameof(NativeTakeover)));
            h.Patch(Required("SetClientManualCommand", typeof(float), typeof(float), typeof(bool)), prefix: Own(nameof(ManualTakeover)));
            h.Patch(Required("SetClientNavigationTarget", typeof(Vector2), typeof(bool)), prefix: Own(nameof(TargetTakeover)));
            h.Patch(destination, prefix: Own(nameof(NativeTakeover)));
            var bot = type.Assembly.GetType("EnhancedSonar.EnhancedSonarBotCompatibilityShared", true)!;
            pilotOption = AccessTools.DeclaredMethod(bot, "GetObjectiveOption").CreateDelegate<Func<object,Identifier>>();
            h.Patch(AccessTools.DeclaredMethod(bot, "ApplyBotNavigationOrder"), prefix: Own(nameof(BotOrder)));
#if SERVER
            // Tactical calls this only after checking the sender and its input lease.
            h.Patch(AccessTools.DeclaredMethod(type,"ClaimNavigationInputOwner") ?? throw new MissingMethodException("TS input lease"),
                postfix: Own(nameof(NativeTakeover)));
#endif
            Type? ui = null;
#if CLIENT
            ui = type.Assembly.GetType("EnhancedSonar.EnhancedSonarDrawPatch", true)!;
            h.Patch(AccessTools.DeclaredMethod(typeof(Steering),"UpdateGUIElements"),prefix:Own(nameof(HasNativeGui)));
            TacticalUi.Install(h, ui);
#endif
            TacticalSonarModes.Install(h, type, ui);
            Mod.Log("Experimental Tactical Sonar terminal bridge active.");
        }
        catch (Exception ex)
        {
            Reset();
            failed = new(type);
            Mod.Log("Tactical Sonar integration unavailable: " + ex, Color.Orange);
        }
    }

    internal static bool IsTactical(Steering helm) => helm is TacticalHelm;
    // The pause menu can be opened before a round or without selecting a helm.
    internal static bool AllowsCustomPalette => !ContentPackageManager.EnabledPackages.All.Any(IsSonar);
    private static bool IsSonar(ContentPackage package) =>
        (package.UgcId.TryUnwrap(out var id) && id is SteamWorkshopId { Value: 3755729681UL }) ||
        package.NameMatches("Tactical Sonar 2.0") || package.NameMatches("Tactical Sonar [beta]");
    internal static bool Powered(Item item) => !item.Removed && powered?.Invoke(item) == true;
    internal static Steering? Resolve(Item item) => item.GetComponent<Steering>() ?? GetHelm(item);
    // A report must not create an adapter for an unattended console.
    internal static Steering? ExistingHelm(Item item) => item.GetComponent<Steering>() ??
        (helms.TryGetValue(item,out var known) ? known : null);
    internal static bool HasController(Item item) => controllerType != null && item.Components.Any(c => c.GetType() == controllerType);

    internal static Steering? GetHelm(Item item)
    {
        if (integration == null || item.Removed || !AutopilotScope.Allows(item.Submarine)) return null;
        if (helms.TryGetValue(item, out var found)) return found;
        if (item.GetComponent<Steering>() != null) return null;
        var controller = item.Components.FirstOrDefault(c => c.GetType() == controllerType);
        if (controller == null) return null;
        var helm = new TacticalHelm(controller, neutral!, send!, destination!);
        helms.Add(item, helm);
        Refresh(helm);
        return helm;
    }

    internal static int LocalMode(Steering s) => s is TacticalHelm && PrototypeRuntime.Selected(s)
        ? (PrototypeRuntime.ReturnSelected(s) ? 3 : s.LevelStartSelected ? 2 : 1) : 0;
    internal static int Mode(Steering s) => TacticalNetwork.Mode(s);
    internal static bool RequestMode(Steering s,int mode) => TacticalNetwork.RequestMode(s,mode);
    internal static bool TryGetDestination(Steering s,out Vector2 world) => TacticalNetwork.TryGetDestination(s,out world);
    internal static bool RemoteQuiet(Item item) => helms.TryGetValue(item,out var s) && TacticalNetwork.Quiet(s);
    private static void NativeTakeover(ItemComponent __instance)
    {
        if (PrototypeRuntime.IsAuthority && helms.TryGetValue(__instance.Item,out var helm) &&
            (helm.Owned || helm.AutoPilot || PrototypeRuntime.RunningControlTrial(helm))) Release(helm);
    }
    private static void ManualTakeover(ItemComponent __instance,bool __2)
    { if (__2) NativeTakeover(__instance); }
    private static void TargetTakeover(ItemComponent __instance,bool __1)
    { if (__1) NativeTakeover(__instance); }
    // The full mod already relabels the vanilla orders. Don't let Tactical
    // interpret the crew's mission order as a trip back to the starting station.
    private static bool BotOrder(Item item, Character character, object objective)
    {
        if (objective == null || character == null || GetHelm(item) is not TacticalHelm helm ||
            helm.ControlledSub == null || !AutopilotScope.Allows(helm)) return true;
        var option = pilotOption!(objective).Value;
        int mode = option switch { "navigateback" => 2, "navigatetodestination" => 1, _ => 0 };
        if (!PrototypeRuntime.IsAuthority) return mode == 0;
        var order = objective as Order;
        bool changed = character != helm.LastPilot || option != helm.LastPilotOption ||
                       order != null && !ReferenceEquals(helm.LastPilotOrder,order);
        helm.LastPilot = character;
        helm.LastPilotOption = option;
        if (order != null) helm.LastPilotOrder = order;
        if (changed)
        {
            if (mode != 0) ApplyMode(helm,mode,operatorRequest:PrototypeRuntime.ReturnSelected(helm));
            else if (option is "maintainposition" or "navigatetactical") Release(helm);
        }
        return mode == 0;
    }
#if CLIENT
    private static bool HasNativeGui(Steering __instance) => __instance is not TacticalHelm;
#endif

    // Both insertion points are downstream of power and upstream of the first
    // native motion branch. Keep sonar noise, status pins and networking running.
    private static IEnumerable<CodeInstruction> ServerWriter(IEnumerable<CodeInstruction> input, ILGenerator generator)
    {
        var code = input.ToList();
        var startup = AccessTools.DeclaredMethod(controllerType,"EnsureStartupAutopilotHold");
        int at = code.FindIndex(i => i.Calls(startup));
        if (at < 1 || code.Count(i => i.Calls(startup)) != 1 || code[at-1].opcode != OpCodes.Ldarg_0)
            throw new InvalidOperationException("Unsupported Tactical Sonar authority update.");
        return InsertWriter(code, at-1, generator);
    }
    private static IEnumerable<CodeInstruction> ClientWriter(IEnumerable<CodeInstruction> input, ILGenerator generator)
    {
        var code = input.ToList();
        var manual = AccessTools.DeclaredField(controllerType,"manualControlActive");
        int at = code.FindIndex(i => i.LoadsField(manual));
        if (at < 1 || code[at-1].opcode != OpCodes.Ldarg_0) throw new InvalidOperationException("Unsupported Tactical Sonar display update.");
        return InsertWriter(code, at-1, generator);
    }
    private static IEnumerable<CodeInstruction> InsertWriter(List<CodeInstruction> code, int at, ILGenerator generator)
    {
        var resume = generator.DefineLabel();
        var first = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[at]);
        code[at].labels.Add(resume);
        code.InsertRange(at, new[]{ first, new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(TacticalBridge),nameof(Drive))),
            new CodeInstruction(OpCodes.Brfalse,resume), new CodeInstruction(OpCodes.Ret) });
        return code;
    }

    private static bool Drive(ItemComponent component, float dt)
    {
        if (!Mod.Active || !helms.TryGetValue(component.Item,out var helm)) return false;
        try
        {
            Refresh(helm);
            if (!AutopilotScope.Allows(helm)) return false;
        }
        catch(Exception error)
        {
            if(!helm.Owned){PrototypeDiagnostics.Error("tactical-refresh",error);return false;}
            AbortAdapter(helm,error);
            return true;
        }
        return DriveTactical(helm,dt);
    }

    private static void AfterUpdate(ItemComponent __instance)
    {
        if (!Mod.Active) return;
        TacticalHelm? helm=null;
        try
        {
            if (!helms.TryGetValue(__instance.Item,out helm) && (helm=GetHelm(__instance.Item) as TacticalHelm)==null) return;
            if (!AutopilotScope.Allows(helm))
            {
                if (PrototypeRuntime.IsAuthority) Release(helm);
                return;
            }
            PollTactical(helm);
        }
        catch(Exception error)
        {
            if(helm?.Owned==true)AbortAdapter(helm,error);
            else PrototypeDiagnostics.Error("tactical-poll",error);
        }
    }

    internal static void Reset()
    {
        // Runtime.Reset only parks the virtual Steering. Tactical still holds
        // its pre-BASU order and will execute it on its next native update.
        // Release invokes Steering.AutoPilot, which refreshes the vanilla GUI.
        // Keep HasNativeGui installed until every virtual helm has let go.
        if (PrototypeRuntime.IsAuthority && Level.Loaded!=null)
        {
            foreach (var (item,helm) in helms)
            {
                if (!helm.Owned || item.Removed) continue;
                try
                {
                    Release(helm);
                    // A remote terminal may have switched vessels since the last frame.
                    if (helm.ControlledSub is { Removed:false } sub && ReferenceEquals(vessel?.Invoke(item),sub) &&
                        item.Components.Contains(helm.Controller)) helm.NativeDestination(1);
                }
                catch (Exception ex) { Mod.Log($"Tactical Sonar handoff at {item.ID}: {ex.Message}",Color.Orange); }
            }
        }
        var previous=integration;
        integration=null;
        try { previous?.UnpatchSelf(); }
        catch (Exception ex) { Mod.Log("Tactical Sonar patch removal: "+ex.Message,Color.Orange); }
        source=null;
        failed=null;
        helms.Clear();
        controllerType=null; powered=null; vessel=null; neutral=null; send=null; destination=null; pilotOption=null;
        TacticalNetwork.Reset();
        TacticalSonarModes.Reset();
#if CLIENT
        TacticalUi.ReleaseBindings();
#endif
    }
}
