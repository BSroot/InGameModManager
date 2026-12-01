using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using InGameModBrowser.Diagnostics;
using InGameModBrowser.Install;
using InGameModBrowser.Nexus;
using InGameModBrowser.Thunderstore;
using InGameModBrowser.UI;

namespace InGameModBrowser
{
    [BepInPlugin(Guid, DisplayName, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "ingamemodmanager";
        private const string OldGuid = "ingamemodbrowser"; // pre-release ID; its config is carried over once
        public const string DisplayName = "In-Game Mod Manager";
        public const string Version = "0.1.5";

        internal static Plugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }

        internal ConfigEntry<bool> ShowNsfw;
        internal ConfigEntry<int> CacheHours;
        internal ConfigEntry<bool> ForceCornerButton;
        internal ConfigEntry<bool> HideNexusSettings;
        internal ConfigEntry<bool> SteamDeckKeyboard;
        internal ConfigEntry<ModInstaller.RestartMode> RestartBehaviour;

        internal ThunderstoreClient Client;
        internal NexusClient Nexus;
        internal NexusAuth NexusLogin;
        internal NxmHandler NxmLinks;
        internal ModInstaller Installer;
        internal ModBrowserWindow Window;
        internal IconCache Icons;
        internal LogCollector Logs;

        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            MigrateOldConfig();

            // Start capturing first: read what's already in this session's log, then listen for the rest.
            Logs = new LogCollector();
            BepInEx.Logging.Logger.Listeners.Add(Logs);
            Logger.LogInfo(LogCollector.CaptureMarker); // boundary: earlier lines come from LogOutput.log
            Logs.AddLoaderErrors(BepInEx.Bootstrap.Chainloader.DependencyErrors);
            Logs.LoadEarlier(Path.Combine(Paths.BepInExRootPath, "LogOutput.log"));

            ShowNsfw = Config.Bind("Browse", "ShowNsfw", false, "Show packages flagged as NSFW.");
            CacheHours = Config.Bind("Browse", "CacheHours", 6, "How long the downloaded package list is reused before refreshing.");
            ForceCornerButton = Config.Bind("Menu", "ForceCornerButton", false,
                "Use a simple 'Mods' button in the screen corner instead of adding one to the main menu list.");
            HideNexusSettings = Config.Bind("Nexus", "HideSettings", false,
                "Hide the account, API key and Mod Manager Download settings at the top of the Nexus Mods tab " +
                "(the Settings button there shows them again).");
            SteamDeckKeyboard = Config.Bind("Menu", "SteamDeckKeyboard", true,
                "On Steam Deck, tapping a text box in the mod window opens Steam's keyboard. Turn off if you use a " +
                "physical keyboard.");

            RestartBehaviour = Config.Bind("Menu", "RestartMode", ModInstaller.RestartMode.Auto,
                "Auto: the Restart button relaunches Valheim, prepared for the platform detected at startup " +
                "(Windows, Proton or native Linux). QuitOnly: it just closes Valheim and you start it again from " +
                "your mod manager; use this if mods don't load after an in-game restart.");
            Log.LogInfo($"Running on {GamePlatform.Describe(GamePlatform.Current)}; restart mode {RestartBehaviour.Value}.");

            var cacheDir = Path.Combine(Paths.CachePath, "InGameModManager");
            Directory.CreateDirectory(cacheDir);
            RemoveOldCache();

            Client = new ThunderstoreClient(this, cacheDir);
            Installer = new ModInstaller(this, Client, cacheDir);
            Nexus = new NexusClient(this);
            NexusLogin = new NexusAuth(this);
            NxmLinks = new NxmHandler();
            Icons = new IconCache(this, cacheDir);
            Window = gameObject.AddComponent<ModBrowserWindow>();

            _harmony = new Harmony(Guid);
            _harmony.PatchAll(typeof(Plugin).Assembly);

            Log.LogInfo($"{DisplayName} {Version} loaded. Plugins folder: {Paths.PluginPath}");
        }

        /// <summary>Settings saved under the old plugin ID (ingamemodbrowser.cfg) are copied to the new file once.</summary>
        private void MigrateOldConfig()
        {
            try
            {
                var oldPath = Path.Combine(Paths.ConfigPath, OldGuid + ".cfg");
                if (File.Exists(Config.ConfigFilePath) || !File.Exists(oldPath)) return;
                // The [Browser] section was renamed to [Browse]; carry its values across too.
                var text = File.ReadAllText(oldPath).Replace("[Browser]", "[Browse]");
                File.WriteAllText(Config.ConfigFilePath, text);
                Config.Reload();
                Logger.LogInfo($"Carried over settings from {OldGuid}.cfg (that file can be deleted).");
            }
            catch (System.Exception e)
            {
                Logger.LogWarning($"Could not carry over {OldGuid}.cfg: {e.Message}");
            }
        }

        /// <summary>The pre-release cache folder (BepInEx/cache/InGameModBrowser) only holds downloads; drop it.</summary>
        private void RemoveOldCache()
        {
            var old = Path.Combine(Paths.CachePath, "InGameModBrowser");
            try
            {
                if (Directory.Exists(old)) Directory.Delete(old, recursive: true);
            }
            catch (System.Exception e)
            {
                Logger.LogDebug($"Could not remove old cache folder {old}: {e.Message}");
            }
        }

        private void Update()
        {
            // Group and attribute captured log events on the main thread, even while the window is closed.
            Logs?.Pump();

            // Links from the "Mod Manager Download" button on nexusmods.com (only arrive once that's turned on).
            if (NxmLinks != null && Installer != null)
            {
                foreach (var link in NxmLinks.TakeQueued())
                {
                    Log.LogInfo($"Nexus Mods link received: {link}");
                    Installer.InstallFromNxm(link, NexusLogin, Nexus);
                    Notify(Installer.LastError ?? "Installing a mod from Nexus Mods… (see Mods → Installed)");
                }
            }

            // A Nexus install paused to ask about dependencies; the question is in the Mods window.
            var prompt = Installer?.DependencyPrompt;
            if (prompt != null && !ReferenceEquals(prompt, _announcedPrompt))
                Notify($"{prompt.ModName} needs other mods. Open Mods to finish installing it.");
            _announcedPrompt = prompt;

            var reinstall = Installer?.ReinstallPrompt;
            if (reinstall != null && !ReferenceEquals(reinstall, _announcedReinstall))
                Notify(reinstall.SameVersion
                    ? $"{reinstall.ModName} v{reinstall.InstalledVersion} is already installed. Open Mods to reinstall or keep it."
                    : $"A newer {reinstall.ModName} (v{reinstall.InstalledVersion}) is installed. Open Mods to confirm the older version.");
            _announcedReinstall = reinstall;
        }

        private object _announcedPrompt, _announcedReinstall;

        /// <summary>A short message in the middle of the screen when in game (logged either way).</summary>
        internal static void Notify(string message)
        {
            Log.LogInfo(message);
            if (MessageHud.instance != null) MessageHud.instance.ShowMessage(MessageHud.MessageType.Center, message);
        }

        private void OnDestroy()
        {
            if (Logs != null) BepInEx.Logging.Logger.Listeners.Remove(Logs);
            _harmony?.UnpatchSelf();
        }
    }
}
