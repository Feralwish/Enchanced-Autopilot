# Enhanced Autopilot 3.0.0

## Русский

**Для работы Enhanced Autopilot больше не требуется LuaCsForBarotrauma.**
БАСУ теперь использует встроенную систему плагинов Barotrauma. Если LuaCs нужен для других модов, его можно оставить включённым.

**При переходе с версии 2.x**
- При первом запуске БАСУ автоматически скопирует настройки, калибровки подлодок, бортовые журналы, параметры рейсов и пользовательские переводы в новый профиль. Старый профиль останется без изменений.
- Для совместной игры обновите мод на сервере и у всех игроков. Если игра запросит разрешение на выполнение кода мода, подтвердите его.

### Навигация и стыковка

**Изменения**
- Улучшен подход к конечному аванпосту. Если путь к стыковочному порту свободен и подлодке хватает места для манёвра, БАСУ начинает сближение без лишнего торможения у последней точки маршрута.
- Улучшен выбор запасной пары стыковочных портов, если подход к выбранному порту перекрыт неподвижным препятствием.

**Исправления**
- Исправлены случаи, когда БАСУ пыталась вернуться к уже пройденной точке маршрута.

### Расчистка льда

**Изменения**
- После передачи цели ботам-стрелкам БАСУ отслеживает выстрелы и урон, нанесённый льду.
- Если стрелки не открыли огонь за 10 секунд или за 10 секунд стрельбы лёд не получил урона, БАСУ повторно оценивает возможность расчистки и обхода препятствия.

### Сетевая игра и совместимость

**Исправления**
- Исправлены случаи потери подтверждения команды при переходе на следующий уровень.
- Исправлено отображение устаревших данных после ремонта навигационного терминала. БАСУ теперь различает поломку терминала и потерю связи с сервером.
- Исправлены ошибки восстановления личных настроек и обновления бортового журнала после выхода с сервера.
- Исправлен возврат ручного управления при отключении интеграции с Tactical Sonar.

### Производительность и диагностика

**Изменения**
- Снижена нагрузка при первом расчёте маршрута. Сокращено количество повторных расчётов рельефа и препятствий.
- В отчёт об ошибке добавлены причины торможения и передачи управления, а также данные о работе стрелков, питании орудий, наличии заряженного боеприпаса и доступности цели.

### Для разработчиков модов

**Добавлено**
- API для создания дополнений к Enhanced Autopilot. Дополнения могут получать данные о работе БАСУ, регистрировать собственные режимы, задавать точку назначения или удержание позиции, назначать приоритет задач и отменять их.
- Команды оператора и аварийная навигация имеют приоритет над задачами дополнений.

## English

**Enhanced Autopilot no longer requires LuaCsForBarotrauma.**
The mod now uses Barotrauma’s built-in plugin system. You can leave LuaCs enabled if other mods need it.

**Upgrading from 2.x**
- On first launch, Enhanced Autopilot automatically copies your settings, submarine calibrations, ship logs, voyage settings and custom translations to a new profile. Your old profile stays intact.
- For multiplayer, update the mod on the server and on every client. If the game asks for permission to run the mod’s code, allow it.

### Navigation and docking

**Changes**
- Improved the approach to the destination outpost. If the path to the docking port is clear and the submarine has room to maneuver, the autopilot begins its approach without unnecessary braking at the last waypoint.
- Improved the selection of an alternative pair of docking ports when a stationary obstacle blocks the approach to the selected port.

**Fixes**
- Fixed cases where the autopilot selected a waypoint it had already passed and tried to turn back.

### Ice clearance

**Changes**
- After assigning an ice target to bot gunners, the autopilot tracks shots fired and damage dealt to the ice.
- If the gunners do not open fire within 10 seconds, or if 10 seconds of firing deal no damage, the autopilot reassesses whether to clear the ice or go around it.

### Multiplayer and compatibility

**Fixes**
- Fixed cases where command confirmations were lost during level transitions.
- Fixed outdated information appearing after repairs to the navigation terminal. The autopilot now distinguishes a broken terminal from a lost server connection.
- Fixed issues with restoring personal settings and updating the ship’s log after leaving a server.
- Fixed the return to manual control when Tactical Sonar integration is disabled.

### Performance and diagnostics

**Changes**
- Reduced the load during the initial route calculation and cut down on repeated terrain and obstacle calculations.
- Bug reports now include the reasons for braking and control handovers, along with gunner activity, turret power, loaded ammunition and target availability.

### For mod developers

**Added**
- Added an API for Enhanced Autopilot add-ons. Add-ons can read the autopilot’s status, register custom modes, request navigation to a waypoint or position holding, set task priorities and cancel tasks.
- Operator commands and emergency navigation take priority over add-on tasks.

## 简体中文

**Enhanced Autopilot 不再依赖 LuaCsForBarotrauma。**
本模组现已改用 Barotrauma 内置的插件系统。如果其他模组仍需使用 LuaCs，可以继续启用它。

**从 2.x 版本升级**
- 首次启动时，自动驾驶系统会将原有设置、潜艇校准数据、航行日志、航程参数和自定义翻译自动复制到新配置中。旧配置保持不变。
- 多人游戏时，请确保服务器和所有玩家都已更新本模组。如果游戏提示需要授权运行模组代码，请选择允许。

### 导航与对接

**改动**
- 优化了接近终点前哨站时的操作。如果通往对接口的路径畅通且潜艇有足够的机动空间，自动驾驶系统会直接开始接近对接口，避免在最后一个航点进行不必要的减速。
- 当固定障碍物挡住通往所选对接口的路径时，优化了备用对接口的配对选择。

**修复**
- 修复了自动驾驶系统有时会试图返回已经驶过的航点的问题。

### 清除冰障

**改动**
- 向 AI 炮手指定需要清除的冰障后，自动驾驶系统会跟踪实际开火情况及冰障受到的伤害。
- 如果炮手在 10 秒内没有开火，或开火后连续 10 秒未对冰障造成伤害，自动驾驶系统会重新评估清除冰障和绕行的可行性。

### 多人游戏与兼容性

**修复**
- 修复了切换关卡时有时会丢失指令确认信息的问题。
- 修复了导航终端修好后仍显示过期数据的问题。自动驾驶系统现在可以区分终端故障和服务器连接中断。
- 修复了退出服务器后个人设置恢复异常及航行日志更新异常的问题。
- 修复了停用 Tactical Sonar 集成功能后无法正常恢复手动操控的问题。

### 性能与诊断

**改动**
- 降低了首次规划航线时的计算负担，减少了对地形和障碍物的重复计算。
- 错误报告中新增了减速和移交控制权的原因，以及炮手操作、炮塔供电、弹药装填和目标可用情况等信息。

### 面向模组开发者

**新增**
- 新增了用于开发 Enhanced Autopilot 扩展模组的 API。扩展模组可以读取自动驾驶系统的状态、注册自定义模式、请求前往指定航点或保持位置、设置任务优先级以及取消任务。
- 操作员指令和紧急导航的优先级高于扩展模组下达的任务。
