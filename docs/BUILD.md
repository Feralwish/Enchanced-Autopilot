# Build Enhanced Autopilot 3.0.0

If you want to play, use the [download in the README](../README.md). The source archive contains code and build scripts. It does not contain the game or compiled plugins.

## Requirements

- Windows, PowerShell 7.4 or newer and the .NET 8 SDK. The release was built using SDK 8.0.416.
- A local Barotrauma 1.15.41.0 installation with the game and dedicated server assemblies.
- To reproduce the distributed server DLL, supply a separate directory with the matching 1.15.38.1 server assemblies and their dependencies. Using the 1.15.41.0 server from your game directory produces a different build.

## Local build

Run these commands in PowerShell from the repository root. Replace the example paths with your own.

```powershell
$game = 'C:/Games/Barotrauma'
pwsh -NoProfile -File build/build.ps1 -GameDir $game
pwsh -NoProfile -File build/check-package.ps1 -GameDir $game
```

To target the same server API as the distributed build, use this build command instead.

```powershell
pwsh -NoProfile -File build/build.ps1 -GameDir $game -ServerApiDir 'C:/Games/Server-1.15.38.1'
```

The build tool generates compile-time reference assemblies under `build/obj` using your local game libraries. It leaves the game installation untouched. Only the files in the resulting `bin/EnhancedAutopilot-3.0.0.zip` belong in a mod installation. Use identical builds on the server and on each client.

## Tests

```powershell
pwsh -NoProfile -File tests/run.ps1
```

The standalone checks cover steering commands, crew departure, terrain, route status, operator settings and silent running. They run against the shared C# sources without launching Barotrauma. Multiplayer and full voyages require the game.

## Reports from local builds

For private testing of custom builds you can set `$env:EAReportEndpoint = 'disabled'` before building. This disables online submission for the resulting client. Remove the environment setting before rebuilding the standard client. A custom build should never submit test data to the author's report service.
