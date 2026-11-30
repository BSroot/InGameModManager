using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;

namespace InGameModBrowser.Shared
{
    public static class ChangeAction
    {
        public const string Uninstall = "uninstall";
        public const string Disable = "disable";
        public const string Enable = "enable";
        public const string Update = "update";
    }

    [DataContract]
    public class PendingChange
    {
        [DataMember(Name = "action")] public string Action;
        [DataMember(Name = "package")] public string Package;
        [DataMember(Name = "version", EmitDefaultValue = false)] public string Version; // update: target version
        [DataMember(Name = "zip", EmitDefaultValue = false)] public string Zip;         // update: staged download
        [DataMember(Name = "attempts", EmitDefaultValue = false)] public int Attempts;  // launches that failed to apply it
        [DataMember(Name = "strip", EmitDefaultValue = false)] public string StripPrefix; // update from a zip with a wrapper folder
    }

    [DataContract]
    internal class PendingFile
    {
        [DataMember(Name = "changes")] public List<PendingChange> Changes;
    }

    /// <summary>
    /// Changes to mods whose files are locked because they're loaded. They're saved to
    /// BepInEx/InGameModManager.pending.json and applied by the preloader patcher on the next launch,
    /// before any plugin is loaded.
    /// </summary>
    public static class PendingChanges
    {
        public const string FileName = "InGameModManager.pending.json";
        private const string LegacyFileName = "InGameModBrowser.pending.json"; // pre-release name

        public static string FilePath(string bepInExRoot) => Path.Combine(bepInExRoot, FileName);

        public static List<PendingChange> Load(string bepInExRoot)
        {
            var path = FilePath(bepInExRoot);
            var legacy = Path.Combine(bepInExRoot, LegacyFileName);
            if (!File.Exists(path) && File.Exists(legacy))
            {
                try { File.Move(legacy, path); } catch (IOException) { path = legacy; }
            }
            if (!File.Exists(path)) return new List<PendingChange>();
            using (var fs = File.OpenRead(path))
            {
                var file = (PendingFile)new DataContractJsonSerializer(typeof(PendingFile)).ReadObject(fs);
                return file?.Changes?.Where(c => c?.Package != null && c.Action != null).ToList() ?? new List<PendingChange>();
            }
        }

        public static void Save(string bepInExRoot, List<PendingChange> changes)
        {
            var path = FilePath(bepInExRoot);
            if (changes.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            var tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
                new DataContractJsonSerializer(typeof(PendingFile)).WriteObject(fs, new PendingFile { Changes = changes });
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>
        /// Set by the in-game Restart button to the old game's process id. The new process waits for it to
        /// exit, because until then the old process still holds the mod DLLs open.
        /// </summary>
        public const string WaitPidVariable = "INGAMEMODMANAGER_WAIT_PID";

        /// <summary>A change that keeps failing is dropped after this many launches.</summary>
        public const int MaxAttempts = 5;

        /// <summary>
        /// Applies every queued change. A change that fails because files are still in use is retried for a few
        /// seconds, then kept for the next launch (up to <see cref="MaxAttempts"/>) instead of being lost.
        /// </summary>
        public static void ApplyAll(string bepInExRoot, Action<string> info, Action<string> warn)
        {
            List<PendingChange> changes;
            try { changes = Load(bepInExRoot); }
            catch (Exception e)
            {
                warn($"Discarding unreadable {FileName}: {e.Message}");
                File.Delete(FilePath(bepInExRoot));
                return;
            }
            if (changes.Count == 0) return;

            WaitForPreviousGame(info, warn);

            var remaining = new List<PendingChange>();
            foreach (var c in changes)
            {
                Exception last = null;
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        Apply(bepInExRoot, c, warn);
                        last = null;
                        break;
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        last = e;
                        Thread.Sleep(500);
                    }
                    catch (Exception e)
                    {
                        last = e;
                        break;
                    }
                }

                if (last == null)
                {
                    info($"Applied pending {c.Action} of {c.Package}{(c.Version != null ? " " + c.Version : "")}");
                    continue;
                }

                c.Attempts++;
                if (c.Attempts < MaxAttempts && (last is IOException || last is UnauthorizedAccessException))
                {
                    warn($"Could not {c.Action} {c.Package} yet ({last.Message}); will retry next launch ({c.Attempts}/{MaxAttempts}).");
                    remaining.Add(c);
                }
                else
                {
                    warn($"Giving up on {c.Action} of {c.Package}: {last.Message}");
                }
            }
            Save(bepInExRoot, remaining);
        }

        private static void WaitForPreviousGame(Action<string> info, Action<string> warn)
        {
            var value = Environment.GetEnvironmentVariable(WaitPidVariable);
            Environment.SetEnvironmentVariable(WaitPidVariable, null); // don't pass it on to any later restart
            if (!int.TryParse(value, out var pid) || pid == System.Diagnostics.Process.GetCurrentProcess().Id) return;
            try
            {
                using (var old = System.Diagnostics.Process.GetProcessById(pid))
                {
                    info($"Waiting for the previous game process ({pid}) to exit before changing mods…");
                    if (!old.WaitForExit(60000)) warn("Previous game process is still running; some files may be in use.");
                }
            }
            catch (ArgumentException) { } // already gone
            catch (Exception e) { warn($"Could not wait for previous game process: {e.Message}"); }
        }

        /// <summary>Performs one change on disk and mirrors it into r2modman's mods.yml when present.</summary>
        public static void Apply(string bepInExRoot, PendingChange c, Action<string> warn)
        {
            var modsYml = R2ModmanProfile.FindModsYml(bepInExRoot);
            switch (c.Action)
            {
                case ChangeAction.Uninstall:
                    PackageFiles.Delete(bepInExRoot, c.Package);
                    if (modsYml != null) R2ModmanProfile.RemoveEntry(modsYml, c.Package);
                    break;

                case ChangeAction.Disable:
                case ChangeAction.Enable:
                    var enable = c.Action == ChangeAction.Enable;
                    PackageFiles.SetEnabled(bepInExRoot, c.Package, enable);
                    if (modsYml != null) R2ModmanProfile.SetEnabled(modsYml, c.Package, enable);
                    break;

                case ChangeAction.Update:
                    if (c.Zip == null || !File.Exists(c.Zip))
                        throw new FileNotFoundException("Staged download is missing", c.Zip);
                    PackageFiles.Delete(bepInExRoot, c.Package);
                    PackageFiles.Extract(c.Zip, c.Package, bepInExRoot, c.StripPrefix);
                    File.Delete(c.Zip);
                    if (modsYml != null)
                    {
                        R2ModmanProfile.RemoveEntry(modsYml, c.Package);
                        R2ModmanProfile.Sync(modsYml, Path.Combine(bepInExRoot, "plugins"), warn);
                    }
                    break;

                default:
                    throw new InvalidOperationException($"Unknown action '{c.Action}'");
            }
        }
    }
}
