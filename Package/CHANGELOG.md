# Changelog

## Unreleased

- **Nexus Mods** tab: search Valheim mods on Nexus Mods and see their files. **Download on Nexus** opens a file on
  the website; Nexus Premium members can log in with Nexus Mods and install directly.
- Mods installed from Nexus Mods are checked for newer versions on Nexus Mods.
- **Import local mod** also accepts plain BepInEx mod zips without a `manifest.json` (most Nexus Mods downloads),
  and refuses BepInEx itself or a mod that's already installed under another name.

## 0.1.0

First release.

- **Mods** button on the main menu: browse the Thunderstore Valheim catalogue with icons, search and README
  previews, and install mods together with their dependencies.
- **Installed** tab: update, disable/enable and uninstall mods. Changes to mods that are already loaded are
  applied automatically the next time the game starts. **Import local mod** installs a mod from a zip on your PC.
- **Config** tab: edit every loaded mod's settings while the game runs, with server-locked settings marked.
- **Debug** tab: warnings and errors grouped by the mod that caused them, with a short reason and a copyable report.
- In-game access from the pause menu (**Mod Config/Debug**).
- Keeps r2modman's profile (`mods.yml`) in step with every change.
- Restart button that relaunches the game with mods on Windows and native Linux (Steam Deck), with a
  quit-only fallback.
