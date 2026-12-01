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
                        SetLinuxDefault(previous);
                    else if (ReadMimeAppsDefault("x-scheme-handler/nxm") == LinuxDesktopFile)
                        WriteMimeAppsDefault("x-scheme-handler/nxm", null);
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

            Directory.CreateDirectory(LinuxApplicationsDir);
            File.WriteAllText(Path.Combine(LinuxApplicationsDir, LinuxDesktopFile),
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=In-Game Mod Manager (Valheim)\n" +
                "NoDisplay=true\n" +
                $"Exec=/bin/sh \"{DesktopExecEscape(script)}\" %u\n" + // run through sh, so the script needn't be executable
                "MimeType=x-scheme-handler/nxm;\n");
            SetLinuxDefault(LinuxDesktopFile);
        }

        /// <summary>Makes <paramref name="desktopFile"/> the nxm handler: xdg-mime if it works, else mimeapps.list directly.</summary>
        private static void SetLinuxDefault(string desktopFile)
        {
            try
            {
                Run("xdg-mime", $"default {desktopFile} x-scheme-handler/nxm");
                if (QueryLinuxHandler() == desktopFile) return;
            }
            catch (Exception e)
            {
                Plugin.Log.LogInfo($"xdg-mime couldn't set the nxm handler ({e.Message}); writing mimeapps.list directly.");
            }
            WriteMimeAppsDefault("x-scheme-handler/nxm", desktopFile);
        }

        /// <summary>Sets (or with null, removes) a default in the user's ~/.config/mimeapps.list.</summary>
        private static void WriteMimeAppsDefault(string mimeType, string desktopFile)
        {
            var home = Environment.GetEnvironmentVariable("HOME") ?? "";
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config)) config = Path.Combine(home, ".config");
            var file = Path.Combine(config, "mimeapps.list");

            var lines = new List<string>();
            var inDefaults = false;
            foreach (var line in File.Exists(file) ? File.ReadAllLines(file) : new string[0])
            {
                var t = line.Trim();
                if (t.StartsWith("[")) inDefaults = t == "[Default Applications]";
                else if (inDefaults && t.StartsWith(mimeType + "=", StringComparison.Ordinal)) continue; // drop the old default
                lines.Add(line);
            }
            if (desktopFile != null)
            {
                var section = lines.FindIndex(l => l.Trim() == "[Default Applications]");
                if (section < 0)
                {
                    if (lines.Count > 0 && lines[lines.Count - 1].Trim().Length > 0) lines.Add("");
                    lines.Add("[Default Applications]");
                    section = lines.Count - 1;
                }
                lines.Insert(section + 1, $"{mimeType}={desktopFile}");
            }
            Directory.CreateDirectory(config);
            File.WriteAllText(file, string.Join("\n", lines) + "\n");
        }

        /// <summary>Escapes a path for a quoted argument in a .desktop Exec line.</summary>
        private static string DesktopExecEscape(string s) =>
            s.Replace("\\", "\\\\\\\\").Replace("\"", "\\\\\"").Replace("`", "\\\\`").Replace("$", "\\\\$");

        /// <summary>The effective handler (on Windows including machine-wide registrations).</summary>
        private string QueryHandler() =>
            IsWindows ? QueryRegDefault(@"HKCR\nxm\shell\open\command") : QueryLinuxHandler();

        /// <summary>The per-user handler, which is the one this mod replaces and later restores.</summary>
        private string QueryOwnHandler() =>
            IsWindows ? QueryRegDefault(WinKey + @"\shell\open\command") : QueryLinuxHandler();

        /// <summary>
        /// The .desktop file that opens nxm links, or null for none. xdg-mime exits with an error when nothing is set
        /// (and on some desktops, such as KDE on Steam Deck, can fail outright), so that's not treated as a failure;
        /// the user's mimeapps.list is read directly as a fallback.
        /// </summary>
        private static string QueryLinuxHandler()
        {
            string fromXdg = null;
            try { fromXdg = NullIfEmpty(Run("xdg-mime", "query default x-scheme-handler/nxm", throwOnError: false)?.Trim()); }
            catch (Exception e) { Plugin.Log.LogDebug($"xdg-mime isn't usable: {e.Message}"); }
            return fromXdg ?? ReadMimeAppsDefault("x-scheme-handler/nxm");
        }

        private static string ReadMimeAppsDefault(string mimeType)
        {
            var home = Environment.GetEnvironmentVariable("HOME") ?? "";
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config)) config = Path.Combine(home, ".config");
            foreach (var file in new[] { Path.Combine(config, "mimeapps.list"), Path.Combine(home, ".local", "share", "applications", "mimeapps.list") })
            {
                try
                {
                    if (!File.Exists(file)) continue;
                    var inDefaults = false;
                    foreach (var raw in File.ReadAllLines(file))
                    {
                        var line = raw.Trim();
                        if (line.StartsWith("[")) { inDefaults = line == "[Default Applications]"; continue; }
                        if (!inDefaults || !line.StartsWith(mimeType + "=", StringComparison.Ordinal)) continue;
                        var value = line.Substring(mimeType.Length + 1).Split(';')[0].Trim();
                        if (value.Length > 0) return value;
                    }
                }
                catch (Exception) { }
            }
            return null;
        }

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
