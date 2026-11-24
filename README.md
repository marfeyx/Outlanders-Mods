# Outlanders Multiplayer Mod

Share an open Sandbox in the Windows Steam version of Outlanders with one friend. Both players need MelonLoader 0.7.3, the same mod build, and their own Steam account signed in online. Steam Networking handles the connection without a server to manage, port forwarding, or a database.

## Play together

1. The host opens or creates a Sandbox in Outlanders.
2. Open **Multiplayer** in the upper-right corner or press **F8**. Select **Host World**, then **Copy Code**.
3. The friend opens **Multiplayer**, pastes the code, and selects **Join World**. Outlanders opens a temporary copy of the host’s current Sandbox.
4. The host can end sharing with **End Share**. Start sharing again to generate a new code.

Both players can place individual buildings. The host validates placements and runs the main simulation. Built structures, construction progress, villagers, and resources reconcile from periodic host snapshots. The guest can also select **Sync World** to refresh early. A refresh briefly reloads the guest’s map and restores their camera position.

The host keeps their normal Sandbox save. The guest’s copy is temporary. Use the host’s game for demolition, drag placement, decrees, and speed changes. Guests can place buildings one at a time.

## Install

Close Outlanders. If you have the packaged mod, copy the three DLLs from its `Mods` folder into the `Mods` folder in your Steam Outlanders installation, then start Outlanders from Steam.

To build and install from this checkout, open PowerShell in the repository:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Install-OutlandersMultiplayer.ps1
```

Use `-GamePath "D:\SteamLibrary\steamapps\common\Outlanders"` if Steam installed the game in a different library. The installer builds against the installed MelonLoader when available. On a clean install it downloads and verifies the pinned MelonLoader 0.7.3 archive. Building needs the .NET SDK.

## Build and test

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Package.ps1
dotnet run --project .\OutlandersMultiplayer.Tests\OutlandersMultiplayer.Tests.csproj --configuration Release
```

The mod is packaged under `artifacts\OutlandersMultiplayer\Mods`. The optional standalone relay executable is built under `artifacts\OutlandersMultiplayer\RelayServer`.

If the multiplayer button is missing, check `MelonLoader\Latest.log` in the game folder for **Outlanders Multiplayer v0.2.0**. If a join fails, check that both players launched Outlanders through Steam, are signed in online, and are using the same game and mod versions. Share the active world code privately with your friend.
