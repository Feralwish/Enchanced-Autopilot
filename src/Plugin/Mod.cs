using System;
using System.IO;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

public sealed partial class Mod : IBarotraumaPlugin
{
#if RELEASE_PACKAGE
    public const string Version = "3.0.0";
    internal const string PackageName = "Enhanced Autopilot";
    public const string PatchId = "enhancedautopilot.native";
#else
    public const string Version = "2.9.3.3";
    internal const string PackageName = "Enhanced Autopilot Native Beta";
    public const string PatchId = "enhancedautopilot.native.beta";
#endif
    private readonly Prototype.DiagnosticCommands diagnostics=new();
    internal static bool IsOwnPackage(string name) =>
        string.Equals(name,PackageName,StringComparison.OrdinalIgnoreCase);
    private bool initialized, contentReady, disposed, suspended, finalized;
#if CLIENT
    private bool hosted;
#endif
    private ContentPackage? owner;
    // The game can return a new facade per lookup, while registration belongs
    // to the plugin's entire lifetime, including temporary suspension.
    private IGameNetwork? network;
    private Md5Hash? observedPackages;
    private Harmony? harmony;
    private NavigationWarmup? warmup;
    public static bool Active { get; private set; }
    public void Init()
    {
        if (owner!=null || disposed) return;
        owner=PluginServiceProvider.GetService<IContentPackageRetrievalService>().ContentPackage;
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(CheckPackages);
        observedPackages=ContentPackageManager.EnabledPackages.MergedHash;
        suspended=HasConflict();
        if (suspended)
        {
            WarnConflict();
            return;
        }
        Activate();
    }

    private bool HasConflict() => ContentPackageManager.EnabledPackages.All.Any(p => !ReferenceEquals(p,owner) &&
        (IsOwnPackage(p.Name) || p.NameMatches("Enhanced Autopilot") ||
         p.UgcId.TryUnwrap(out var id) && id is SteamWorkshopId {Value:3821418215UL}));

    private static void WarnConflict() =>
        Log("Another Enhanced Autopilot package is enabled. Disable one copy. Native plugin inactive.",Color.Yellow);

    // The game can keep this assembly loaded while adding/removing another
    // package. Check one reference per frame and scan only when the list changed.
    private void CheckPackages(float _)
    {
        if (disposed) return;
        var current = ContentPackageManager.EnabledPackages.MergedHash;
        if (finalized && !ReferenceEquals(current, observedPackages))
        {
            observedPackages = current;
            RefreshPackageState();
        }
        if (!Active || !contentReady) return;
        // The global settings screen can be used without ever updating a helm.
        Api.V1.Update();
        Prototype.NetworkChannels.Retry();
#if CLIENT
        // A local child server can write to our profile while hosting.
        // Re-read our own file once, before the next single-player round.
        // Never copy remote settings into the user's local profile.
        if(GameMain.Client is {} peer)hosted|=peer.IsServerOwner;
        else if(hosted)
        {
            hosted=false;
            LoadSettings();
        }
        Prototype.ModSettingsNetwork.MaintainReceipt();
#endif
    }

    private void RefreshPackageState()
    {
        bool conflict = HasConflict();
        if (conflict == suspended)
        {
            if(Active)TacticalBridge.PackagesChanged();
            return;
        }
        suspended=conflict;
        if (suspended)
        {
            Deactivate();
            WarnConflict();
            return;
        }
        try { Activate(); OnContentLoaded(); }
        catch (Exception e) { Log("Failed to resume native plugin: "+e, Color.Red); }
    }

    private void Activate()
    {
        LoadSettings();
        if (!Settings.Enabled)
        {
            Log("Initialization skipped. Enabled=false in " + Path.GetFileName(ConfigPath),Color.Yellow);
            return;
        }
        try
        {
            initialized = true;
            harmony = PluginServiceProvider.GetService<IHarmonyProvider>().GetHarmony();
            SteeringPatches.Install(harmony);
            var roundStart=AccessTools.Method(typeof(GameSession),"StartRound",new[]{typeof(LevelData),typeof(bool)});
            if(roundStart!=null)harmony.Patch(roundStart,prefix:new HarmonyMethod(typeof(Mod),nameof(BeforeStartRound)),
                postfix:new HarmonyMethod(typeof(Mod),nameof(AfterStartRound)));
            foreach(var method in AccessTools.GetDeclaredMethods(typeof(GameSession)).Where(method=>method.Name=="EndRound"))
                harmony.Patch(method,prefix:new HarmonyMethod(typeof(Mod),nameof(BeforeEndRound)));
#if SERVER
            var serverEnd=AccessTools.GetDeclaredMethods(typeof(Barotrauma.Networking.GameServer))
                .FirstOrDefault(method=>method.Name=="EndGame" &&
                    method.GetParameters().FirstOrDefault()?.ParameterType==typeof(CampaignMode.TransitionType));
            if(serverEnd!=null)harmony.Patch(serverEnd,
                prefix:new HarmonyMethod(typeof(Mod),nameof(CaptureServerTransition)),
                finalizer:new HarmonyMethod(typeof(Mod),nameof(RestoreServerTransition)));
#endif
            Active = true;
            Log("Native plugin initialized " + Version + ".");
        }
        catch (Exception e)
        {
            Dispose();
            Log("Initialization failed; patches removed: " + e, Color.Red);
            throw;
        }
    }
    private static void BeforeStartRound(GameSession __instance)
    {
#if CLIENT
        Prototype.ReportObservation.Reset();
#endif
        if(Active) TacticalBridge.TryInstall();
        if(Active && Prototype.PrototypeRuntime.IsAuthority)Prototype.VoyageJournal.TrackStart(__instance);
    }

    private static void AfterStartRound()
    {
        if(Active)TacticalBridge.BindLoadedHelm();
    }

#if SERVER
    // The dedicated server calls GameSession.EndRound with None even when its
    // own EndGame call carries the actual campaign transition.
    [ThreadStatic] private static CampaignMode.TransitionType? serverTransition;
    private static void CaptureServerTransition(CampaignMode.TransitionType __0,out CampaignMode.TransitionType? __state)
    {__state=serverTransition;serverTransition=__0;}
    private static void RestoreServerTransition(CampaignMode.TransitionType? __state)=>serverTransition=__state;
#endif

    private static void BeforeEndRound(GameSession __instance,object[] __args)
    {
#if CLIENT
        NativeDialogs.ClosePending();
        Prototype.IncidentReports.EndRound();
        Prototype.ReportObservation.Reset();
#endif
        if(!Active)return;
        if (ReferenceEquals(__instance, GameMain.GameSession))
        {
            Api.V1.EndRound();
            Prototype.RoundBindings.Release();
        }
        if(!Prototype.PrototypeRuntime.IsAuthority)return;
        var transition=__args.OfType<CampaignMode.TransitionType>().FirstOrDefault();
#if SERVER
        if(transition==CampaignMode.TransitionType.None && serverTransition.HasValue)transition=serverTransition.Value;
#endif
        try
        {
            Prototype.VoyageJournal.FinishRound(__instance,transition is CampaignMode.TransitionType.ProgressToNextLocation or
                CampaignMode.TransitionType.ProgressToNextEmptyLocation);
        }
        catch(Exception error){Log("Voyage journal finish: "+error.Message);}
    }

    public void OnContentLoaded()
    {
        finalized=true;
        if (!Active || contentReady || disposed) return;
        try
        {
            Prototype.AutopilotLocalization.Initialize(harmony!);
            diagnostics.Install();
            TacticalBridge.TryInstall();
            TacticalNetwork.Initialize();
            Prototype.NativeTransport.Start(network ??= PluginServiceProvider.GetService<IGameNetwork>());
            Prototype.NetworkChannels.Start();
            contentReady=true;
            if(warmup is not { Finished:true })
            {
                warmup=new();
                warmup.Start();
            }
            Log("Native content ready " + Version + "." + Prototype.NetworkChannels.Describe());
        }
        catch (Exception e) { Dispose(); Log("Native content initialization failed: " + e, Color.Red); throw; }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed=true;
        Deactivate();
        network=null;
        owner=null;
        observedPackages=null;
    }
    private void Deactivate()
    {
        if (!initialized) return;
        initialized=false;
        contentReady=false;
        Active = false;
        warmup?.Cancel();
        // A broken optional integration must never strand a patched method,
        // a native GUI override or another subscriber on the next load.
        static void Cleanup(Action release)
        {
            try { release(); }
            catch(Exception e)
            {
                try { Log($"Cleanup {release.Method.DeclaringType?.Name}.{release.Method.Name}: {e}",Color.Red); }
                catch { /* The game logger can already be disposed. */ }
            }
        }
        Cleanup(Api.V1.Stop);
        Cleanup(diagnostics.Dispose);
        Cleanup(Prototype.AutopilotLocalization.Dispose);
        Cleanup(Prototype.QuietOutput.Reset);
        Cleanup(Prototype.NetworkChannels.Stop);
        Cleanup(Prototype.NativeTransport.Stop);
        Cleanup(Prototype.PrototypeNetwork.Dispose);
        Cleanup(Prototype.OperatorNetwork.Dispose);
        Cleanup(Prototype.ControlAnalysisNetwork.Dispose);
        Cleanup(Prototype.ModSettingsNetwork.Dispose);
        Cleanup(Prototype.VoyageJournalNetwork.Dispose);
        Cleanup(Prototype.VoyageJournal.Finish);
        Cleanup(Prototype.CampaignSettings.Reset);
        Cleanup(Prototype.PrototypeRuntime.Reset);
        Cleanup(TacticalNetwork.Reset);
        Cleanup(TacticalBridge.Reset);
#if CLIENT
        hosted=false;
        Cleanup(ReportDelivery.CancelPending);
        Cleanup(NativeDialogs.ClosePending);
        Cleanup(Prototype.OperatorAlertAudio.Dispose);
        Cleanup(Prototype.IncidentReports.EndRound);
        Cleanup(PrototypeGui.Restore);
        Cleanup(ModSettingsMenu.Dispose);
#endif
        if(harmony is {} installed)Cleanup(installed.UnpatchSelf);
        harmony = null;
    }
    internal static void Log(string text, Color? color = null) => DebugConsole.NewMessage("[EnhancedAutopilot] " + text, color ?? Color.Cyan);
}
