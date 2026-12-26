namespace EnhancedAutopilot.Prototype;

// Facts describe the actual planner/controller, independently of destination names,
// localized movement messages and operator acknowledgement state.
internal readonly record struct RouteFacts(
    bool Selected=false,bool DestinationKnown=false,bool DockedAtDestination=false,bool EndpointReached=false,
    bool DockApproach=false,bool DockTransit=false,bool DockBlocked=false,
    bool InitialCalculation=false,bool Recalculation=false,bool BypassSearch=false,
    bool SearchUnavailable=false,bool PathKnown=false,bool PathUsable=false,bool SearchBudgetLimited=false,
    bool IceOnApproach=false,bool IceOnSwim=false,bool ConditionalIce=false);

internal static class RouteStatus
{
    internal const string IcePassage="ЛЁД НА ПУТИ";

    internal static string Resolve(RouteFacts facts)
    {
        if(facts.DockedAtDestination)return "КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА";
        if(!facts.Selected||!facts.DestinationKnown)return "НЕ ЗАДАН";
        if(facts.SearchBudgetLimited)return "ПРЕДЕЛ РАСЧЁТА МАРШРУТА";
        if(facts.DockBlocked||facts.SearchUnavailable)return "ПРОХОД НЕ НАЙДЕН";
        if(!facts.DockTransit && !facts.DockApproach && !facts.InitialCalculation && !facts.Recalculation)
        {
            if(facts.IceOnSwim)return "ПОМЕХА — ЛЁД НА ПУТИ ВОДОЛАЗА";
            if(facts.IceOnApproach)return "ПОМЕХА — ЛЁД НА ПОДХОДЕ К ЦЕЛИ";
        }
        if(facts.EndpointReached)return "КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА";
        if(facts.DockTransit||facts.BypassSearch)return "ПОИСК ОБХОДА";
        if(facts.DockApproach)return "ПОДХОД К СТЫКОВОЧНОМУ ПОРТУ";
        if(facts.Recalculation)return "ПЕРЕРАСЧЁТ";
        if(facts.InitialCalculation)return "РАСЧЁТ";
        if(facts.ConditionalIce)return IcePassage;
        if(facts.PathKnown)return facts.PathUsable?"ПРОЛОЖЕН":"ПРОХОД НЕ НАЙДЕН";
        return "НЕ ЗАДАН";
    }
}
