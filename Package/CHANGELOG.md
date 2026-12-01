# Changelog

## 0.1.5

- Fixed the API key box disappearing (replaced by "Log in with Nexus Mods") when Nexus Mods didn't accept a key.
  The box comes back with the reason shown.

## 0.1.4

- On Steam Deck, tapping a text box in the mod window opens Steam's keyboard, and the text you enter goes into the box.
  Turn off **SteamDeckKeyboard** in the config if you use a physical keyboard.

## 0.1.3

- **Hide settings** button on the **Nexus Mods** tab hides the account, API key and Mod Manager Download sections,
  leaving more room for the mod list. The choice is remembered; errors still show while they're hidden.

## 0.1.2

- Right-click a text box (or press and hold it on a touchscreen) for Cut, Copy, Paste and Clear. Useful on Steam Deck,
  where there's no Ctrl+V without a keyboard.
- **Paste** button next to the Nexus Mods API key box (testing builds).
- Fixed turning on **Mod Manager Download** links on Steam Deck and Linux when no other app handled them yet.

## 0.1.1

- Fixed the window disappearing on Steam Deck and Linux when opening the **Nexus Mods** tab. If a tab ever fails
  to draw, it now shows a message instead of hiding the whole window.

- **Nexus Mods** tab: search Valheim mods on Nexus Mods and see their files. **Download on Nexus** opens a file on
  the website; Nexus Premium members can log in with Nexus Mods and install directly.
- Mods installed from Nexus Mods are checked for newer versions on Nexus Mods.
- Installing a Nexus Mods file that lists dependencies (a Thunderstore-style package) asks before finishing when
  some aren't installed, and can install them from Thunderstore.
- The **Installed** tab shows any dependencies a mod is missing, with an **Install missing** button that gets them
  from Thunderstore.
- Optional handling of nxm:// links: the **Mod Manager Download** button on nexusmods.com installs into the game
  (any logged-in account). Off by default; turning it off restores the previous handler.
- Nexus Mods thumbnails now show (they're WebP images, which the game can't load on its own).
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
