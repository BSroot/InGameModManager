using System;
using System.Linq;
using System.Text;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace InGameModBrowser.UI
{
    /// <summary>Adds a "Mods" entry to Valheim's main menu (FejdStartup).</summary>
    internal static class MainMenuIntegration
    {
        public const string ButtonLabel = "Mods";

        /// <summary>The live main menu, or null when not on the start screen.</summary>
        public static FejdStartup Current { get; private set; }

        private static bool _useCornerButton;

        public static bool ShowCornerButton => _useCornerButton && Current != null;

        public static void Attach(FejdStartup menu)
        {
            Current = menu;
            _useCornerButton = false;

            if (Plugin.Instance.ForceCornerButton.Value)
            {
                _useCornerButton = true;
                return;
            }

            try
            {
                AddMenuButton(menu);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Could not add the Mods button to the main menu, using the corner button instead: {e}");
                _useCornerButton = true;
            }
        }

        public static void SetMenuVisible(bool visible)
        {
            if (Current != null && Current.m_menuList != null)
                Current.m_menuList.SetActive(visible);
        }

        private static void AddMenuButton(FejdStartup menu)
        {
            var menuList = menu.m_menuList;
            if (menuList == null)
                throw new InvalidOperationException("FejdStartup.m_menuList is null");

            LogHierarchy(menuList.transform);

            var buttons = menuList.GetComponentsInChildren<Button>(true);
            if (buttons.Length == 0)
                throw new InvalidOperationException("No buttons found under m_menuList");

            var template = buttons.FirstOrDefault(b => NameHas(b, "setting")) ?? buttons[buttons.Length - 1];
            var exit = buttons.FirstOrDefault(b => NameHas(b, "exit") || NameHas(b, "quit"));

            // Clone the whole row (the direct child of the layout container), not just the Button,
            // in case buttons are wrapped in containers.
            var templateRow = RowOf(template.transform, menuList.transform);
            var clone = Object.Instantiate(templateRow.gameObject, templateRow.parent);
            clone.name = "ModBrowserButton";

            // Valheim's Localize component would overwrite our label with the template's text.
            foreach (var c in clone.GetComponentsInChildren<Component>(true))
                if (c != null && c.GetType().Name == "Localize")
                    Object.DestroyImmediate(c);

            SetLabel(clone, ButtonLabel);

            var button = clone.GetComponentInChildren<Button>(true);
            button.onClick = new Button.ButtonClickedEvent(); // drops the template's persistent listeners too
            button.onClick.AddListener(() => Plugin.Instance.Window.Open());
            clone.SetActive(true);

            var exitRow = exit != null ? RowOf(exit.transform, menuList.transform) : null;
            var index = exitRow != null && exitRow.parent == templateRow.parent
                ? exitRow.GetSiblingIndex()
                : templateRow.GetSiblingIndex() + 1;
            clone.transform.SetSiblingIndex(index);

            RegisterForNavigation(menu, button, exit);

            if (templateRow.parent.GetComponent<LayoutGroup>() == null)
                Plugin.Log.LogWarning("Main menu has no LayoutGroup; the Mods button may overlap another entry. " +
                                      "Set Menu.ForceCornerButton = true in the config if it does.");

            Plugin.Log.LogInfo($"Added '{ButtonLabel}' to the main menu (cloned '{templateRow.name}').");
        }

        /// <summary>Keyboard/gamepad navigation iterates FejdStartup.m_menuButtons, so insert ours there.</summary>
        private static void RegisterForNavigation(FejdStartup menu, Button button, Button before)
        {
            var field = AccessTools.Field(typeof(FejdStartup), "m_menuButtons");
            if (field == null)
            {
                Plugin.Log.LogWarning("FejdStartup.m_menuButtons not found; gamepad navigation won't reach the Mods button.");
                return;
            }

            var list = ((Button[])field.GetValue(menu) ?? Array.Empty<Button>()).ToList();
            var at = before != null ? list.IndexOf(before) : -1;
            if (at < 0) list.Add(button);
            else list.Insert(at, button);
            field.SetValue(menu, list.ToArray());
        }

        internal static Transform RowOf(Transform t, Transform root)
        {
            var row = t;
            while (row.parent != null && row.parent != root && row.parent.GetComponent<LayoutGroup>() == null)
                row = row.parent;
            return row;
        }

        internal static void SetLabel(GameObject go, string text)
        {
            var tmp = go.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null)
            {
                tmp.text = text;
                return;
            }

            var legacy = go.GetComponentInChildren<Text>(true);
            if (legacy != null)
                legacy.text = text;
            else
                Plugin.Log.LogWarning("Mods button has no text component to label.");
        }

        internal static bool NameHas(Component c, string s) =>
            c.name.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0;

        private static void LogHierarchy(Transform root)
        {
            var sb = new StringBuilder("Main menu hierarchy:\n");
            Append(sb, root, 0);
            Plugin.Log.LogDebug(sb.ToString());
        }

        private static void Append(StringBuilder sb, Transform t, int depth)
        {
            if (depth > 3) return;
            var comps = string.Join(", ", t.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name));
            sb.Append(' ', depth * 2).Append(t.name).Append(t.gameObject.activeSelf ? "" : " (inactive)")
              .Append(" [").Append(comps).Append("]\n");
            foreach (Transform child in t)
                Append(sb, child, depth + 1);
        }
    }

    [HarmonyPatch(typeof(FejdStartup), "Awake")]
    internal static class FejdStartupAwakePatch
    {
        private static void Postfix(FejdStartup __instance) => MainMenuIntegration.Attach(__instance);
    }
}
