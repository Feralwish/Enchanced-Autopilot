namespace EnhancedAutopilot.Prototype;

// Protocol text contains navigation state only; mission instructions belong to the mission itself.
internal static class NavigationStatus
{
    internal const string WreckHold="УДЕРЖАНИЕ У ОБЛОМКОВ. ДАЛЬНЕЙШЕЕ СБЛИЖЕНИЕ ТОЛЬКО ВРУЧНУЮ";
    internal static string Format(string source)
    {
        const string crew="Ожидание возвращения экипажа (";
        const string departure="Отплытие через ";
        if(source.StartsWith(crew,StringComparison.Ordinal) && source.EndsWith(')'))
            return "УДЕРЖАНИЕ (ОЖИДАНИЕ ВОЗВРАЩЕНИЯ ЭКИПАЖА: "+source[crew.Length..^1]+")";
        if(source.StartsWith(departure,StringComparison.Ordinal) && source.EndsWith(" с",StringComparison.Ordinal))
            return "ОТПЛЫТИЕ (ОТСЧЕТ: "+source[departure.Length..^2]+" С)";
        return source switch
    {
        "Удержание: выберите задание"=>"УДЕРЖАНИЕ (ВЫБЕРИТЕ ЗАДАНИЕ)",
        "Удержание: нет безопасного маршрута"=>"УДЕРЖАНИЕ (НЕТ БЕЗОПАСНОГО МАРШРУТА)",
        "Удержание: требуется ввод оператора"=>"УДЕРЖАНИЕ (ТРЕБУЕТСЯ ВВОД ОПЕРАТОРА)",
        "Удержание у сигнала задания"=>"УДЕРЖАНИЕ (ОЖИДАЕТСЯ РАБОТА ЭКИПАЖА)",
        "Удержание позиции"=>"УДЕРЖАНИЕ (ОЖИДАНИЕ КОМАНДЫ)",
        "Боевой манёвр"=>"БОЕВОЙ МАНЁВР",
        "Следование к сигналу"=>"СЛЕДОВАНИЕ К СИГНАЛУ ЗАДАНИЯ",
        "Торможение перед препятствием"=>"ТОРМОЖЕНИЕ (ПРЕПЯТСТВИЕ НА КУРСЕ)",
        "Подготовка маршрута"=>"ПОДГОТОВКА МАРШРУТА",
        "Продолжение маршрута"=>"ПРОДОЛЖЕНИЕ МАРШРУТА",
        _=>source.ToUpperInvariant()
        };
    }
}
