namespace EnhancedAutopilot.Prototype;

// Facts and precedence are independent of the native UI and its current language.
internal readonly record struct MotionFacts(
    bool Choosing=false,bool Mission=false,string MissionMotion="",
    bool Docked=false,bool DockApproach=false,bool DockBlocked=false,bool DockTransit=false,bool DockReady=false,
    bool Holding=false,bool Selected=false,bool Battle=false,bool Bypass=false,bool NativeHold=false,
    bool OperatorWaiting=false,bool SilentBattle=false,string SilentMotion="",string IceMotion="",
    bool Powered=true,bool Emergency=false,bool Disabled=false,string ControlProblem="",bool Planning=false,bool Braking=false,string SonarMotion="",
    bool OwnsNavigation=true,bool PassageStalled=false)
{
    public MotionFacts():this(Powered:true) { }
}

internal enum MotionKind
{
    SelectMission,Mission, Docked,DockBlocked,DockTransit,DockReady,DockAlign,Destination,
    Battle,Bypass,Route,NativeHold,Manual,OperatorWaiting,SilentBattle,Silent,Ice,NoPower,Emergency,Disabled,ControlProblem,Planning,Braking,Sonar,
    PassageStalled
}
internal readonly record struct MotionStatus(MotionKind Kind,string Detail="")
{
    internal static MotionStatus Resolve(MotionFacts f)
    {
        // Keep the established override order explicit. Safety outranks presentation state.
        if(!f.Powered)return new(MotionKind.NoPower);
        if(f.Emergency)return new(MotionKind.Emergency);
        if(f.Disabled)return new(MotionKind.Disabled);
        // A stored alignment or arrival anchor survives a brownout. It describes
        // the driving post only, never manual control or native position hold.
        if(!f.Selected)return new(f.NativeHold?MotionKind.NativeHold:MotionKind.Manual);
        if(!string.IsNullOrEmpty(f.ControlProblem))return new(MotionKind.ControlProblem,f.ControlProblem);
        // A failed passage review supersedes routine ice and braking messages
        // only while this helm still owns the blocked transit.
        if(f.PassageStalled && f.OwnsNavigation && !f.Holding && !f.Docked && !f.DockApproach && !f.DockReady &&
            !f.Battle && !f.SilentBattle && string.IsNullOrEmpty(f.SilentMotion) && string.IsNullOrEmpty(f.SonarMotion) &&
            !f.OperatorWaiting && !f.Planning && !f.Choosing)
            return new(MotionKind.PassageStalled);
        if(!string.IsNullOrEmpty(f.IceMotion))return new(MotionKind.Ice,f.IceMotion);
        if(f.SilentBattle)return new(MotionKind.SilentBattle);
        if(!string.IsNullOrEmpty(f.SilentMotion))return new(MotionKind.Silent,f.SilentMotion);
        if(!string.IsNullOrEmpty(f.SonarMotion))return new(f.Battle?MotionKind.Battle:MotionKind.Sonar,f.SonarMotion);
        if(f.OperatorWaiting)return new(MotionKind.OperatorWaiting);
        if(f.Planning)return new(MotionKind.Planning);
        if(f.Choosing)return new(MotionKind.SelectMission);
        if(f.Braking && !f.Battle && !(f.OwnsNavigation && (f.Holding || f.DockApproach)))return new(MotionKind.Braking);
        if(f.Mission && !(f.OwnsNavigation && f.DockApproach))return new(MotionKind.Mission,f.MissionMotion);
        if(f.OwnsNavigation && f.Docked)return new(MotionKind.Docked);
        if(f.OwnsNavigation && f.DockApproach)return new(f.DockBlocked?MotionKind.DockBlocked:f.DockTransit?MotionKind.DockTransit:
            f.DockReady?MotionKind.DockReady:MotionKind.DockAlign);
        if(f.OwnsNavigation && f.Holding)return new(MotionKind.Destination);
        return new(f.Battle?MotionKind.Battle:f.Bypass?MotionKind.Bypass:MotionKind.Route);
    }
    // Preserve the v5 console wire format and RU aliases used by older clients.
    // Rendering/translations happen after this compatibility boundary.
    internal string ToProtocolText()=>Kind switch
    {
        MotionKind.SelectMission=>"УДЕРЖАНИЕ (ВЫБЕРИТЕ ЗАДАНИЕ)",
        MotionKind.Mission=>NavigationStatus.Format(Detail),
        MotionKind.Docked=>"УДЕРЖАНИЕ (СТЫКОВКА ВЫПОЛНЕНА)",
        MotionKind.DockBlocked=>"УДЕРЖАНИЕ (ПРОХОД К ПОРТУ НЕ НАЙДЕН)",
        MotionKind.DockTransit=>"ОБХОД КОРПУСА АВАНПОСТА",
        MotionKind.DockReady=>"УДЕРЖАНИЕ (ОЖИДАНИЕ СТЫКОВКИ)",
        MotionKind.DockAlign=>"СОВМЕЩЕНИЕ СТЫКОВОЧНЫХ ПОРТОВ",
        MotionKind.Destination=>"УДЕРЖАНИЕ (ПУНКТ НАЗНАЧЕНИЯ ДОСТИГНУТ)",
        MotionKind.Battle=>"БОЕВОЙ МАНЁВР",
        MotionKind.Bypass=>"ОБХОД ПРЕПЯТСТВИЯ",
        MotionKind.Route=>"СЛЕДОВАНИЕ ПО МАРШРУТУ",
        MotionKind.Planning=>"РАСЧЁТ МАРШРУТА",
        MotionKind.Braking=>"ТОРМОЖЕНИЕ (ПРЕПЯТСТВИЕ НА КУРСЕ)",
        MotionKind.NativeHold=>"УДЕРЖАНИЕ (ОЖИДАНИЕ КОМАНДЫ)",
        MotionKind.Manual=>"РУЧНОЕ УПРАВЛЕНИЕ",
        MotionKind.OperatorWaiting=>"УДЕРЖАНИЕ (ОЖИДАНИЕ ПОДТВЕРЖДЕНИЯ ОПЕРАТОРА)",
        MotionKind.PassageStalled=>"ТРЕБУЕТСЯ ВВОД ОПЕРАТОРА (ПРОХОД НЕ НАЙДЕН)",
        MotionKind.SilentBattle=>"БОЕВОЙ МАНЁВР (УГРОЗА ОБНАРУЖЕНА)",
        MotionKind.NoPower=>"УДЕРЖАНИЕ (НЕТ ПИТАНИЯ ТЕРМИНАЛА)",
        MotionKind.Emergency=>"УДЕРЖАНИЕ (АВАРИЙНАЯ ОСТАНОВКА)",
        MotionKind.Disabled=>"УДЕРЖАНИЕ (УПРАВЛЕНИЕ ЗАБЛОКИРОВАНО)",
        _=>Detail
    };
}
