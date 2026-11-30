using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace InGameModBrowser.Install
{
    public enum PlatformKind
    {
        Windows,  // real Windows
        Proton,   // the Windows build running under Wine/Proton (e.g. Steam Deck set to use Proton)
        Linux,    // the native Linux build (Steam Deck default for Valheim)
        MacOS,
        Unknown,
    }

    /// <summary>Works out once, at load, what the game is really running on.</summary>
    internal static class GamePlatform
    {
        private static PlatformKind? _current;

        public static PlatformKind Current => _current ?? (_current = Detect()).Value;

        public static string Describe(PlatformKind p)
        {
            switch (p)
            {
                case PlatformKind.Windows: return "Windows";
                case PlatformKind.Proton: return "Windows build under Proton/Wine";
                case PlatformKind.Linux: return "native Linux";
                case PlatformKind.MacOS: return "macOS";
                default: return "unknown platform";
            }
        }

        private static PlatformKind Detect()
        {
            switch (Application.platform)
            {
                case RuntimePlatform.WindowsPlayer:
                case RuntimePlatform.WindowsEditor:
                    return IsWine() ? PlatformKind.Proton : PlatformKind.Windows;
                case RuntimePlatform.LinuxPlayer:
                case RuntimePlatform.LinuxEditor:
                    return PlatformKind.Linux;
                case RuntimePlatform.OSXPlayer:
                case RuntimePlatform.OSXEditor:
                    return PlatformKind.MacOS;
                default:
                    return PlatformKind.Unknown;
            }
        }

        // Wine's ntdll exports wine_get_version; Microsoft's never does.
        private static bool IsWine()
        {
            try
            {
                var ntdll = GetModuleHandle("ntdll.dll");
                return ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero;
            }
            catch (Exception)
            {
                return false;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string procName);
    }
}
