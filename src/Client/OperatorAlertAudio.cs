using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Sounds;
using System.Reflection;
using Microsoft.Xna.Framework;
namespace EnhancedAutopilot.Prototype;

// The authority schedules pulses. This class only renders fresh, positional notifications.
internal static class OperatorAlertAudio
{
    private sealed class Playback
    {
        internal OperatorAlertPlaybackPolicy Policy = new();
        internal Submarine? Source;
        internal string? Stream;
        internal SoundChannel? Channel, DockChannel, DiscoveryChannel;
        internal int Volume, DockVolume;
        internal void StopDock()
        {
            DockChannel?.Dispose();
            DockChannel=null;
        }
        internal void Stop()
        {
            Channel?.Dispose();
            Channel=null;
            StopDock();
            DiscoveryChannel?.Dispose();DiscoveryChannel=null;
        }
    }
    private static readonly Dictionary<Steering, Playback> playing = new();
    private static Sound? sound,selection;
    private static double nextSelect;
    internal static void NotifyDiscovery(Steering helm)
    {
        if(!helm.HasPower || OperatorControl.Read(helm)?.Options is not {AudioEnabled:true,AudioVolume:>0} options ||
            Character.Controlled is not {} actor || actor.SelectedItem!=helm.Item && actor.SelectedSecondaryItem!=helm.Item)return;
        var playback=GetPlayback(helm);
        if(playback.Channel is {IsPlaying:true} || playback.DockChannel is {IsPlaying:true} || !EnsureSound())return;
        playback.DiscoveryChannel?.Dispose();
        playback.DiscoveryChannel=PlayOperatorSound(helm,options.AudioVolume);
    }
    internal static void PrepareSelection(Steering helm)
    {
        if(!Mod.Active || GameMain.SoundManager==null || GameMain.SoundManager.Disabled ||
            Timing.TotalTime<nextSelect || OperatorControl.Read(helm)?.Options is not {AudioEnabled:true,AudioVolume:>0})return;
        GetPlayback(helm);
        if(selection?.Disposed==true)selection=null;
        if(selection!=null)return;
        try
        {
            selection=GameMain.SoundManager.LoadSound(ResolveAsset("assets/sounds/selection.ogg"),stream:false);
            EnsureSound();
        }
        catch(Exception e)
        {
            nextSelect=Timing.TotalTime+30;
            Mod.Log("Terminal audio preparation: "+e.Message);
        }
    }
    internal static void Selected(Steering helm)
    {
        if(!Mod.Active || !helm.HasPower || Timing.TotalTime<nextSelect ||
            OperatorControl.Read(helm)?.Options is not {AudioEnabled:true,AudioVolume:>0} options)return;
        try
        {
            PrepareSelection(helm);
            if(selection==null || !ReadyForPlayback(selection))return;
            nextSelect=Timing.TotalTime+.08;
            SoundPlayer.PlaySound(selection,helm.Item.WorldPosition,volume:options.AudioVolume/100f,
                range:650f,hullGuess:helm.Item.CurrentHull,ignoreMuffling:true);
        }
        catch(Exception e)
        {
            nextSelect=Timing.TotalTime+30;
            Mod.Log("Terminal selection audio: "+e.Message);
        }
    }
    private static bool loadFailed;
    private static double nextLoadAttempt = double.NegativeInfinity;
    private static object? session, level;
    internal static void DockButtonReady(Steering terminal, bool available, OperatorOptions? options, ref bool announced)
    {
        var actor=Character.Controlled;
        if (!available) announced=false;
        if (!available || !Mod.Active || terminal.Item.Removed || !terminal.HasPower || !AutopilotScope.Allows(terminal) ||
            options is not { AudioEnabled:true, AudioVolume:>0 } || actor==null ||
            actor.SelectedItem!=terminal.Item && actor.SelectedSecondaryItem!=terminal.Item)
        {
            if (playing.TryGetValue(terminal,out var old))old.StopDock();
            return;
        }
        if (announced) return;
        var playback=GetPlayback(terminal);
        if (!EnsureSound())return;
        playback.StopDock();
        playback.DockChannel=PlayOperatorSound(terminal,options.AudioVolume);
        playback.DockVolume=options.AudioVolume;
        announced=playback.DockChannel!=null;
    }

    private static SoundChannel? PlayOperatorSound(Steering terminal,int volume)
    {
        try
        {
            return sound==null?null:SoundPlayer.PlaySound(sound,terminal.Item.WorldPosition,
                volume:volume/100f,range:2000f,hullGuess:terminal.Item.CurrentHull,ignoreMuffling:false);
        }
        catch (Exception error)
        {
            if (!loadFailed) Mod.Log("Operator alert sound: " + error.Message);
            loadFailed=true;
            return null;
        }
    }
    internal static void Stop(Steering terminal)
    {
        if (playing.Remove(terminal, out var playback)) playback.Stop();
    }
    private static Playback GetPlayback(Steering terminal)
    {
        if (!ReferenceEquals(session, GameMain.GameSession) || !ReferenceEquals(level, Level.Loaded))
        { Reset(); session = GameMain.GameSession; level = Level.Loaded; }
        if (!playing.TryGetValue(terminal, out var playback)) playing[terminal] = playback = new();
        return playback;
    }
    internal static void Update(Steering terminal, ConsoleSnapshot snapshot, string? stream=null)
    {
        if (!AutopilotScope.Allows(terminal) || terminal.Item.Removed) { Stop(terminal); return; }
        var playback=GetPlayback(terminal);
        // Sequence numbers belong to a vessel on the accepted network stream.
        // Stale data must never rebind the mixer or rearm a consumed pulse.
        if (!snapshot.Stale && terminal.ControlledSub is {} source &&
            (!ReferenceEquals(playback.Source,source) || playback.Stream!=stream))
        {
            playback.Stop();
            playback.Source=source;
            playback.Stream=stream;
            playback.Policy=new();
        }
        foreach (var old in playing.Keys.Where(t => t.Item.Removed || !AutopilotScope.Allows(t)).ToArray())
            Stop(old);
        bool allowed = Mod.Active && terminal.HasPower && !snapshot.Stale && snapshot.AlertVolume is > 0 and <= 100;
        // The local docking notification is independent of the authoritative
        // operator call. It can still be playing after the panel has closed.
        if (playback.DockChannel is {} dock)
        {
            if (!allowed || !dock.IsPlaying || OperatorControl.Read(terminal)?.Options is not {AudioEnabled:true} options ||
                options.AudioVolume!=playback.DockVolume)playback.StopDock();
            else dock.Position=new Vector3(terminal.Item.WorldPosition,0);
        }
        bool needsSound = allowed && snapshot.AlertSequence > 0 && snapshot.AlertKind is 1 or 2;
        bool ready = !needsSound || EnsureSound();
        // Do not consume a new authority pulse while the native mixer or its asset is
        // still unavailable. It may be rendered on a later update with the same sequence.
        var decision = playback.Policy.Update(ready && !snapshot.Stale ? snapshot.AlertSequence : 0,
            ready ? snapshot.AlertKind : (byte)0, allowed && ready);
        if (decision.Stop) { playback.Channel?.Dispose(); playback.Channel = null; }
        if (playback.Channel != null && playback.Volume != snapshot.AlertVolume)
        { playback.Channel.Dispose(); playback.Channel = null; }
        if (decision.Play)
        {
            playback.Channel = PlayOperatorSound(terminal,snapshot.AlertVolume);
            playback.Volume = snapshot.AlertVolume;
        }
        if (playback.Channel is { IsPlaying: true } channel)
        {
            channel.Position = new Vector3(terminal.Item.WorldPosition, 0);
            // Gain remains owned by native/SPW muffling, smoothing, and category filters.
            // The user level is supplied once to PlaySound, not reapplied to its result.
        }
    }
    private static bool EnsureSound()
    {
        // Acoustic mods can replace/dispose decoded sounds when their processing mode changes.
        if(sound?.Disposed==true)sound=null;
        if (sound != null) return ReadyForPlayback(sound);
        if (GameMain.SoundManager == null || GameMain.SoundManager.Disabled || Timing.TotalTime < nextLoadAttempt) return false;
        nextLoadAttempt = Timing.TotalTime + 1;
        try
        {
            sound = GameMain.SoundManager.LoadSound(ResolveAsset(), stream: false);
            if (sound != null) { loadFailed = false; return ReadyForPlayback(sound); }
        }
        catch (Exception error)
        {
            if (!loadFailed) Mod.Log("Operator alert sound: " + error.Message);
            loadFailed = true;
        }
        return false;
    }
    private static bool ReadyForPlayback(Sound candidate)
    {
        if (candidate.Disposed || candidate.Loading) return false;
        candidate.FillAlBuffers();
        // SPW Reduced/ExtendedOggSound hide the vanilla Buffers property. Read the
        // most-derived buffer container instead of requiring vanilla Sound.Buffers.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object? buffers = null;
        for (Type? type = candidate.GetType(); type != null; type = type.BaseType)
        {
            var property = type.GetProperty("Buffers", flags | BindingFlags.DeclaredOnly);
            if (property == null) continue;
            buffers = property.GetValue(candidate);
            break;
        }
        if (buffers == null) return false;
        bool main = false;
        foreach (string name in new[] { "AlBuffer", "AlMuffledBuffer", "AlReverbBuffer", "AlHeavyMuffledBuffer", "AlLightMuffledBuffer", "AlMediumMuffledBuffer" })
        {
            var type = buffers.GetType();
            var property = type.GetProperty(name, flags);
            var field = type.GetField(name, flags);
            if (property == null && field == null) { if (name == "AlBuffer") return false; continue; }
            object? value = property != null ? property.GetValue(buffers) : field!.GetValue(buffers);
            if (value == null || Convert.ToUInt32(value) == 0) return false;
            if (name == "AlBuffer") main = true;
        }
        return main;
    }
    private static string ResolveAsset(string relative="assets/sounds/operator-alert.ogg")
    {
        foreach (var package in ContentPackageManager.EnabledPackages.All)
            if (Mod.IsOwnPackage(package.Name))
            {
                string candidate = System.IO.Path.Combine(package.Dir, relative);
                if (System.IO.File.Exists(candidate)) return candidate;
            }
        string location = typeof(OperatorAlertAudio).Assembly.Location;
        var directory = string.IsNullOrEmpty(location) ? null : System.IO.Directory.GetParent(location);
        for (int i = 0; directory != null && i < 5; ++i, directory = directory.Parent)
        {
            string candidate = System.IO.Path.Combine(directory.FullName, relative);
            if (System.IO.File.Exists(candidate)) return candidate;
        }
        throw new System.IO.FileNotFoundException("Enhanced Autopilot alert asset is missing: " + relative);
    }
    internal static void Reset()
    {
        foreach (var playback in playing.Values) playback.Stop();
        selection?.Dispose();selection=null;nextSelect=0;
        playing.Clear(); sound?.Dispose(); sound = null; loadFailed = false;
        nextLoadAttempt = double.NegativeInfinity;
        session = null; level = null;
    }
    internal static void Dispose() => Reset();
}
