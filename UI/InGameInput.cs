using HarmonyLib;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Keeps the game from reacting to input while the mod menu is open during gameplay.
    ///
    /// Valheim asks TextInput.IsVisible() "is a text box open?" in Player.TakeInput, PlayerController.TakeInput,
    /// GameCamera.UpdateMouseCapture, Menu.Update, Chat.Update and Minimap.Update. Answering yes while our
    /// window is open stops movement, actions and camera look, frees the cursor, and stops Escape from
    /// opening the pause menu and the map key from opening the map: the game's own handling, not ours.
    /// </summary>
    internal static class InGameInput
    {
        public static bool Blocking => Plugin.Instance?.Window != null && Plugin.Instance.Window.BlocksGameInput;

        [HarmonyPatch(typeof(TextInput), nameof(TextInput.IsVisible))]
        private static class TextInput_IsVisible
        {
            private static void Postfix(ref bool __result)
            {
                if (Blocking) __result = true;
            }
        }

        /// <summary>The inventory key doesn't consult TextInput, so stop the inventory opening behind the window.</summary>
        [HarmonyPatch(typeof(InventoryGui), nameof(InventoryGui.Show))]
        private static class InventoryGui_Show
        {
            private static bool Prefix() => !Blocking;
        }
    }
}
