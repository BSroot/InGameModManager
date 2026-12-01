using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace InGameModBrowser.Nexus
{
    /// <summary>
    /// Makes this mod the handler for nxm:// links (the "Mod Manager Download" button on nexusmods.com).
    ///
    /// The operating system can't hand a link to a running game directly, so the registered handler is a
    /// one-line command that appends the link to a queue file; the game picks it up within a second. A link
    /// clicked while Valheim is closed waits in the file until the next start (if it hasn't expired by then).
    ///
    /// Only done when the player turns it on. Whatever app handled nxm links before (Vortex, Mod Organizer…)
    /// is remembered and put back when it's turned off.
    /// </summary>
    public class NxmHandler
    {
        private const string WinKey = @"HKCU\Software\Classes\nxm";
        private const string LinuxDesktopFile = "ingamemodmanager-nxm.desktop";

        private readonly string _dir, _queueFile, _previousFile;
        private float _nextPoll;
        private bool? _registered;
        private string _currentHandler;

        public NxmHandler()
        {
            _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InGameModManager");
            _queueFile = Path.Combine(_dir, "nxm-links.txt");
            _previousFile = Path.Combine(_dir, "nxm-previous-handler.txt");
        }

        public static bool Supported =>
            Application.platform == RuntimePlatform.WindowsPlayer || Application.platform == RuntimePlatform.LinuxPlayer;

        private static bool IsWindows => Application.platform == RuntimePlatform.WindowsPlayer;

        public string Error { get; private set; }

        /// <summary>The app handling nxm links before this mod took over (null if none, or if not registered).</summary>
        public string PreviousHandler
        {
            get
            {
                try { return File.Exists(_previousFile) ? NullIfEmpty(File.ReadAllText(_previousFile).Trim()) : null; }
                catch (Exception) { return null; }
            }
        }

        /// <summary>True if nxm links currently come to this mod. Cached; call <see cref="Refresh"/> to re-read.</summary>
        public bool IsRegistered
        {
            get
            {
                if (_registered == null) Refresh();
                return _registered == true;
            }
        }

        /// <summary>Who handles nxm links right now (a command line or .desktop name), or null for nobody.</summary>
        public string CurrentHandler
        {
            get
            {
                if (_registered == null) Refresh();
                return _currentHandler;
            }
        }

        /// <summary>
        /// Re-reads who handles nxm links. Never throws: it's called while the window is drawn, and an exception there
        /// would stop the whole window from drawing (e.g. on Linux when xdg-mime is missing or fails).
        /// </summary>
        public void Refresh()
        {
            try
            {
                _currentHandler = Supported ? QueryHandler() : null;
            }
            catch (Exception e)
            {
                _currentHandler = null;
                Plugin.Log.LogWarning($"Couldn't check which app handles Nexus Mods links: {e.Message}");
            }
            _registered = _currentHandler != null && IsOurs(_currentHandler);
        }

        private bool IsOurs(string handler) =>
            handler.IndexOf(_queueFile, StringComparison.OrdinalIgnoreCase) >= 0 ||
            handler.Equals(LinuxDesktopFile, StringComparison.OrdinalIgnoreCase);

        // ---------------------------------------------------------------- register / unregister

        public void Register()
        {
            Error = null;
            try
            {
                Directory.CreateDirectory(_dir);
                var current = QueryOwnHandler();
                if (current == null || !IsOurs(current)) File.WriteAllText(_previousFile, current ?? "");

                if (IsWindows) RegisterWindows();
                else RegisterLinux();
            }
            catch (Exception e)
            {
                Error = "Couldn't set up Nexus Mods links: " + e.Message;
                Plugin.Log.LogWarning(Error);
            }
            Refresh();
            if (_registered != true && Error == null) Error = "Couldn't set up Nexus Mods links (see the log).";
            if (_registered == true) Plugin.Log.LogInfo("Now handling nxm:// links from Nexus Mods.");
        }

        public void Unregister()
        {
            Error = null;
            try
            {
                var previous = PreviousHandler;
                if (IsWindows)
                {
                    if (previous != null && !IsOurs(previous))
                        Run("reg", $"add {WinKey}\\shell\\open\\command /ve /t REG_SZ /d {QuoteArg(previous)} /f");
                    else
                        Run("reg", $"delete {WinKey} /f");
                }
                else
                {
                    if (previous != null && !IsOurs(previous))
                        Run("xdg-mime", $"default {previous} x-scheme-handler/nxm");
                    TryDelete(Path.Combine(LinuxApplicationsDir, LinuxDesktopFile));
                    TryDelete(Path.Combine(_dir, "nxm-handler.sh"));
                }
                TryDelete(_previousFile);
            }
            catch (Exception e)
            {
                Error = "Couldn't turn off Nexus Mods links: " + e.Message;
                Plugin.Log.LogWarning(Error);
            }
            Refresh();
            Plugin.Log.LogInfo($"Stopped handling nxm:// links. Now handled by: {_currentHandler ?? "nothing"}.");
        }

        /// <summary>The handler command written to the registry (Windows): appends the quoted link to the queue file.</summary>
        internal string WindowsCommand()
        {
            var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            return $"\"{cmd}\" /d /c echo \"%1\">>\"{_queueFile}\"";
        }

        private void RegisterWindows()
        {
            Run("reg", $"add {WinKey} /ve /t REG_SZ /d \"URL:NXM Protocol\" /f");
            Run("reg", $"add {WinKey} /v \"URL Protocol\" /t REG_SZ /d \"\" /f");
            Run("reg", $"add {WinKey}\\shell\\open\\command /ve /t REG_SZ /d {QuoteArg(WindowsCommand())} /f");
        }

        private static string LinuxApplicationsDir =>
            Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is string x && x.Length > 0
                ? x
                : Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "~", ".local", "share"), "applications");

        private void RegisterLinux()
        {
            var script = Path.Combine(_dir, "nxm-handler.sh");
            File.WriteAllText(script, "#!/bin/sh\nprintf '%s\\n' \"$1\" >> '" + _queueFile.Replace("'", "'\\''") + "'\n");
            Run("chmod", $"+x {QuoteArg(script)}");

            Directory.CreateDirectory(LinuxApplicationsDir);
            File.WriteAllText(Path.Combine(LinuxApplicationsDir, LinuxDesktopFile),
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=In-Game Mod Manager (Valheim)\n" +
                "NoDisplay=true\n" +
                $"Exec=\"{script}\" %u\n" +
                "MimeType=x-scheme-handler/nxm;\n");
            Run("xdg-mime", $"default {LinuxDesktopFile} x-scheme-handler/nxm");
        }

        /// <summary>The effective handler (on Windows including machine-wide registrations).</summary>
        private string QueryHandler() =>
            IsWindows ? QueryRegDefault(@"HKCR\nxm\shell\open\command") : NullIfEmpty(Run("xdg-mime", "query default x-scheme-handler/nxm")?.Trim());

        /// <summary>The per-user handler, which is the one this mod replaces and later restores.</summary>
        private string QueryOwnHandler() =>
            IsWindows ? QueryRegDefault(WinKey + @"\shell\open\command") : NullIfEmpty(Run("xdg-mime", "query default x-scheme-handler/nxm")?.Trim());

        private static string QueryRegDefault(string key)
        {
            var output = Run("reg", $"query \"{key}\" /ve", throwOnError: false);
            if (output == null) return null;
            foreach (var line in output.Split('\n'))
            {
                var i = line.IndexOf("REG_SZ", StringComparison.Ordinal);
                if (i < 0) i = line.IndexOf("REG_EXPAND_SZ", StringComparison.Ordinal);
                if (i < 0) continue;
                var rest = line.Substring(i).Trim();
                var space = rest.IndexOf(' ');
                return space < 0 ? null : NullIfEmpty(rest.Substring(space).Trim());
            }
            return null;
        }

        // ---------------------------------------------------------------- queue

        /// <summary>Links clicked since the last call (checked at most once a second).</summary>
        public List<NxmLink> TakeQueued()
        {
            var links = new List<NxmLink>();
            if (Time.realtimeSinceStartup < _nextPoll) return links;
            _nextPoll = Time.realtimeSinceStartup + 1f;
            if (!File.Exists(_queueFile)) return links;

            // Move the file aside first so a link written while we read lands in a fresh file.
            var taken = _queueFile + ".reading";
            try
            {
                TryDelete(taken);
                File.Move(_queueFile, taken);
                var seen = new HashSet<string>();
                foreach (var line in File.ReadAllLines(taken))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var link = NxmLink.Parse(line);
                    if (link == null)
                    {
                        Plugin.Log.LogWarning($"Ignoring a link that isn't a Nexus Mods download link: {line.Trim()}");
                        continue;
                    }
                    if (seen.Add($"{link.Game}/{link.ModId}/{link.FileId}")) links.Add(link);
                }
                File.Delete(taken);
            }
            catch (IOException e)
            {
                Plugin.Log.LogDebug($"Couldn't read queued nxm links yet: {e.Message}");
            }
            return links;
        }

        // ---------------------------------------------------------------- helpers

        private static string NullIfEmpty(string s) => string.IsNullOrEmpty(s) ? null : s;

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
        }

        /// <summary>Quotes one argument for a Windows command line (backslashes before quotes doubled, quotes escaped).</summary>
        internal static string QuoteArg(string s)
        {
            var sb = new System.Text.StringBuilder("\"");
            int backslashes = 0;
            foreach (var c in s)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1).Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes).Append(c);
                }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        /// <summary>
        /// The game runs with BepInEx preloaded (LD_PRELOAD) and Steam's runtime libraries first in LD_LIBRARY_PATH.
        /// System tools like xdg-mime can fail with those, so they get the system's own environment instead.
        /// </summary>
        private static void CleanLinuxEnvironment(ProcessStartInfo psi)
        {
            var env = psi.EnvironmentVariables;
            env.Remove("LD_PRELOAD");
            var system = Environment.GetEnvironmentVariable("SYSTEM_LD_LIBRARY_PATH");
            if (!string.IsNullOrEmpty(system)) env["LD_LIBRARY_PATH"] = system;
            else env.Remove("LD_LIBRARY_PATH");
        }

        private static string Run(string file, string args, bool throwOnError = true)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (!IsWindows) CleanLinuxEnvironment(psi);
            using (var p = Process.Start(psi))
            {
                var output = p.StandardOutput.ReadToEnd();
                var error = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } }
                if (p.ExitCode != 0)
                {
                    if (!throwOnError) return null;
                    throw new Exception($"{file} failed: {(error.Length > 0 ? error.Trim() : output.Trim())}");
                }
                return output;
            }
        }
    }
}
