# Outlanders Mods

Three mods for the **Windows Steam** version of Outlanders with **MelonLoader 0.7.3**. Host a shared Sandbox, add faster time controls, or reduce local rendering and physics work.

## Install

1. Install [MelonLoader 0.7.3](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.3) for Outlanders. Launch the game through Steam once, then close it.
2. Download `Outlanders-Mods.zip` from [Releases](https://github.com/marfeyx/Outlanders-Mods/releases).
3. In Steam, right-click Outlanders and choose **Manage → Browse local files**. Copy the DLLs you want from the ZIP's `Mods` folder into the game's `Mods` folder. Replace older copies of the same files.
4. Start Outlanders through Steam.

| Mod | Files to install | What it adds |
| --- | --- | --- |
| Multiplayer 0.2.13 | `OutlandersMultiplayer.Mod.dll`, `OutlandersMultiplayer.Core.dll`, `LiteNetLib.dll` | Share a Sandbox with one friend over Steam. |
| Speed Up 1.0.1 | `OutlandersSpeedUp.dll` | Adds 15× and 30× speeds to the game's time controls. |
| Performance 1.0.0 | `OutlandersPerformance.dll` | Reduces local Sandbox physics and graphics work. Press **F7** to toggle it. |

For co-op, both players need the **same Multiplayer version** and **matching Speed Up setups**. Install the same Speed Up version on both PCs, or play with the game's built-in speeds on both. Performance is optional on each PC. Its toggle affects that player's rendering and physics interval while the shared clock continues at the selected speed.

## Play together

1. Both players sign in to Steam on their own accounts. The host opens or creates a Sandbox.
2. The host opens **Multiplayer** or presses **F8**, selects **Host World**, then selects **Copy Code** and shares the code privately.
3. The friend opens **Multiplayer**, pastes the code, then selects **Join World**. Outlanders opens a temporary copy of the host's Sandbox.
4. Select **End Share** when finished. Start sharing again to generate a new code.

Both players can place buildings, roads, stockpiles and crop fields, set construction priorities, change worker slots, and control simulation speed. The guest follows the host's day clock. The cursor marker shows where the other player is pointing. Hover over a building placed during the session to see who built it. **Sync World** requests current shared state during play. Steam handles the connection without port forwarding.

The host keeps their normal Sandbox save. Individual villagers, resource inventories, and decrees simulate locally on each PC. Large worlds can take longer to open, and native resource searches can still limit frame rate at 15× and 30×.

## Build and test

Install the .NET 8 SDK. Start Outlanders once with MelonLoader to generate its IL2CPP assemblies. From the repository root in PowerShell, run:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-ModSuite.ps1
dotnet run --project .\OutlandersMultiplayer.Tests\OutlandersMultiplayer.Tests.csproj --configuration Release
```

Use `-GamePath "D:\SteamLibrary\steamapps\common\Outlanders"` for a different Steam library. The combined archive is written to `artifacts\Outlanders-Mods.zip`. The game and MelonLoader supply the assemblies needed to build and run the mods.

For the standalone Multiplayer source build and installation, run `scripts\Install-OutlandersMultiplayer.ps1`. The multiplayer-only `scripts\Build-Package.ps1` also builds the optional relay executable in `artifacts\OutlandersMultiplayer\RelayServer`. Regular co-op uses Steam networking.

If a mod is missing in-game, check `MelonLoader\Latest.log` in the Outlanders folder for its name and version. If a friend cannot join, check the Steam sign-in, the game versions, and the Multiplayer and Speed Up versions on both PCs.
