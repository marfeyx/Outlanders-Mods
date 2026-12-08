# Outlanders Multiplayer Mod

Share an open Sandbox in the Windows Steam version of Outlanders with one friend. Both players need MelonLoader 0.7.3, the same mod build, and their own Steam account signed in online. Steam Networking handles the connection without a server to manage, port forwarding, or a database.

## Play together

1. The host opens or creates a Sandbox in Outlanders.
2. Open **Multiplayer** in the upper-right corner or press **F8**. Select **Host World**, then **Copy Code**.
3. The friend opens **Multiplayer**, enters the code, and selects **Join World**. You can paste a chat message with one world code or edit the code directly in the field. Outlanders opens a temporary copy of the host’s current Sandbox.
4. The host can end sharing with **End Share**. Start sharing again to generate a new code.

Both players can place buildings, drag roads, stockpiles and crop fields, prioritize construction, and change worker slots. Either player can pause, resume, or change the simulation speed. The guest follows the host’s day clock, including pauses from the host’s game menu. A cyan marker follows your friend’s cursor in the world and flashes when they click the ground. When their cursor is outside your camera view, the marker moves to the edge of the screen. Hover over a building placed during the session to see **Built by** and the player’s Steam display name.

The host keeps their normal Sandbox save. Both players can change any shared building or workplace. A priority change based on an older state asks the player to check the latest setting. Building completion, recycling and worker slots follow the host's shared state and catch up automatically while you play. **Sync World** requests an immediate update without reloading the map. Decrees, individual villagers and resource inventories run on each player's PC.

The Multiplayer button shows when a join is in progress. A join that arrives during a screen transition waits for the game to finish loading. Short multiplayer messages appear below the button while the panel is closed, and you can keep using the map during them.

## Install

Close Outlanders. If you have the packaged mod, copy the three DLLs from its `Mods` folder into the `Mods` folder in your Steam Outlanders installation, then start Outlanders from Steam.

To build and install from this checkout, open PowerShell in the repository:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Install-OutlandersMultiplayer.ps1
```

Use `-GamePath "D:\SteamLibrary\steamapps\common\Outlanders"` if Steam installed the game in a different library. The installer builds against the installed MelonLoader when available. On a clean install it downloads and verifies the pinned MelonLoader 0.7.3 archive. Building needs the .NET SDK.

## Sandbox performance

Install `OutlandersPerformance.dll` in the same `Mods` folder. It works in solo and shared Sandboxes and can be installed on either PC independently. It corrects an unusually short Unity physics interval and reduces shadow distance and anti-aliasing. Press **F7** in a Sandbox to toggle the changes. The shared speed and day clock follow the game's existing controls.

To build the performance mod, run `dotnet build .\OutlandersPerformance\OutlandersPerformance.csproj -c Release`. Pass `-p:GamePath="D:\SteamLibrary\steamapps\common\Outlanders"` for a different Steam library. Launch Outlanders with MelonLoader once before building to generate its game assemblies.

## Build and test

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Package.ps1
dotnet run --project .\OutlandersMultiplayer.Tests\OutlandersMultiplayer.Tests.csproj --configuration Release
```

The mod is packaged under `artifacts\OutlandersMultiplayer\Mods`. The optional standalone relay executable is built under `artifacts\OutlandersMultiplayer\RelayServer`.

If the multiplayer button is missing, check `MelonLoader\Latest.log` in the game folder for **Outlanders Multiplayer v0.2.12**. If a join fails, check that both players launched Outlanders through Steam, are signed in online, and are using the same game and mod versions. Share the active world code privately with your friend.
