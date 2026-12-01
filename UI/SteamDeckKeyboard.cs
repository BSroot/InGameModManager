using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Steam's text entry dialog on Steam Deck. Typing into the window's text boxes doesn't reach the game there,
    /// so tapping a text box opens Steam's dialog instead, and the text it returns goes into the box.
    /// All Steamworks calls are kept in methods that only run on a Deck, so other platforms never load it.
    /// </summary>
    internal static class SteamDeckKeyboard
    {
        private static bool? _onDeck;
        private static object _callback; // keeps the Steam callback alive
        private static Action<string> _onSubmit;
        private static bool _loggedRefusal;

        public static bool IsOpen => _onSubmit != null;

        /// <summary>True when running on a Steam Deck and the option is on.</summary>
        public static bool Enabled
        {
            get
            {
                if (Plugin.Instance == null || !Plugin.Instance.SteamDeckKeyboard.Value) return false;
                if (_onDeck == null)
                {
                    try { _onDeck = Application.platform == RuntimePlatform.LinuxPlayer && SteamIsOnDeck(); }
                    catch (Exception e)
                    {
                        _onDeck = false;
                        Plugin.Log.LogDebug($"Couldn't ask Steam whether this is a Steam Deck: {e.Message}");
                    }
                }
                return _onDeck == true;
            }
        }

        /// <summary>Opens Steam's dialog. Returns false if Steam couldn't show it.</summary>
        public static bool Open(string description, string text, bool password, int maxLength, Action<string> onSubmit)
        {
            if (IsOpen) return true;
            try
            {
                if (!SteamShow(description, text ?? "", password, maxLength > 0 ? maxLength : 512))
                {
                    if (!_loggedRefusal)
                    {
                        _loggedRefusal = true;
                        Plugin.Log.LogInfo("Steam didn't show its keyboard dialog (it usually only does in Game Mode).");
                    }
                    return false;
                }
                _onSubmit = onSubmit;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Couldn't open Steam's keyboard: {e.Message}");
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SteamIsOnDeck() => Steamworks.SteamUtils.IsSteamRunningOnSteamDeck();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SteamShow(string description, string text, bool password, int maxLength)
        {
            if (_callback == null)
                _callback = Steamworks.Callback<Steamworks.GamepadTextInputDismissed_t>.Create(OnDismissed);
            return Steamworks.SteamUtils.ShowGamepadTextInput(
                password ? Steamworks.EGamepadTextInputMode.k_EGamepadTextInputModePassword : Steamworks.EGamepadTextInputMode.k_EGamepadTextInputModeNormal,
                Steamworks.EGamepadTextInputLineMode.k_EGamepadTextInputLineModeSingleLine,
                description, (uint)maxLength, text);
        }

        private static void OnDismissed(Steamworks.GamepadTextInputDismissed_t result)
        {
            var onSubmit = _onSubmit;
            _onSubmit = null;
            if (onSubmit == null || !result.m_bSubmitted) return;
            try
            {
                var length = Steamworks.SteamUtils.GetEnteredGamepadTextLength();
                if (Steamworks.SteamUtils.GetEnteredGamepadTextInput(out var text, length + 1)) onSubmit(text ?? "");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Couldn't read the text from Steam's keyboard: {e.Message}");
            }
        }
    }
}
