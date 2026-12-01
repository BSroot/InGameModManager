# In-Game Mod Manager

Find, install and manage Thunderstore mods without leaving Valheim.

## Features

### Browse
- Search for mods available on Thunderstore Valheim and install directly from within the game.
- NSFW packages are hidden unless you turn them on.

### Nexus Mods
- Search Valheim mods on Nexus Mods and see each mod's files.
- **Download on Nexus** opens the file on the website; install the downloaded zip with **Import local mod**.
- Nexus Premium members can log in with Nexus Mods and install straight from the tab. You log in on the Nexus
  Mods website, so the game never sees your password, and the login is saved only on your PC.
- Optional: turn on **Install from the “Mod Manager Download” button** and that button on nexusmods.com sends the
  mod straight into the game (works without Premium once you're logged in). Turning it off gives the button back to
  whichever mod manager had it before.
- Mods installed from Nexus Mods show when a newer version is out.

### Installed
- Every mod in your profile, with **Update**, **Disable/Enable** and **Uninstall**.
- Warns before you remove a mod that other mods depend on.
- **Import local mod** installs a mod from a zip on your PC (a Thunderstore package, or a plain BepInEx mod zip like most Nexus Mods downloads), with a
  built-in file picker that starts in Downloads. It can also install the zip's missing dependencies from
  Thunderstore, and importing a newer zip of an installed mod replaces it.
- Windows locks the files of mods that are running, so changes to those are queued and applied automatically
  the next time the game starts, before any mod loads.

### Config
- Edit loaded mod config settings with proper controls: toggles, dropdowns, sliders, colour fields and text boxes.
- Changes apply immediately; most mods pick them up without a restart.
- Settings a server controls (ServerSync / Jotunn) are marked and locked while you're connected.

### Debug
- Collects warnings and errors and groups repeats and names the mod responsible, with a short reason: the mod logged it, its code is in the stack
  trace, BepInEx refused to load it (for example a missing dependency or an incompatible mod), or it crashed
  inside a game method that certain mods patch.
- **Copy report** puts a readable summary on the clipboard.

### In-game access
- Pause menu (Esc) → **Mod Config/Debug** opens the Config and Debug tabs without leaving your world.

### Works with r2modman
- Mods go into your active profile using r2modman's folder layout, and every install, update, disable and
  uninstall is mirrored into the profile's `mods.yml`. A backup is kept next to it.
- If r2modman is open while you play, reselect the profile to see the changes.

## Installation

### With a mod manager (recommended)
Install **In-Game Mod Manager** in r2modman or Thunderstore Mod Manager. It puts everything in the right
place, including BepInExPack_Valheim if you don't have it yet.

### Manual install
1. Install [BepInExPack_Valheim](https://thunderstore.io/c/valheim/p/denikson/BepInExPack_Valheim/) first and
   start the game once, following its instructions. This creates the `BepInEx` folder. On Linux / Steam Deck, its
   instructions include a Steam launch option that is needed for mods to load.
2. Open the zip. It contains a `plugins` folder and a `patchers` folder.
3. Copy **both** folders into your `BepInEx` folder, merging them with the folders that are already there:

```
Valheim/
└── BepInEx/
    ├── plugins/
    │   └── InGameModManager/
    │       └── InGameModManager.dll
    └── patchers/
        └── InGameModManager/
            └── InGameModManager.Patcher.dll
```
