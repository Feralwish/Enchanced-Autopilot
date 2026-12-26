using System.Xml.Linq;
using EnhancedAutopilot;
using EnhancedAutopilot.Prototype;

int passed = 0;
void Check(bool value, string name) { if (!value) throw new Exception(name); passed++; }
foreach (var (text, expected) in new[] { ("10",10), ("4.9",4), ("4,9",4), ("-3.5",1), ("0",1), ("100",99), ("+99.9",99), ("  2,6  ",2), ("999999999999999999999999999999999999999999999",99) })
    Check(OperatorOptions.TryParseDelay(text,out int value) && value == expected, "Delay " + text);
foreach (string? text in new[] { null, "", " ", "NaN", "Infinity", "-Infinity", "3s", "4,5.6", "1 000", "--1", "1e2" })
    Check(!OperatorOptions.TryParseDelay(text,out _), "Reject delay " + text);
var defaults = new OperatorOptions();
Check(defaults.Profile == FlightProfile.Full && defaults.Order == MissionOrder.Nearest && defaults.Resumption == RouteResumption.Confirmation && defaults.Failure == MissionFailure.Skip && defaults.Approach == TargetApproach.KeepDistance && defaults.DepartureDelay == 10, "Defaults");
Check(defaults.IsValid, "Defaults supported");
Check(!defaults.TryChange(OptionKey.Finish,2,out _) && !defaults.TryChange(OptionKey.Discovery,-1,out _),"reject bad route settings");
var routeSettings=new XElement("Settings");
(defaults with { Finish=RouteFinish.Hold, Discovery=DiscoveryPolicy.Ignore }).WriteTo(routeSettings);
Check(OperatorOptions.Load(routeSettings)==(defaults with {Finish=RouteFinish.Hold,Discovery=DiscoveryPolicy.Ignore}),"route options persist");
Check(defaults.DescentResponse==DescentResponse.Early && defaults.LandingPolicy==LandingPolicy.Adaptive &&
    (int)OptionKey.DescentResponse==13 && (int)OptionKey.LandingPolicy==14,"Emergency defaults and appended option IDs");
Check(!defaults.TryChange(OptionKey.DescentResponse,-1,out _) && !defaults.TryChange(OptionKey.DescentResponse,2,out _) &&
    !defaults.TryChange(OptionKey.LandingPolicy,-1,out _) && !defaults.TryChange(OptionKey.LandingPolicy,3,out _) &&
    !(defaults with {DescentResponse=(DescentResponse)2}).IsValid &&
    !(defaults with {LandingPolicy=(LandingPolicy)3}).IsValid,"Invalid emergency options rejected");
Check(OperatorOptions.Load(XElement.Parse("<Settings><OperatorOptions><DescentResponse>2</DescentResponse><LandingPolicy>-1</LandingPolicy></OperatorOptions></Settings>"))==defaults,
    "Invalid stored emergency settings fall back to early response and adaptive landing");
foreach(var profile in Enum.GetValues<FlightProfile>())
foreach(var response in Enum.GetValues<DescentResponse>())
foreach(var landing in Enum.GetValues<LandingPolicy>())
{
    var before=defaults with {Profile=profile,Resumption=RouteResumption.Automatic};
    Check(before.TryChange(OptionKey.DescentResponse,(int)response,out var changed) &&
        changed==before with {DescentResponse=response},"Changing stabilization preserves all other settings");
    Check(changed.TryChange(OptionKey.LandingPolicy,(int)landing,out var configured) &&
        configured==changed with {LandingPolicy=landing},"Landing policy is independent of stabilization and profile");
    var xml=new XElement("Settings");configured.WriteTo(xml);
    Check(OperatorOptions.Load(xml)==configured,"Emergency settings round-trip on "+profile);
    var labels=new List<string>();
    var choices=new List<(OptionKey Key,int Value,bool Selected,string Caption)>();
    TerminalScreens.DescentSettings(configured,labels.Add,(key,value,selected,caption)=>choices.Add((key,value,selected,caption)));
    Check(labels.SequenceEqual(new[]{"DescentResponse","LandingPolicy"}) &&
        choices.Select(r=>r.Caption).SequenceEqual(new[]{"DescentEarly","DescentOnLoss","LandingAdaptive","LandingLevelOnly","LandingBrake"}),
        "Both consoles offer the two emergency groups in order");
    Check(choices.Where(r=>r.Selected).Select(r=>(r.Key,r.Value)).SequenceEqual(new[]{
        (OptionKey.DescentResponse,(int)response),(OptionKey.LandingPolicy,(int)landing)}),
        "Both consoles mark only the two active emergency choices");
}
Check(defaults.MissionIce==MissionIceMode.ClearPath && defaults.ClearMissionIce && (int)OptionKey.MissionIce==12,
    "Mission ice preference is enabled by default and the option id is appended");
Check(!defaults.TryChange(OptionKey.MissionIce,-1,out _) && !defaults.TryChange(OptionKey.MissionIce,2,out _) &&
    !(defaults with { MissionIce=(MissionIceMode)255 }).IsValid,"Invalid mission ice preference rejected");
Check(OperatorOptions.Load(XElement.Parse("<Settings><OperatorOptions><MissionIce>9</MissionIce></OperatorOptions></Settings>"))==defaults,
    "Unknown mission ice values use the default");
foreach(var preference in Enum.GetValues<MissionIceMode>())
foreach(var profile in Enum.GetValues<FlightProfile>())
foreach(var protocol in Enum.GetValues<IceProtocol>())
{
    var before=defaults with { Profile=profile, IceProtocol=protocol };
    Check(before.TryChange(OptionKey.MissionIce,(int)preference,out var changed) &&
        changed==before with {MissionIce=preference},"Mission ice remains independent of route protocol and profile");
    Check(changed.ClearMissionIce==(profile!=FlightProfile.Silent && preference==MissionIceMode.ClearPath),
        "Silent running overrides only the effective mission setting");
    var xml=new XElement("Settings");changed.WriteTo(xml);
    Check(OperatorOptions.Load(xml)==changed,"Stored mission ice choice survives all profiles");
}
Check(defaults.MissionDocking==MissionDockingMode.WhenPossible && (int)OptionKey.MissionDocking==11,
    "Mission docking enabled by default, v4 option ids retained");
Check(!defaults.TryChange(OptionKey.MissionDocking,-1,out _) && !defaults.TryChange(OptionKey.MissionDocking,2,out _)
    && !(defaults with { MissionDocking=(MissionDockingMode)255 }).IsValid,"Invalid mission docking rejected");
foreach(var approach in Enum.GetValues<TargetApproach>())
foreach(var docking in Enum.GetValues<DockingMode>())
{
    var before=defaults with { Approach=approach, Docking=docking, DockingDelay=21 };
    Check(before.TryChange(OptionKey.MissionDocking,(int)MissionDockingMode.ApproachOnly,out var changed)
        && changed==before with { MissionDocking=MissionDockingMode.ApproachOnly } && changed!=before,
        "Approach-only preserves the approach and port settings");
    var xml=new XElement("Settings");changed.WriteTo(xml);
    Check(OperatorOptions.Load(xml)==changed,"Approach-only persists independently of "+approach+" and "+docking);
}
Check(defaults.IceProtocol==IceProtocol.AvoidObstacles && (int)OptionKey.IceProtocol==10,"Default bypass protocol and appended stable option key");
foreach(var protocol in Enum.GetValues<IceProtocol>())
{
    Check(defaults.TryChange(OptionKey.IceProtocol,(int)protocol,out var configured) && configured.IceProtocol==protocol,"Structural ice option "+protocol);
    var retained=configured with{Profile=FlightProfile.Silent};
    var xml=new XElement("Settings");retained.WriteTo(xml);
    Check(retained.IsValid && OperatorOptions.Load(xml)==retained,"Silent config load and persistence retain protocol "+protocol);
    Check(retained.TryChange(OptionKey.IceProtocol,(int)protocol,out _),"Structural validation does not depend on live profile "+protocol);
}
Check(!defaults.TryChange(OptionKey.IceProtocol,3,out _) && !defaults.TryChange(OptionKey.IceProtocol,-1,out _),"Undefined ice protocols rejected");
Check(OperatorOptions.Load(XElement.Parse("<Settings><OperatorOptions><IceProtocol>255</IceProtocol></OperatorOptions></Settings>")).IceProtocol==IceProtocol.AvoidObstacles,"Unknown saved ice protocol falls back safely");
Check(defaults.TryChange(OptionKey.Order,(int)MissionOrder.Manual,out var manual) && manual.Order == MissionOrder.Manual && defaults.Order == MissionOrder.Nearest, "Immutable order change");
Check(defaults.TryChange(OptionKey.Profile,(int)FlightProfile.Silent,out var silent) && silent.Profile == FlightProfile.Silent, "Silent supported");
Check(defaults.TryChange(OptionKey.Profile,(int)FlightProfile.Cruise,out _), "Cruise supported");
Check(defaults.TryChange(OptionKey.Resumption,(int)RouteResumption.Automatic,out _), "Automatic supported");
Check(defaults.TryChange(OptionKey.Approach,(int)TargetApproach.Minimum,out _), "Minimum supported");
Check(!defaults.TryChange((OptionKey)255,0,out _) && !defaults.TryChange(OptionKey.DepartureDelay,0,out _) && !defaults.TryChange(OptionKey.DepartureDelay,100,out _), "Reject invalid enum and range");
Check(OperatorOptions.Load(XElement.Parse("<EnhancedAutopilot><Enabled>false</Enabled><ConsoleColor>#123456</ConsoleColor></EnhancedAutopilot>")) == defaults, "Old config compatibility");
var root = XElement.Parse("<EnhancedAutopilot custom='yes'><Enabled>false</Enabled><ConsoleColor>#123456</ConsoleColor><Future>keep</Future><OperatorOptions mode='persist'><Extra>keep too</Extra><Profile>0</Profile><Order>1</Order><Resumption>1</Resumption><Approach>0</Approach><DepartureDelay>2,9</DepartureDelay></OperatorOptions></EnhancedAutopilot>");
var loaded = OperatorOptions.Load(root);
Check(loaded.MissionDocking==MissionDockingMode.WhenPossible,"Legacy settings allow mission docking");
Check(loaded.DescentResponse==DescentResponse.Early && loaded.LandingPolicy==LandingPolicy.Adaptive,
    "Legacy settings retain early stabilization and adaptive landing");
Check(loaded.MissionIce==MissionIceMode.ClearPath && !loaded.ClearMissionIce,"Legacy silent save keeps the default preference inactive");
Check(loaded.Profile == FlightProfile.Silent && loaded.Order == MissionOrder.Manual && loaded.Resumption == RouteResumption.Automatic && loaded.Approach == TargetApproach.Minimum && loaded.DepartureDelay == 2, "New implemented values load from saved settings");
Check(OperatorOptions.Load(XElement.Parse("<EnhancedAutopilot><OperatorOptions><Profile>255</Profile><Resumption>-1</Resumption><Approach>8</Approach></OperatorOptions></EnhancedAutopilot>")) == defaults, "Unknown saved enum values still fall back");
loaded.WriteTo(root);
Check(root.Attribute("custom")?.Value == "yes" && root.Element("Enabled")?.Value == "false" && root.Element("ConsoleColor")?.Value == "#123456" && root.Element("Future")?.Value == "keep" && root.Element("OperatorOptions")?.Attribute("mode")?.Value == "persist" && root.Element("OperatorOptions")?.Element("Extra")?.Value == "keep too", "Unknown XML preserved");
Check(OperatorOptions.Load(root) == loaded, "XML roundtrip");
OperatorControl.ResetAuthority(); Mod.Settings.Options = defaults;
Check(OperatorControl.ChangeAuthoritative(0,OptionKey.Order,(int)MissionOrder.Manual), "Accepted authority change");
Check(OperatorControl.GetAuthorityView() == new OperatorView(manual,1), "Authority snapshot revision");
Check(!OperatorControl.ChangeAuthoritative(0,OptionKey.Discovery,(int)DiscoveryPolicy.Add,out var staleReason) &&
    staleReason=="stale-revision" && Mod.Settings.Options.Discovery == DiscoveryPolicy.Ask, "Stale operator cannot overwrite");
Mod.FailSave = true;
Check(!OperatorControl.ChangeAuthoritative(1,OptionKey.Discovery,(int)DiscoveryPolicy.Add,out var saveReason) &&
    saveReason=="settings-write" && OperatorControl.GetAuthorityView().Revision == 1 &&
    Mod.Settings.Options.Discovery == DiscoveryPolicy.Ask, "Failed persistence not acknowledged");
Mod.FailSave = false;
Check(!OperatorControl.ChangeAuthoritative(1,OptionKey.Profile,255), "Authority rejects undefined profile");
Check(OperatorControl.ChangeAuthoritative(1,OptionKey.Discovery,(int)DiscoveryPolicy.Add) && OperatorControl.GetAuthorityView().Revision == 2, "Next operator retries with fresh revision");
Check(OperatorControl.ChangeAuthoritative(2,OptionKey.Discovery,(int)DiscoveryPolicy.Add) && OperatorControl.GetAuthorityView().Revision == 2, "Idempotent update retains revision");
foreach (var (key, value) in new[] { (OptionKey.Profile, (int)FlightProfile.Silent),
    (OptionKey.DescentResponse,(int)DescentResponse.OnLoss),(OptionKey.LandingPolicy,(int)LandingPolicy.LevelOnly),
    (OptionKey.LandingPolicy,(int)LandingPolicy.Brake),(OptionKey.DescentResponse,(int)DescentResponse.Early),
    (OptionKey.LandingPolicy,(int)LandingPolicy.Adaptive),
    (OptionKey.Profile, (int)FlightProfile.Cruise), (OptionKey.Resumption, (int)RouteResumption.Automatic),
    (OptionKey.Approach, (int)TargetApproach.Minimum), (OptionKey.AudioEnabled, 0), (OptionKey.AudioVolume, 0),
    (OptionKey.AudioVolume, 100), (OptionKey.MissionDocking, (int)MissionDockingMode.ApproachOnly),
    (OptionKey.MissionDocking, (int)MissionDockingMode.WhenPossible),
    (OptionKey.MissionIce, (int)MissionIceMode.ApproachOnly), (OptionKey.MissionIce, (int)MissionIceMode.ClearPath) })
{
    var before = OperatorControl.GetAuthorityView();
    Check(OperatorControl.ChangeAuthoritative(before.Revision, key, value), "Authority accepts implemented " + key + "=" + value);
    Check(OperatorControl.GetAuthorityView().Revision == before.Revision + 1, "Implemented setting acknowledgement advances revision " + key);
    var persisted = new XElement("EnhancedAutopilot");
    Mod.Settings.Options.WriteTo(persisted);
    Check(OperatorOptions.Load(persisted) == Mod.Settings.Options, "Implemented authoritative state persists " + key);
}
OperatorControl.ResetAuthority();Mod.Settings.Options=defaults;
Check(OperatorControl.ChangeAuthoritative(0,OptionKey.IceProtocol,(int)IceProtocol.ProactiveClearance),"Authority accepts full-speed ice protocol");
Check(OperatorControl.ChangeAuthoritative(1,OptionKey.Profile,(int)FlightProfile.Silent),"Authority switches to silent without erasing protocol");
var beforeSilent=OperatorControl.GetAuthorityView();
Check(!beforeSilent.Options.ClearMissionIce && beforeSilent.Options.MissionIce==MissionIceMode.ClearPath &&
    !OperatorControl.ChangeAuthoritative(beforeSilent.Revision,OptionKey.MissionIce,(int)MissionIceMode.ApproachOnly)
    && OperatorControl.GetAuthorityView()==beforeSilent,"Silent authority retains and locks the mission choice");
foreach(var protocol in Enum.GetValues<IceProtocol>())
    Check(!OperatorControl.ChangeAuthoritative(beforeSilent.Revision,OptionKey.IceProtocol,(int)protocol) && OperatorControl.GetAuthorityView()==beforeSilent,"Silent authority rejects even idempotent protocol edit "+protocol);
Check(OperatorControl.ChangeAuthoritative(beforeSilent.Revision,OptionKey.Profile,(int)FlightProfile.Cruise) && Mod.Settings.Options.IceProtocol==IceProtocol.ProactiveClearance,"Leaving silent restores retained protocol");
Check(OperatorControl.ChangeAuthoritative(OperatorControl.GetAuthorityView().Revision,OptionKey.IceProtocol,(int)IceProtocol.ClearRoute),"Cruise protocol becomes editable again");
Check(Mod.Settings.Options.ClearMissionIce && OperatorControl.ChangeAuthoritative(OperatorControl.GetAuthorityView().Revision,
    OptionKey.MissionIce,(int)MissionIceMode.ApproachOnly),"Cruise restores the preference and accepts changes");
Check(OperatorControl.ChangeAuthoritative(OperatorControl.GetAuthorityView().Revision,OptionKey.Profile,(int)FlightProfile.Silent) &&
    OperatorControl.ChangeAuthoritative(OperatorControl.GetAuthorityView().Revision,OptionKey.Profile,(int)FlightProfile.Full) &&
    !Mod.Settings.Options.ClearMissionIce && Mod.Settings.Options.MissionIce==MissionIceMode.ApproachOnly,
    "An explicit approach-only choice also survives silent running");
foreach (var (screen,parent) in new[] {
    (TerminalScreen.System,TerminalScreen.Home), (TerminalScreen.Color,TerminalScreen.InterfaceSettings),
    (TerminalScreen.ControlMode,TerminalScreen.Home),
    (TerminalScreen.InterfaceSettings,TerminalScreen.System),
    (TerminalScreen.IceProtocols,TerminalScreen.Navigation), (TerminalScreen.Navigation,TerminalScreen.System),
    (TerminalScreen.EmergencyNavigation,TerminalScreen.System),
    (TerminalScreen.SpeedMode,TerminalScreen.Navigation), (TerminalScreen.SilentWarning,TerminalScreen.SpeedMode), (TerminalScreen.Operations,TerminalScreen.System),
    (TerminalScreen.ControlAnalysis,TerminalScreen.System), (TerminalScreen.ControlAnalysisDetails,TerminalScreen.ControlAnalysis),
    (TerminalScreen.JournalVoyage,TerminalScreen.Journal), (TerminalScreen.Journal,TerminalScreen.Home),
    (TerminalScreen.Order,TerminalScreen.Operations), (TerminalScreen.Resumption,TerminalScreen.Operations),
    (TerminalScreen.Failure,TerminalScreen.Operations), (TerminalScreen.Approach,TerminalScreen.Navigation),
    (TerminalScreen.MissionIce,TerminalScreen.Navigation),
    (TerminalScreen.Missions,TerminalScreen.Home) })
    Check(TerminalScreens.Parent(screen)==parent,"Back follows approved hierarchy: "+screen);
foreach (var profile in new[]{FlightProfile.Silent,FlightProfile.Cruise,FlightProfile.Full})
{
    var iceMenuView=new OperatorView(new OperatorOptions(Profile:profile),1);
    Check(iceMenuView.SupportsDescentSettings && TerminalScreens.DescentBlockReason(iceMenuView)==null,
        "Emergency navigation is available for "+profile);
    var legacy=iceMenuView with {SupportsDescentSettings=false};
    Check(TerminalScreens.DescentBlockReason(legacy)=="DescentUnsupported","Older servers disable emergency navigation");
    foreach(var key in new[]{OptionKey.DescentResponse,OptionKey.LandingPolicy})
        Check(TerminalScreens.ChangeBlockReason(iceMenuView,iceMenuView,OptionRequestStatus.None,key)==null &&
            TerminalScreens.ChangeBlockReason(iceMenuView,legacy,OptionRequestStatus.None,key)=="DescentUnsupported" &&
            TerminalScreens.ChangeBlockReason(legacy,legacy,OptionRequestStatus.None,key)=="DescentUnsupported" &&
            TerminalScreens.ChangeBlockReason(iceMenuView,iceMenuView,OptionRequestStatus.Pending,key)=="Pending",
            "An emergency option requires synchronized settings and current server support: "+key);
    Check(TerminalScreens.MissionIceBlockReason(iceMenuView)==(profile==FlightProfile.Silent?"MissionIceSilent":null),
        "Mission ice page availability for "+profile);
    Check(TerminalScreens.MissionIceBlockReason(iceMenuView with { SupportsMissionIce=false })=="MissionIceUnsupported",
        "Legacy servers do not expose a mission ice action");
}
Check(TerminalScreens.MissionIceBlockReason(null)=="Unavailable","No mission ice edits before synchronization");
Check(TerminalScreens.DescentBlockReason(null)=="Unavailable","No emergency settings edits before synchronization");
foreach (var screen in Enum.GetValues<TerminalScreen>())
{
    var current=screen;
    for(int i=0;i<5 && current!=TerminalScreen.Home;i++) current=TerminalScreens.Parent(current);
    Check(current==TerminalScreen.Home,"No navigation cycle from "+screen);
}
var pendingRequest=new OperatorPending();
Check(pendingRequest.Begin(11,0) && pendingRequest.Status(0)==OptionRequestStatus.Pending,"Request waits for acknowledgement");
Check(!pendingRequest.Complete(10,true,0.2) && pendingRequest.Status(.2)==OptionRequestStatus.Pending,"Old reply cannot confirm new selection");
Check(!pendingRequest.Begin(12,.3),"Rapid A-B-A cannot replace in-flight selection");
Check(pendingRequest.Complete(11,false,.4) && pendingRequest.Status(.4)==OptionRequestStatus.Rejected,"Rejection ends pending without success");
Check(pendingRequest.Begin(12,.5) && !pendingRequest.Complete(11,true,.6),"Retry ignores late old acceptance");
Check(pendingRequest.Status(4)==OptionRequestStatus.Rejected && !pendingRequest.Complete(12,true,4.1),"Timeout terminates pending and rejects late acceptance");
Check(pendingRequest.Begin(13,5) && pendingRequest.Complete(13,true,5.1) && pendingRequest.Status(5.1)==OptionRequestStatus.Accepted,"Exact acknowledgement confirms only its own request");
foreach (var (language, crew, countdown, defense, delay) in new[] {
    ("russian", "ОЖИДАНИЕ ВОЗВРАЩЕНИЯ ЭКИПАЖА (3)", "ОТПЛЫТИЕ ЧЕРЕЗ 10 С", "ВРЕМЕННАЯ ОБОРОНА: ТИХИЙ ХОД ПРИОСТАНОВЛЕН", "ЗАДЕРЖКА ОТПЛЫТИЯ (СЕКУНД)"),
    ("english", "AWAITING CREW RETURN (3)", "DEPARTURE IN 10 S", "TEMPORARY DEFENSE: SILENT RUNNING SUSPENDED", "DEPARTURE DELAY (SECONDS)"),
    ("simplified chinese", "等待船员返回（3）", "10 秒后启航", "临时防御：静默航行已暂停", "启航延时（秒）") })
{
    Barotrauma.GameSettings.CurrentConfig.Language.Value = language;
    Check(TerminalText.State("Ожидание возвращения экипажа (3)") == crew, language + " actual crew counter localized");
    Check(TerminalText.State("Отплытие через 10 с") == countdown, language + " actual departure countdown localized");
    Check(TerminalText.State("Временная оборона: тихий ход приостановлен") == defense, language + " temporary silent defense localized");
    Check(TerminalText.Get("Delay") == delay, language + " departure units precede editor");
    Check(TerminalText.State("Ожидание возвращения экипажа (unknown)") == "ОЖИДАНИЕ ВОЗВРАЩЕНИЯ ЭКИПАЖА (UNKNOWN)", language + " malformed count never invented");
}
foreach (var (language, attempt, failure, holding, airlock, status, ice) in new[] {
    ("russian", "ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА 1/5)", "ПОИСК ТОЧКИ СБЛИЖЕНИЯ (НЕУДАЧА)", "УДЕРЖАНИЕ (ОЖИДАЕТСЯ РАБОТА ЭКИПАЖА)", "ПОДБОР ПОЗИЦИИ ПО ВЫХОДУ ШЛЮЗА", "СТАТУС", "РАЗРЕШИТЬ ОГОНЬ ПО ЛЬДУ"),
    ("english", "SEARCHING APPROACH POINT (ATTEMPT 1/5)", "SEARCHING APPROACH POINT (FAILED)", "HOLDING (AWAITING CREW ACTION)", "POSITIONING BY AIRLOCK EXIT", "STATUS", "AUTHORIZE FIRE AT ICE"),
    ("simplified chinese", "搜索接近点 (尝试 1/5)", "搜索接近点 (失败)", "保持位置 (等待船员作业)", "按气闸出口选择位置", "状态", "授权向冰块开火") })
{
    Barotrauma.GameSettings.CurrentConfig.Language.Value = language;
    Check(TerminalText.State("ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА 1/5)") == attempt, language + " real server approach attempt localized");
    Check(TerminalText.State("ПОИСК ТОЧКИ СБЛИЖЕНИЯ (НЕУДАЧА)") == failure, language + " approach failure localized");
    Check(TerminalText.State("УДЕРЖАНИЕ (ОЖИДАЕТСЯ РАБОТА ЭКИПАЖА)") == holding, language + " hold reason localized");
    Check(TerminalText.State("ПОДБОР ПОЗИЦИИ ПО ВЫХОДУ ШЛЮЗА") == airlock, language + " airlock positioning localized");
    Check(TerminalText.Get("SystemState") == status, language + " concise status label");
    Check(TerminalText.Get("AllowIceFire") == ice, language + " explicit ice authorization localized");
    Check(TerminalText.State("ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА 9/5)").EndsWith("(ПОПЫТКА 9/5)"), language + " invalid attempt counter never invented");
    Check(TerminalText.State("ОТПЛЫТИЕ ЧЕРЕЗ 10 С") == TerminalText.State("Отплытие через 10 с"), language + " canonical server countdown matches legacy sentence case");
}
foreach (var (source, en, zh) in new[] {
    ("УДЕРЖАНИЕ (ВЫБЕРИТЕ ЗАДАНИЕ)", "HOLDING (SELECT A MISSION)", "保持位置 (请选择任务)"),
    ("УДЕРЖАНИЕ (НЕТ БЕЗОПАСНОГО МАРШРУТА)", "HOLDING (NO SAFE ROUTE)", "保持位置 (无安全航线)"),
    ("УДЕРЖАНИЕ (ОЖИДАНИЕ КОМАНДЫ)", "HOLDING (AWAITING COMMAND)", "保持位置 (等待指令)"),
    ("УДЕРЖАНИЕ (ОЖИДАНИЕ ПОДТВЕРЖДЕНИЯ ОПЕРАТОРА)", "HOLDING (AWAITING OPERATOR CONFIRMATION)", "保持位置 (等待操作员确认)"),
    ("УДЕРЖАНИЕ (ПУНКТ НАЗНАЧЕНИЯ ДОСТИГНУТ)", "HOLDING (DESTINATION REACHED)", "保持位置 (已到达目的地)"),
    ("УДЕРЖАНИЕ (СТЫКОВКА ВЫПОЛНЕНА)", "HOLDING (DOCKING COMPLETE)", "保持位置 (对接完成)"),
    ("УДЕРЖАНИЕ (НЕТ ПИТАНИЯ ТЕРМИНАЛА)", "HOLDING (TERMINAL HAS NO POWER)", "保持位置 (终端未供电)"),
    ("УДЕРЖАНИЕ (УПРАВЛЕНИЕ ЗАБЛОКИРОВАНО)", "HOLDING (CONTROLS LOCKED)", "保持位置 (控制已锁定)"),
    ("БОЕВОЙ МАНЁВР (УГРОЗА ОБНАРУЖЕНА)", "COMBAT MANEUVER (THREAT DETECTED)", "战斗机动 (已发现威胁)"),
    ("ТОРМОЖЕНИЕ (ПРЕПЯТСТВИЕ НА КУРСЕ)", "BRAKING (OBSTACLE ON COURSE)", "减速 (航线上有障碍)"),
    ("ПОДГОТОВКА МАРШРУТА", "PREPARING ROUTE", "正在规划航线"),
    ("СЛЕДОВАНИЕ К СИГНАЛУ ЗАДАНИЯ", "PROCEED TO MISSION AREA", "前往任务执行区域"),
    ("СОВМЕЩЕНИЕ СТЫКОВОЧНЫХ ПОРТОВ", "ALIGNING DOCKING PORTS", "正在对准对接口"),
    ("ОЖИДАНИЕ (СИНХРОНИЗАЦИЯ)", "WAITING (SYNCHRONIZING)", "等待 (正在同步)"),
    ("УДЕРЖАНИЕ (НЕДОСТАТОЧНО НАВИГАЦИОННЫХ ДАННЫХ)", "HOLDING (INSUFFICIENT NAVIGATION DATA)", "保持位置 (导航数据不足)"),
    ("ПОИСК ТОЧКИ СБЛИЖЕНИЯ (ПОПЫТКА 1/5) (НЕУДАЧА)", "SEARCHING APPROACH POINT (ATTEMPT 1/5) (FAILED)", "搜索接近点 (尝试 1/5) (失败)"),
    ("УДЕРЖАНИЕ (ОЖИДАНИЕ ВОЗВРАЩЕНИЯ ЭКИПАЖА: 3)", "HOLDING (AWAITING CREW RETURN: 3)", "保持位置 (等待船员返回：3)"),
    ("ОТПЛЫТИЕ (ОТСЧЕТ: 10 С)", "DEPARTURE (COUNTDOWN: 10 S)", "启航 (倒计时：10 秒)"),
    ("МАНЁВР (ОБХОД ПОДВИЖНОГО ЛЬДА)", "MANEUVER (BYPASSING MOVING ICE)", "机动 (绕过移动冰块)"),
    ("УДЕРЖАНИЕ (ОЖИДАНИЕ БЕЗОПАСНОГО ПРОХОДА ЛЬДА)", "HOLDING (WAITING FOR ICE TO CLEAR)", "保持位置 (等待冰块安全通过)"),
    ("ТОРМОЖЕНИЕ (ОПАСНОЕ СБЛИЖЕНИЕ СО ЛЬДОМ)", "BRAKING (DANGEROUS ICE PROXIMITY)", "减速 (危险冰块接近)"),
    ("УДЕРЖАНИЕ (ТРЕБУЕТСЯ РАЗРЕШЕНИЕ НА ОГОНЬ ПО ЛЬДУ)", "HOLDING (ICE FIRE AUTHORIZATION REQUIRED)", "保持位置 (需要授权向冰块开火)"),
    ("УДЕРЖАНИЕ (УНИЧТОЖЕНИЕ РАЗРЕШЁННОЙ ЛЕДЯНОЙ ГЛЫБЫ)", "HOLDING (DESTROYING AUTHORIZED ICE BLOCK)", "保持位置 (正在摧毁获准攻击的冰块)"),
    ("УДЕРЖАНИЕ (ЛЕДОВАЯ ОБСТАНОВКА ТРЕБУЕТ УПРАВЛЕНИЯ ОПЕРАТОРА)", "HOLDING (ICE CONDITIONS REQUIRE OPERATOR CONTROL)", "保持位置 (冰况需要操作员控制)") })
{
    foreach (var (language, expected) in new[] { ("russian", source=="СЛЕДОВАНИЕ К СИГНАЛУ ЗАДАНИЯ"?"СЛЕДОВАНИЕ К РАЙОНУ ВЫПОЛНЕНИЯ ЗАДАНИЯ":source), ("english", en), ("simplified chinese", zh) })
    {
        Barotrauma.GameSettings.CurrentConfig.Language.Value = language;
        Check(TerminalText.State(source) == expected, language + " canonical source status " + source);
    }
}
foreach (var (key, en, zh) in new[] { ("SelectMode", "SELECT MODE", "选择模式"),
    ("FollowOutpost", "NONSTOP TRANSIT", "不间断航行"), ("FollowMission", "FOLLOW ROUTE", "沿航线航行"),
    ("VisitStop","GO TO A WAYPOINT","前往指定地点"),("ControlMode","NAVIGATION MODE","导航模式") })
{
    Barotrauma.GameSettings.CurrentConfig.Language.Value = "english";
    Check(TerminalText.Get(key) == en, "Control mode caption English " + key);
    Barotrauma.GameSettings.CurrentConfig.Language.Value = "simplified chinese";
    Check(TerminalText.Get(key) == zh, "Control mode caption Chinese " + key);
}
foreach (var (source, en, zh) in new[] {
    ("РАСЧЁТ", "CALCULATING", "正在计算"), ("ПРОЛОЖЕН", "PLOTTED", "航线已规划"),
    ("ПЕРЕРАСЧЁТ", "RECALCULATING", "重新计算"), ("ПОИСК ОБХОДА", "SEARCHING DETOUR", "搜索绕行路线"),
    ("ПРОХОД НЕ НАЙДЕН", "NO PASSAGE FOUND", "未找到通道"),
    ("ПОДХОД К СТЫКОВОЧНОМУ ПОРТУ", "APPROACHING DOCKING PORT", "正在接近对接口"),
    ("КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА", "FINAL POINT REACHED", "已到达终点"), ("НЕ ЗАДАН", "NOT SET", "未设置"),
    ("ОБХОД КОРПУСА АВАНПОСТА", "BYPASSING OUTPOST HULL", "绕过前哨站船体"),
    ("УДЕРЖАНИЕ (ПРОХОД К ПОРТУ НЕ НАЙДЕН)", "HOLDING (NO PASSAGE TO PORT FOUND)", "保持位置 (未找到通往对接口的通道)") })
{
    foreach (var (language, expected) in new[] { ("russian", source=="СЛЕДОВАНИЕ К СИГНАЛУ ЗАДАНИЯ"?"СЛЕДОВАНИЕ К РАЙОНУ ВЫПОЛНЕНИЯ ЗАДАНИЯ":source), ("english", en), ("simplified chinese", zh) })
    {
        Barotrauma.GameSettings.CurrentConfig.Language.Value = language;
        Check(TerminalText.State(source) == expected, language + " actual shared route state " + source);
    }
}
Check(defaults.Docking==DockingMode.Manual && defaults.DockingDelay==10,"old configurations retain manual docking and a separate 10-second delay");
var dockOptions=defaults with{Docking=DockingMode.Delayed,DockingDelay=23};
var dockXml=new XElement("Settings");dockOptions.WriteTo(dockXml);
Check(OperatorOptions.Load(dockXml)==dockOptions,"docking settings persist independently of departure delay");
Check(!defaults.TryChange(OptionKey.Docking,3,out _) && !defaults.TryChange(OptionKey.DockingDelay,0,out _),"invalid docking mode and zero delay rejected");
Check(TerminalScreens.Parent(TerminalScreen.Docking)==TerminalScreen.System,"docking settings return to system page");
var clock=new AutoDockingClock();
Check(!clock.Update(DockingMode.Delayed,1,7,true,.5f,false) && clock.Remaining<0,
    "A forecast veto alone cannot start a clock");
Check(!clock.Update(DockingMode.Delayed,1,7,true,.5f) &&
      !clock.Update(DockingMode.Delayed,1,7,true,.5f,false) &&
      !clock.Update(DockingMode.Delayed,1,7,true,.5f,false) && clock.Remaining==0,
    "Continuous physical capture preserves the timer but cannot couple through a veto");
Check(clock.Update(DockingMode.Delayed,1,7,true,.2f) && !clock.Update(DockingMode.Delayed,1,7,true,.2f),
    "First clear recheck after expiry issues one command");
Check(!clock.Update(DockingMode.Immediate,1,7,true,.2f,false),"Forecast veto blocks immediate docking too");
clock.Reset();
for(int n=0;n<100;n++)Check(!clock.Update(DockingMode.Manual,10,1,true,.2f),"manual never couples automatically");
Check(!clock.Update(DockingMode.Delayed,10,1,true,.2f) && clock.Remaining==10,"timer begins with full interval only when ready");
for(int n=0;n<49;n++)Check(!clock.Update(DockingMode.Delayed,10,1,true,.2f),"no early docking");
Check(clock.Update(DockingMode.Delayed,10,1,true,.2f),"automatic coupling at complete interval");
Check(!clock.Update(DockingMode.Delayed,10,1,true,.2f),"coupling is one-shot while readiness continues");
clock.Reset();clock.Update(DockingMode.Delayed,10,1,true,.2f);
for(int n=0;n<25;n++)clock.Update(DockingMode.Delayed,10,1,true,.2f);
Check(!clock.Update(DockingMode.Delayed,10,1,false,.2f) && clock.Remaining==-1,"lost port readiness resets countdown");
clock.Update(DockingMode.Delayed,10,1,true,.2f);
Check(clock.Remaining==10,"regained readiness restarts full delay");
clock.Update(DockingMode.Delayed,10,2,true,.2f);
Check(clock.Remaining==10,"different port pair cannot inherit elapsed countdown");
clock.Update(DockingMode.Delayed,20,2,true,.2f);
Check(clock.Remaining==20,"changed timer resets countdown");
Check(!clock.Update(DockingMode.Delayed,20,2,true,1) && clock.Remaining==-1,"large update gap invalidates readiness");
Check(clock.Update(DockingMode.Immediate,10,2,true,.2f),"immediate mode couples on first verified ready sample");
Check(!clock.Update(DockingMode.Immediate,10,2,true,.2f),"immediate never toggles connected ports twice");
foreach(var language in new[]{"ru","en","zh"})
    Check(!LegacyTerminalMessage.Parse("УДЕРЖАНИЕ (СТЫКОВКА ЧЕРЕЗ 10 СЕКУНД)").Render(language).Contains("DockingCountdown"),"docking countdown renders translated status "+language);
Barotrauma.GameSettings.CurrentConfig.Language.Value="russian";
TerminalText.Initialize();
var mono=Barotrauma.GUIStyle.MonospacedFont;
var general=Barotrauma.GUIStyle.Font;
Check(ReferenceEquals(TerminalText.Font,mono),"Complete real-glyph contract preserves monospaced terminal font");
int glyphCalls=mono.Native.face.Calls+general.Native.face.Calls;
for(int n=0;n<100;n++)Check(ReferenceEquals(TerminalText.Font,mono),"Cached font selection stable "+n);
Check(mono.Native.face.Calls+general.Native.face.Calls==glyphCalls,"Repeated font reads do not rescan glyphs");
mono.Native=new();mono.Native.face.Missing.Add('Ё');
Check(ReferenceEquals(TerminalText.Font,general),"Native font replacement missing Cyrillic selects native general fallback");
Check(general.Native.face.Calls>0,"Fallback is checked for actual glyphs too");
general.Native=new();general.Native.face.Missing.Add('Ё');
Check(ReferenceEquals(TerminalText.Font,general),"Both incomplete fonts deterministically retain native general font");
glyphCalls=mono.Native.face.Calls+general.Native.face.Calls;
_ = TerminalText.Font;
Check(mono.Native.face.Calls+general.Native.face.Calls==glyphCalls,"Unusable fallback does not trigger repeated scans");
Barotrauma.GameSettings.CurrentConfig.Language.Value="english";
Check(ReferenceEquals(TerminalText.Font,mono),"Language change revalidates the required alphabet");
mono.Native=new();general.Native=new();
Barotrauma.GameSettings.CurrentConfig.Language.Value="russian";
mono.Native.DynamicLoading=false;
Check(ReferenceEquals(TerminalText.Font,general),"Static atlas without translated glyphs selects general font even when FreeType supports them");
mono.Native=new();
Check(ReferenceEquals(TerminalText.Font,mono),"Dynamic font may load missing atlas entries on demand");
Barotrauma.GameSettings.CurrentConfig.Language.Value="simplified chinese";
Check(ReferenceEquals(TerminalText.Font,general),"Chinese retains native general font policy");
Console.WriteLine($"Operator options/screens: {passed}/{passed} checks passed (pure settings and authority; game/network stubs).");
