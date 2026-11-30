using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Adds a "Mod Config" entry to the in-game pause menu (Esc), under Settings. It closes the pause menu and
    /// opens the mod menu on its Config tab, the same as the hotkey, without leaving the world.
    /// </summary>
    internal static class PauseMenuIntegration
    {
        public const string ButtonLabel = "Mod Config/Debug";

        private static Button _button;

        public static void Attach(Menu menu)
        {
            try
            {
                var settings = menu.m_settingsButton;
                if (settings == null) throw new InvalidOperationException("Menu.m_settingsButton is null");

                var parent = menu.menuEntriesParent != null ? (Transform)menu.menuEntriesParent : settings.transform.parent;
                var row = MainMenuIntegration.RowOf(settings.transform, parent);
                var clone = Object.Instantiate(row.gameObject, row.parent);
                clone.name = "ModConfigButton";

                // Valheim's Localize component would put "Settings" back on the label.
                foreach (var c in clone.GetComponentsInChildren<Component>(true))
                    if (c != null && c.GetType().Name == "Localize")
                        Object.DestroyImmediate(c);
                MainMenuIntegration.SetLabel(clone, ButtonLabel);

                _button = clone.GetComponentInChildren<Button>(true);
                _button.onClick = new Button.ButtonClickedEvent(); // drops the Settings button's listeners
                _button.onClick.AddListener(() =>
                {
                    Menu.instance?.Hide();
                    Plugin.Instance.Window.OpenConfigOnly();
                });
                clone.SetActive(true);
                clone.transform.SetSiblingIndex(row.GetSiblingIndex() + 1);

                Plugin.Log.LogInfo($"Added '{ButtonLabel}' to the pause menu.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Could not add '{ButtonLabel}' to the pause menu: {e.Message}");
            }
        }

        /// <summary>
        /// Valheim rebuilds keyboard/gamepad navigation every frame from a fixed list of its own buttons;
        /// slot ours in between Settings and Logout.
        /// </summary>
        public static void FixNavigation(Menu menu)
        {
            if (_button == null || menu.m_settingsButton == null || menu.m_logoutButton == null) return;

            var settings = menu.m_settingsButton.navigation;
            settings.selectOnDown = _button;
            menu.m_settingsButton.navigation = settings;

            var logout = menu.m_logoutButton.navigation;
            logout.selectOnUp = _button;
            menu.m_logoutButton.navigation = logout;

            var ours = _button.navigation;
            ours.mode = Navigation.Mode.Explicit;
            ours.selectOnUp = menu.m_settingsButton;
            ours.selectOnDown = menu.m_logoutButton;
            _button.navigation = ours;
        }
    }

    [HarmonyPatch(typeof(Menu), "Start")]
    internal static class MenuStartPatch
    {
        private static void Postfix(Menu __instance) => PauseMenuIntegration.Attach(__instance);
    }

    [HarmonyPatch(typeof(Menu), "UpdateNavigation")]
    internal static class MenuUpdateNavigationPatch
    {
        private static void Postfix(Menu __instance) => PauseMenuIntegration.FixNavigation(__instance);
    }
}
