using Barotrauma;
using Barotrauma.Items.Components;
using System.Globalization;
using Context=EnhancedAutopilot.Prototype.PrototypeRuntime.Context;

namespace EnhancedAutopilot.Prototype;

// Each command and the corresponding section in ea_report use the same local observation.
// No UI getters that start a study, visit a mission, create a context or send a request.
internal sealed partial class DiagnosticReadout(Steering? selected)
{
    internal sealed record Section(string Name,string Help,Func<DiagnosticReadout,IEnumerable<string>> Read,bool NeedsHelm=true);
    internal static readonly Section[] Sections=
    [
        new("ea_status","Show versions, role and selected helm.",x=>x.Status(),false),
        new("ea_sync","Show navigation and settings traffic, last replies and rejections.",x=>x.Sync(),false),
        new("ea_case","Show map, vessel source and active settings for reproduction.",x=>x.Reproduction(),false),
        new("ea_why","Show the command reason and last helm handoff, or the latest server indication.",x=>x.Why()),
        new("ea_history","Show the last helm handoff and 20 decision changes, or received display changes.",x=>x.History()),
        new("ea_route","Inspect route progress, local avoidance and retries.",x=>x.Route()),
        new("ea_sonar","Check sonar, receivers and active sonar requirement.",x=>x.SonarState()),
        new("ea_power","Show supply, demand and actuator readings.",x=>x.Power()),
        new("ea_control","Inspect cached control paths and calibration without starting a trial.",x=>x.Control()),
        new("ea_circuit","Inspect physical inputs of propulsion devices and relay states.",x=>x.Circuit()),
        new("ea_dock","Inspect docking ports, alignment, lock and timer.",x=>x.Dock()),
        new("ea_mission","Inspect objective, approach and departure conditions.",x=>x.Mission()),
        new("ea_drone","Inspect carrier, return request and speed coordination.",x=>x.Drone()),
        new("ea_perf","Show last, mean and peak cost of completed local surveys.",x=>x.Performance()),
        new("ea_errors","Show the last 10 local fallback groups since mod load.",_=>Errors(),false),
        new("ea_mods","List enabled Workshop IDs and numeric versions in load order.",x=>x.Packages(),false)
    ];
    private Steering Helm=>selected!;
    internal Submarine? Station {get;init;}
    private Submarine? Vessel=>selected==null?Station:selected.ControlledSub;
    private static bool Authority=>PrototypeRuntime.IsAuthority;
    private Context? Local=>Authority && PrototypeRuntime.IsCurrentLevel && Vessel is {} sub &&
        PrototypeRuntime.TryContext(sub,out var c) && c.Owner==Helm ? c : null;
    private OperatorOptions? Options=>Authority?Mod.Settings.Options:OperatorNetwork.Inspect(Helm)?.Options;
    private static string N(double n)=>double.IsFinite(n)?n.ToString("0.###",CultureInfo.InvariantCulture):"n/a";
    private static string Age(double t)=>t<0?"none":SyncTrace.Age(t);
    private static string NumericVersion(string? v)=>Version.TryParse(v,out var parsed)?parsed.ToString():"unknown";

    internal List<string> Lines(Section section)
    {
        var lines=new List<string>();
        try
        {
            if(section.NeedsHelm && selected==null && !(section.Name=="ea_power" && Station!=null))lines.Add(section.Name+" no-terminal");
            else if(section.NeedsHelm && selected!=null && !AutopilotScope.Allows(Helm))
                lines.Add(section.Name+" outside-fleet-or-disconnected");
            else foreach(var raw in section.Read(this))
            {
                if(lines.Count>=128){lines.Add(section.Name+" truncated (128 lines)");break;}
                lines.Add(section.Name+" "+DiagnosticText.Line(raw));
            }
        }
        catch(Exception ex)
        {
            // One unavailable adapter should not discard all the other evidence.
            lines.Add(section.Name+" unavailable ("+ex.GetType().Name+")");
        }
        return lines;
    }

    private IEnumerable<string> Status()
    {
#if CLIENT
        string role=GameMain.Client==null?"singleplayer":GameMain.Client.GameStarted?"client":"client-lobby";
#else
        string role="server clients="+(GameMain.Server?.ConnectedClients.Count??0);
#endif
        var lua=ContentPackageManager.EnabledPackages.All.FirstOrDefault(package=>
            package.UgcId.TryUnwrap(out var id) && id is SteamWorkshopId {Value:2559634234UL} ||
            package.NameMatches("LuaCsForBarotrauma"));
        yield return $"EA={Mod.Version} game={typeof(Steering).Assembly.GetName().Version} loader=native LuaCsPackage={NumericVersion(lua?.ModVersion?.ToString())} role={role} level={Level.Loaded!=null} build={typeof(Mod).Module.ModuleVersionId:N}";
        // A manifest may outlive its DLL or there may be two enabled copies.
        // A title/Workshop match identifies a candidate, not the loaded file.
        var candidates=ContentPackageManager.EnabledPackages.All.Where(package=>
            package.UgcId.TryUnwrap(out var ugc) && ugc is SteamWorkshopId {Value:3821418215UL} ||
            Mod.IsOwnPackage(package.Name) || package.NameMatches("Enhanced Autopilot")).ToArray();
        string declared=candidates.Length==1?NumericVersion(candidates[0].ModVersion?.ToString()):"unknown";
        string match=candidates.Length>1?"ambiguous":declared=="unknown"?"unknown":declared==Mod.Version?"yes":"no";
        yield return $"dllVersion={Mod.Version} candidateManifests={candidates.Length} manifestVersion={declared} exactMatch={match}";
#if CLIENT
        yield return $"terminalLanguage={TerminalText.Language} gameLanguage={GameSettings.CurrentConfig.Language.Value}";
#endif
        if(selected==null)
        {
            yield return "no-terminal";
            if(Station!=null)yield return $"vesselId={Station.ID} class={Station.Info.SubmarineClass} velocityMps=({N(Station.Velocity.X)},{N(Station.Velocity.Y)}) dockedTo={Station.DockedTo.Count()}";
            yield break;
        }
        string mode=!Helm.AutoPilot?"manual":Helm.MaintainPos?"hold":Helm.LevelStartSelected?"mission":Helm.LevelEndSelected?"passage":"other";
        if(Local?.Return!=null && PrototypeRuntime.Selected(Helm))mode="return";
#if CLIENT
        if(!Authority && PrototypeNetwork.Inspect(Helm).View?.Mode==CarrierNavigation.ReturnModeText)mode="return";
#endif
        string line=$"helm={Helm.Item.ID} vessel={Vessel?.ID.ToString()??"none"} mode={mode} power={Helm.HasPower} conditionPct={N(Helm.Item.ConditionPercentage)} scope={AutopilotScope.Allows(Helm)} tactical={TacticalBridge.IsTactical(Helm)}";
#if CLIENT
        line+=$" operator={OperatorNetwork.IsCurrentOperator(Helm,Character.Controlled)}";
        if(!Authority)line+=$" nav={PrototypeNetwork.State(Helm)} settings={(OperatorNetwork.Inspect(Helm)==null?"waiting":"fresh")}";
#endif
        yield return line;
        if(Vessel is {} sub && AutopilotScope.Allows(Helm))
        {
            yield return $"vesselId={sub.ID} velocityMps=({N(sub.Velocity.X)},{N(sub.Velocity.Y)}) dockedTo={sub.DockedTo.Count()}";
            string name=sub.Info.Name;
            if(name.IndexOfAny(['/', '\\', ':'])>=0)name="omitted";
            yield return $"type={sub.Info.Type} class={sub.Info.SubmarineClass} stationVessel={Helm.Item.Submarine?.ID} vesselName={name}";
        }
        if(Options is {} o)yield return $"profile={o.Profile} ice={o.IceProtocol} missionIce={o.MissionIce} clearMissionIce={o.ClearMissionIce} approach={o.Approach} missionDock={o.MissionDocking} dock={o.Docking} delaySec={o.DockingDelay} order={o.Order} resume={o.Resumption} failure={o.Failure} departureSec={o.DepartureDelay}";
        else yield return "settings=unknown";
    }
    private IEnumerable<string> Sync()
    {
        if(selected!=null)yield return $"helm={Helm.Item.ID} power={Helm.HasPower} conditionPct={N(Helm.Item.ConditionPercentage)} broken={Helm.Item.Condition<=0}";
#if CLIENT
        if(Authority){yield return "offline (singleplayer)";yield break;}
#endif
        yield return PrototypeNetwork.Describe(selected);
        yield return OperatorNetwork.Describe(selected);
        foreach(var line in PrototypeNetwork.Rejections(selected?.Item.ID))yield return line;
        foreach(var line in OperatorNetwork.Rejections(selected?.Item.ID))yield return line;
#if SERVER
        if(selected!=null && AutopilotScope.Allows(selected))
            foreach(var line in PrototypeNetwork.PublishedFrames(selected))yield return line;
#endif
    }
    private static IEnumerable<string> Errors()
    {
        var groups=PrototypeDiagnostics.Faults.Snapshot();
        yield return $"groupsShown={groups.Length} max=10 scope=local-all-helms-since-load";
        foreach(var group in groups.Reverse())
            yield return $"lastUtc={group.Last:O} source={group.Source} type={group.Kind} repeated={group.Count} firstSiteIL={group.FirstSite}";
    }
    private static string PackageIdentity(ContentPackage package) =>
        package.UgcId.TryUnwrap(out var id) && id is SteamWorkshopId workshop ? workshop.Value.ToString(CultureInfo.InvariantCulture) : "local";

    private static string Digest(Md5Hash? hash)
    {
        var text=hash?.StringRepresentation;
        return text is {Length:>=12 and <=64} && text.All(char.IsAsciiHexDigit) ? text : "unknown";
    }

    private IEnumerable<string> Reproduction()
    {
        if(Level.Loaded is {} level)
        {
            yield return $"seed={DiagnosticText.MapSeed(level.Seed)} type={level.Type} difficulty={N(level.Difficulty)} generator={DiagnosticText.Identifier(level.GenerationParams?.Identifier.Value)} biome={DiagnosticText.Identifier(level.LevelData?.Biome?.Identifier.Value)} sizeDisplay={level.Size.X}x{level.Size.Y}";
        }
        else yield return "no-level";
        if(Vessel is not {} sub || !AutopilotScope.Allows(sub))yield break;
        if((selected!=null || Authority) && Options is {} o)
            yield return $"descent={o.DescentResponse} landing={o.LandingPolicy} discovery={o.Discovery} finish={o.Finish} sound={o.AudioEnabled} volume={o.AudioVolume}";
        yield return $"vessel={sub.ID} station={selected?.Item.Submarine?.ID??Station?.ID} flipped={sub.FlippedX} neutral={(selected==null?"unknown":N(Helm.NeutralBallastLevel))}";
        // SubmarineInfo.MD5Hash may open the file and block on a task. Use
        // the cached value and exact package path only, never export a path.
        var info=sub.Info;
        string cached=Digest(info.hash);
        yield return $"vesselHash={cached} gameVersion={NumericVersion(info.GameVersion?.ToString())}";
        if(!string.IsNullOrWhiteSpace(info.FilePath))
        {
            string path=Path.GetFullPath(info.FilePath);
            var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
            int position=0;
            foreach(var package in ContentPackageManager.EnabledPackages.All)
            {
                position++;
                foreach(var file in package.Files.OfType<SubmarineFile>())
                {
                    if(!string.Equals(file.Path.FullPath,path,comparison))continue;
                    yield return $"vesselSource={PackageIdentity(package)} position={position} version={NumericVersion(package.ModVersion?.ToString())} contentHash={Digest(file.Hash)}";
                    yield break;
                }
            }
        }
        yield return "vesselSource=unresolved";
    }

    private IEnumerable<string> Packages()
    {
        int index=0,other=0;
        var ids=new List<string>();
        foreach(var package in ContentPackageManager.EnabledPackages.All)
        {
            index++;
            string id=PackageIdentity(package);
            if(id=="local")other++;
            string digest=Digest(package.Hash);
            ids.Add($"{index}={id}@{NumericVersion(package.ModVersion?.ToString())}#{digest[..Math.Min(12,digest.Length)]}");
        }
        yield return $"packages={index} withoutWorkshopId={other} setTag={DiagnosticText.Fingerprint(string.Join("|",ids))} format=position=id@version#hash12";
        foreach(var group in ids.Chunk(6))yield return string.Join(" ",group);
    }
}
