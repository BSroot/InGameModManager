# In-Game Mod Manager (Valheim)

A BepInEx plugin for Valheim. It adds a **Mods** button to the main menu for browsing the Thunderstore Valheim
catalogue and installing, updating, disabling or removing mods in the current profile. It also adds a
**Mod Config/Debug** button to the pause menu for editing any loaded mod's config and seeing which mod caused each
warning or error.

The player-facing description is in [`Package/README.md`](Package/README.md).

## What it does on your PC

This section is for reviewers. Everything below can be checked in the source.

**Network access:** only Thunderstore.
- The package list: `https://thunderstore.io/c/valheim/api/v1/package/`
  ([`Thunderstore/ThunderstoreClient.cs`](Thunderstore/ThunderstoreClient.cs)).
- READMEs: `https://thunderstore.io/api/experimental/package/<owner>/<name>/<version>/readme/`.
- Icons and package zips: the `icon` and `download_url` values from that API response, which point to
  Thunderstore's CDN.
- No telemetry, no analytics, and no other hosts. The only data sent is the request for those URLs.

**Files written:**
- Downloaded Thunderstore zips are extracted into the profile the game was launched from, using r2modman's layout:
  `BepInEx/plugins/Owner-Name/`, `BepInEx/patchers/Owner-Name/`, `BepInEx/monomod/Owner-Name/`, and
  `BepInEx/config/`. Existing config files are never overwritten
  ([`Shared/PackageFiles.cs`](Shared/PackageFiles.cs)).
- A mod is only installed when the player clicks Install, Update or Import. Nothing is installed or updated on
  its own, and In-Game Mod Manager does not update itself.
- Disabling a mod appends `.old` to its files, which is r2modman's convention. Uninstalling deletes that mod's
  `Owner-Name` folders.
- The r2modman profile's `mods.yml` is kept in step with those changes. A backup is written to
  `mods.yml.ingamemodmanager.bak` first ([`Shared/R2ModmanProfile.cs`](Shared/R2ModmanProfile.cs)).
- Cache: `BepInEx/cache/InGameModManager/` (package list, icons, downloaded zips).

**Why there is a preloader patcher:** Windows locks the DLLs of mods that are loaded, so they can't be removed
or replaced while the game runs. Those changes are written to `BepInEx/InGameModManager.pending.json`.
`InGameModManager.Patcher.dll` ([`Patcher/`](Patcher), sharing [`Shared/`](Shared)) applies that list at the
start of the next launch, before any plugin loads. It patches no assemblies: its `TargetDLLs` is empty, and it
only moves, renames or deletes files under the listed `Owner-Name` folders
([`Shared/PendingChanges.cs`](Shared/PendingChanges.cs)).

**Restart button:** this relaunches the same Valheim executable with the same command line and BepInEx/Doorstop
environment, then quits. It is only triggered when the player clicks it, and `Menu.RestartMode = QuitOnly` makes
it quit only ([`Install/ModInstaller.cs`](Install/ModInstaller.cs), [`Install/GamePlatform.cs`](Install/GamePlatform.cs)).

**Game patches (Harmony):** UI only. These add the menu buttons and pause player input while the window is open
([`UI/MainMenuIntegration.cs`](UI/MainMenuIntegration.cs), [`UI/PauseMenuIntegration.cs`](UI/PauseMenuIntegration.cs),
[`UI/InGameInput.cs`](UI/InGameInput.cs)). It does not change gameplay or network code.

## Build

Requires the .NET SDK. References are resolved from a local Valheim install with BepInEx:

```powershell
dotnet build -c Release -p:ValheimDir="C:\Program Files (x86)\Steam\steamapps\common\Valheim" -p:DeployToProfile=false
```

Without `-p:DeployToProfile=false`, the build copies the DLLs into the r2modman profile
`%APPDATA%\r2modmanPlus-local\Valheim\profiles\<ProfileName>` (`-p:ProfileName=...`, default `Testing`).

### Thunderstore package

```powershell
powershell -ExecutionPolicy Bypass -File package.ps1
```

This checks the manifest, icon and version, builds without deploying, and writes
`dist\InGameModManager-<version>.zip`. The package's manifest, README and changelog are in `Package/`.

## Layout

| Path | Role |
|---|---|
| `Plugin.cs` | BepInEx entry point, config, wiring |
| `UI/MainMenuIntegration.cs` | Adds the **Mods** button to the main menu |
| `UI/PauseMenuIntegration.cs` | Adds **Mod Config/Debug** to the pause menu |
| `UI/ModBrowserWindow*.cs` | IMGUI window: Browse, Installed, Import, Config and Debug tabs |
| `UI/InGameInput.cs` | Suspends player input while the window is open in a world |
| `UI/IconCache.cs`, `UI/MarkdownText.cs` | Icon loading and README markdown rendering |
| `Thunderstore/` | Thunderstore API client and models |
| `Install/ModInstaller.cs` | Dependency resolution, download, install/update/uninstall, import, restart |
| `Install/GamePlatform.cs` | Detects Windows, Proton, native Linux or macOS for the restart |
| `Diagnostics/` | Log listener and attribution of each warning or error to a mod |
| `Shared/` | Code compiled into both DLLs: package file handling, pending changes, `mods.yml` sync |
| `Patcher/` | The preloader patcher that applies pending changes at startup |
| `Package/` | Thunderstore manifest, README, changelog |
