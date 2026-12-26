# Enhanced Autopilot · API v1

Независимый C#-плагин может наблюдать за раундом, читать состояние БАСУ, регистрировать режимы и предлагать временные навигационные задачи. БАСУ проверяет каждую задачу на стороне симуляции. Для сборки дополнения достаточно типов .NET, ссылку на DLL мода добавлять не нужно.

## Подключение

Вызови `Attach` в игровом потоке после загрузки модов. Если БАСУ ещё не готова, повтори при следующем событии загрузки или с ограниченной частотой. Не сканируй сборки на каждом кадре. Одна сторона игры использует свою сборку. Для клиента передай `false`, для выделенного сервера или серверной части хоста — `true`.

```csharp
#nullable enable
using System;

internal sealed class BasuLink : IDisposable
{
    private Action? detach;
    public Func<ushort, (ushort Helm, string Order, string Phase,
        bool Driving, bool DockReady, bool Waiting)?>? Read { get; private set; }
    public bool InRound { get; private set; }
    private Func<bool>? authority;
    private Func<Action,ushort,string,int,float,float,float,string>? request;
    private Func<Action,ushort,string>? cancel;
    public bool Authority => authority?.Invoke() == true;

    public bool Attach(bool server)
    {
        if (detach != null) return true;
        var name = server ? "EnhancedAutopilot.Server" : "EnhancedAutopilot.Client";
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != name) continue;
            var api = assembly.GetType("EnhancedAutopilot.Api.V1");
            if (api?.GetProperty("Ready")?.GetValue(null) is not true) continue;
            var connect = api.GetMethod("Connect")!
                .CreateDelegate<Func<int, string, Action<string>, Action?>>();
            var read = api.GetMethod("ReadVessel")!
                .CreateDelegate<Func<ushort, (ushort, string, string, bool, bool, bool)?>>();
            // Подставь постоянный уникальный идентификатор своего мода.
            detach = connect(1, "example.status", OnEvent);
            if (detach == null) return false;
            Read = read;
            authority = api.GetProperty("Authority")!.GetMethod!.CreateDelegate<Func<bool>>();
            InRound = api.GetProperty("InRound")!.GetValue(null) is true;
            // Старый поставщик v1 может поддерживать только чтение.
            if (Authority && api.GetMethod("RegisterMode") is {} registration)
            {
                var register = registration.CreateDelegate
                    <Func<Action,string,string,Func<ushort,bool>?,string>>();
                if (register(detach, "pause", "hold", null) == "accepted")
                {
                    request = api.GetMethod("Request")!.CreateDelegate
                        <Func<Action,ushort,string,int,float,float,float,string>>();
                    cancel = api.GetMethod("Cancel")!.CreateDelegate<Func<Action,ushort,string>>();
                }
            }
            return true;
        }
        return false;
    }

    public string Pause(ushort vessel) => detach == null || request == null
        ? "not-connected" : request(detach, vessel, "pause", 10, 5f, 0, 0);

    public string Resume(ushort vessel) => detach == null || cancel == null
        ? "not-connected" : cancel(detach, vessel);

    private void OnEvent(string name)
    {
        switch (name)
        {
            case "round-started": InRound = true; break;
            case "round-ended": InRound = false; break;
            case "offline": Dispose(); break;
        }
    }

    public void Dispose()
    {
        detach?.Invoke();
        detach = null;
        Read = null;
        authority = null;
        request = null;
        cancel = null;
        InRound = false;
    }
}
```

Держи экземпляр `BasuLink` в дополнении до вызова `Dispose()`. Если обработчик передан временно и возвращённое действие отключения потеряно, сборщик мусора вправе убрать подписку. При выгрузке освободи также сохранённые вне этого класса делегаты, объекты Type и Assembly. При `offline` старые ссылки больше не используй. После повторной загрузки выполни новое подключение.

## Гарантии и границы

- `Ready` истинно только у активной БАСУ на её игровом потоке. `Version` сообщает версию мода. Номер контракта задают имя типа V1 и первый параметр Connect.
- `Connect(1, id, callback)` принимает от 1 до 80 символов из набора A–Z, a–z, 0–9, точки, дефиса и подчёркивания. Регистр при поиске повторов игнорируется. При занятом имени, недоступном моде, неверных аргументах или другой версии метод возвращает null. Отключение можно вызвать повторно.
- События приходят синхронно в игровом потоке. Не блокируй его обработчиком. Исключение отключает только эту подписку. Подключение в середине раунда не повторяет событие старта. Начальное состояние доступно через `InRound`. При отключении плагина обработай `offline`, даже если `round-ended` не приходило.
- `ReadVessel(ushort id)` принимает ID подлодки текущего раунда. Данные доступны на стороне симуляции — в одиночной игре и на сервере. На сетевом клиенте, при отсутствии активного пульта или контекста и между раундами метод возвращает null. Не переноси ID из предыдущего раунда. Чтение не создаёт контекст, не запускает расчёты и не отправляет сетевой запрос.
- В снимке `Helm` — ID предмета действующего пульта. `Order` и `Phase` — технические имена, в новых версиях возможны дополнительные значения. `Driving` и `DockReady` учитывают свежесть данных и питание. `Waiting` сообщает о намеренном ожидании. Снимок не заменяет проверку возможности стыковки.
- Методы изменения состояния принимают первым аргументом тот же экземпляр `Action`, который вернул `Connect`. Храни его внутри своего плагина. Имя дополнения само по себе никаких полномочий не даёт. Любые изменения допускаются только в игровом потоке одиночной игры или сервера. Сетевой клиент не может отправить команду через этот API.

## Режимы и задачи

Все методы записи возвращают строку. `accepted` означает, что запрос принят. Для движения фактическое применение проверяй через `ReadTask`. У каждой лодки своя активная задача. Дополнение не переключает пульт из ручного режима и не получает прямого доступа к тяге.

| Метод | Действие |
|---|---|
| `RegisterMode(Action link, string name, string behavior, Func<ushort,bool>? condition)` | Добавляет именованный режим с базовым поведением `hold` или `waypoint`. До 32 имён на подключение, правила имени как у `Connect`. |
| `UnregisterMode(Action link, string name)` | Убирает режим и отзывает его задачи на всех лодках. |
| `Request(Action link, ushort vesselId, string name, int priority, float seconds, float x, float y)` | Назначает задачу или обновляет свою. Приоритет от 0 до 100, срок от 0,2 до 30 игровых секунд. |
| `Cancel(Action link, ushort vesselId)` | Отзывает только собственную задачу на этой лодке. |
| `SetAvailable(Action link, ushort vesselId, string feature, bool available, float seconds)` | Временно запрещает функцию при `false`. При `true` снимает только свой запрет и игнорирует срок. |

`hold` удерживает лодку в позиции, зафиксированной при первом запросе. Передай нули в `x` и `y`. `waypoint` принимает мировые координаты Barotrauma в единицах `WorldPosition` в границах уровня. Маршрут рассчитывает штатный планировщик БАСУ с учётом габаритов и препятствий. При достижении доступной позиции лодка удерживается до отзыва задачи или истечения срока. Стыковка у временной точки не выполняется. Достижимость точных координат не гарантируется.

Повтор своего запроса с прежней целью продлевает срок без нового расчёта пути. При смене цели маршрут пересчитывается. Для замены чужой задачи нужен строго больший приоритет. Очереди отложенных задач нет. После отмены или отключения поставщика БАСУ пересчитывает исходный маршрут оператора, если тот ещё активен.

Во время выполнения на обычном терминале и в Tactical Sonar отображаются тип временной задачи и цель в формате `идентификатор дополнения/имя режима`. Для `waypoint` расстояние и время рассчитываются до временной цели. Для `hold` и после прибытия к доступной позиции время не показывается. После отзыва задачи индикатор снова относится к ранее выбранному маршруту.

Запросы возможны только при действующем переходе с фазой `Transit`. Действия оператора, ожидание экипажа, манёвры защиты, стыковка, калибровка и аварийная навигация имеют приоритет. Смена пульта, команды оператора, сброс навигации и потеря управления отзывают временные задачи. При смене раунда задачи и запреты очищаются. Регистрация режимов живёт до отключения подписки.

Необязательное условие получает ID лодки при запросе и повторно при активной задаче примерно каждые 0,2 игровых секунды. Оно должно быстро вернуть `bool`. Не запускай ввод-вывод и не меняй игру в этом обработчике. Для чтения можно вызвать `ReadVessel` и `ReadSystems`. Вложенные команды отклоняются. При `false` задача прекращается. Исключение отключает только допустившего его поставщика.

Доступны флаги `hold`, `waypoint` и `auto-docking`. Первые два ограничивают только запросы дополнений. Последний временно оставляет оператору ручную стыковку и сразу сбрасывает таймер автоматической. Срок запрета от 0,2 до 30 игровых секунд. Запреты действуют на конкретную лодку и сохраняются при пересчёте маршрута. Они снимаются владельцем, после отключения поставщика, при истечении срока или завершении раунда. Пока действует хотя бы один запрет, функция недоступна. Настройки оператора сохраняются. Снятие запрета не включает функцию, если её выключил игрок.

## Наблюдение и причины отказа

- `ReadTask(ushort vesselId)` возвращает `(string Plugin, string Mode, string Behavior, int Priority, float Remaining, bool Applied)?`. Время указано в игровых секундах. `Applied` означает передачу задачи в расчёт навигации, без обещания прибытия. При отсутствии актуальной задачи возвращается `null`.
- `ReadSystems(ushort vesselId)` возвращает `(string Profile, string Sonar, string Maneuver, string Planner, bool ClearanceAllowed, bool DockingInProgress, bool AutoDockingEnabled)?`. Пустой `Planner` означает отсутствие последнего решения. Разрешение расчистки и успешное разрушение препятствия фиксируются отдельно. При отсутствии свежего состояния возвращается `null`.
- Состояние подключения и ввода — `not-ready`, `not-authority`, `disconnected`, `in-condition`, `invalid-mode`, `duplicate-mode`, `mode-limit`, `unknown-mode`, `unknown-feature`, `feature-limit`, `invalid-request`, `outside-level`.
- Ограничения навигации — `no-vessel`, `stale`, `operator-control`, `control-unavailable`, `emergency`, `not-transiting`, `docking`, `defending`, `arrived`.
- Условия и конфликты — `disabled`, `condition-false`, `condition-error`, `lower-priority`, `no-request`, `not-owner`.

[Подключение](../src/Plugin/Api/V1.cs) · [Запросы](../src/Plugin/Api/Requests.cs)
