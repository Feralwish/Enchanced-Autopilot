# Enhanced Autopilot

**[Download 3.0.0 · Скачать · 下载](https://github.com/Feralwish/Enchanced-Autopilot/releases/download/v3.0.0/EnhancedAutopilot-3.0.0.zip)** · [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3821418215)

[Releases](https://github.com/Feralwish/Enchanced-Autopilot/releases) · [Changelog](CHANGELOG.md) · [Build from source](docs/BUILD.md) · [API v1 (RU)](docs/API.ru.md) · [License](LICENSE)

Barotrauma 1.15.41.0

## Русский

БАСУ прокладывает маршрут, обходит препятствия и помогает со стыковкой.

1. Закрой игру или сервер. Распакуй ZIP в папку `LocalMods` внутри каталога Barotrauma.
2. Проверь путь к файлу `LocalMods/Enhanced Autopilot/filelist.xml`.
3. Включи одну копию Enhanced Autopilot. Если игра запросит разрешение на выполнение кода, подтверди его.

Для совместной игры на сервере и у всех игроков должна быть одна и та же сборка.

## English

Enhanced Autopilot plans routes, avoids obstacles and assists with docking.

1. Close the game or server. Extract the ZIP into the `LocalMods` folder in your Barotrauma directory.
2. Check that the manifest is at `LocalMods/Enhanced Autopilot/filelist.xml`.
3. Enable only one copy of Enhanced Autopilot. Allow the plugin to run if prompted.

For multiplayer, use the same build on the server and all clients.

## 简体中文

Enhanced Autopilot 可以规划航线、避开障碍物并辅助对接。

1. 关闭游戏或服务器，将 ZIP 解压到 Barotrauma 安装目录下的 `LocalMods` 文件夹。
2. 确认文件路径为 `LocalMods/Enhanced Autopilot/filelist.xml`。
3. 只启用一个版本的 Enhanced Autopilot。如果游戏提示需要授权，请允许运行插件。

多人游戏时，服务器和所有玩家都应使用同一版本的模组。

## Developers

The plugin entry point and extension API are in [src/Plugin](src/Plugin). The [shared modules](src/Shared) implement navigation, docking, obstacle clearance and vessel control. The [client](src/Client) contains the terminal and local diagnostics.

For fixes, include a short description of the problem, steps to reproduce it and a test when possible. Keep player diagnostics and game files out of pull requests. The [license](LICENSE) permits personal builds and contributions.

**SHA-256** · `EnhancedAutopilot-3.0.0.zip`

```text
00E60376DC84E23467CB7918713FC5A8B066CA41177D2861999139C0957E18BC
```
