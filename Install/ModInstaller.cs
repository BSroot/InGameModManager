using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using BepInEx;
using InGameModBrowser.Shared;
using InGameModBrowser.Thunderstore;
using UnityEngine;
using UnityEngine.Networking;

namespace InGameModBrowser.Install
{
    public enum InstallStatus { NotInstalled, Installed, Installing }

    /// <summary>A resolved install: the requested package plus any missing dependencies, dependencies first.</summary>
    public class InstallPlan
    {
        public PackageInfo Target;
        public List<PackageInfo> Packages = new List<PackageInfo>();
        public List<string> Unresolved = new List<string>();
    }

    /// <summary>
    /// Installs and manages Thunderstore packages in the running BepInEx folder (the r2modman profile when
    /// launched from r2modman), using r2modman's folder layout and keeping its mods.yml in step.
    ///
    /// Mods that were loaded at startup have locked files, so changes to them are queued in
    /// <see cref="PendingChanges"/> and applied by the preloader patcher on the next launch.
    /// Everything else (disabled mods, mods installed this session) is changed immediately.
    /// </summary>
    public partial class ModInstaller
    {
        private static readonly string[] AlwaysPresent = { "denikson-BepInExPack_Valheim" };

        private readonly MonoBehaviour _host;
        private readonly ThunderstoreClient _client;
        private readonly string _downloadDir;
        private readonly string _stagingDir;
        private readonly string _root = Paths.BepInExRootPath;
        private readonly string _modsYml;
        private readonly HashSet<string> _inProgress = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loadedAtStartup;
        private Dictionary<string, InstalledPackage> _installed = new Dictionary<string, InstalledPackage>(StringComparer.OrdinalIgnoreCase);
        private List<PendingChange> _pending = new List<PendingChange>();
        private bool _installedThisSession;

        public bool IsBusy => _inProgress.Count > 0;
        public string CurrentTask { get; private set; }
        public string LastError { get; private set; }
        public bool SyncsWithModManager => _modsYml != null;
        public int PendingCount => _pending.Count;
        public bool RestartRequired => _installedThisSession || _pending.Count > 0;

        public IEnumerable<InstalledPackage> Installed => _installed.Values;

        public ModInstaller(MonoBehaviour host, ThunderstoreClient client, string cacheDir)
        {
            _host = host;
            _client = client;
            _downloadDir = Path.Combine(cacheDir, "downloads");
            _stagingDir = Path.Combine(cacheDir, "staged");
            _modsYml = R2ModmanProfile.FindModsYml(_root);
            if (_modsYml == null)
                Plugin.Log.LogInfo("Not running from an r2modman profile (no mods.yml); mod manager sync is off.");

            try { _pending = PendingChanges.Load(_root); }
            catch (Exception e) { Plugin.Log.LogWarning($"Ignoring unreadable pending changes: {e.Message}"); }

            Refresh();
            _loadedAtStartup = new HashSet<string>(
                _installed.Values.Where(p => p.Enabled).Select(p => p.FullName), StringComparer.OrdinalIgnoreCase);

            SyncModManager(); // picks up anything installed earlier that the mod manager doesn't list yet
        }

        // ---------------------------------------------------------------- state

        public void Refresh()
        {
            _installed = PackageFiles.ReadInstalled(_root)
                .ToDictionary(p => p.FullName, StringComparer.OrdinalIgnoreCase);
            _missing = null;
        }

        public InstallStatus GetStatus(PackageInfo p)
        {
            if (_inProgress.Contains(p.FullName)) return InstallStatus.Installing;
            return IsInstalled(p.FullName) ? InstallStatus.Installed : InstallStatus.NotInstalled;
        }

        public bool IsWorking(string fullName) => _inProgress.Contains(fullName);

        public string InstalledVersion(string fullName) =>
            _installed.TryGetValue(fullName, out var p) ? p.Version : null;

        public PendingChange PendingFor(string fullName) =>
            _pending.FirstOrDefault(c => string.Equals(c.Package, fullName, StringComparison.OrdinalIgnoreCase));

        /// <summary>The catalog entry when it's newer than what's installed.</summary>
        public PackageInfo AvailableUpdate(InstalledPackage p)
        {
            if (NexusModId(p) != null) return null; // installed from Nexus Mods; its updates come from there
            var latest = _client.Find(p.FullName);
            return latest != null && p.Version != null && PackageFiles.CompareVersions(latest.Version, p.Version) > 0
                ? latest
                : null;
        }

        /// <summary>Enabled installed packages that depend on <paramref name="fullName"/>.</summary>
        public List<string> Dependents(string fullName) =>
            _installed.Values
                .Where(p => p.Enabled && p.Dependencies.Any(d =>
                    string.Equals(PackageFiles.FullNameFromDependency(d), fullName, StringComparison.OrdinalIgnoreCase)))
                .Select(p => p.Name)
                .ToList();

        private bool IsInstalled(string fullName) =>
            _installed.ContainsKey(fullName) ||
            AlwaysPresent.Contains(fullName, StringComparer.OrdinalIgnoreCase);

        // ---------------------------------------------------------------- manage installed

        public void Uninstall(string fullName) =>
            Request(new PendingChange { Action = ChangeAction.Uninstall, Package = fullName });

        public void SetEnabled(string fullName, bool enabled) =>
            Request(new PendingChange { Action = enabled ? ChangeAction.Enable : ChangeAction.Disable, Package = fullName });

        public void Update(PackageInfo latest)
        {
            if (!_inProgress.Add(latest.FullName)) return;
            _host.StartCoroutine(UpdateRoutine(latest));
        }

        /// <summary>Drops a queued change (and its staged download).</summary>
        public void CancelPending(string fullName)
        {
            var existing = PendingFor(fullName);
            if (existing == null) return;
            DeleteStaged(existing);
            _pending.Remove(existing);
            SavePending();
        }

        private IEnumerator UpdateRoutine(PackageInfo latest)
        {
            LastError = null;
            Directory.CreateDirectory(_stagingDir);
            var zip = Path.Combine(_stagingDir, $"{latest.FullName}-{latest.Version}.zip");

            CurrentTask = $"Downloading {latest.Name} {latest.Version}…";
            string error = null;
            yield return Download(latest.DownloadUrl, zip, e => error = e);
            CurrentTask = null;
            _inProgress.Remove(latest.FullName);

            if (error != null)
            {
                Fail($"Download of {latest.FullName} failed: {error}");
                yield break;
            }

            Request(new PendingChange { Action = ChangeAction.Update, Package = latest.FullName, Version = latest.Version, Zip = zip });
        }

        /// <summary>Applies a change now if the mod's files aren't locked, otherwise queues it for the next launch.</summary>
        private void Request(PendingChange change)
        {
            LastError = null;
            CancelPending(change.Package); // one change per package; the newest wins

            var locked = _loadedAtStartup.Contains(change.Package);

            // Toggling a loaded mod back to the state it started in just cancels the queued toggle.
            if (locked && change.Action == ChangeAction.Enable)
                return;

            if (!locked)
            {
                try
                {
                    PendingChanges.Apply(_root, change, Plugin.Log.LogWarning);
                    Plugin.Log.LogInfo($"{change.Action} {change.Package}: done");
                    if (change.Action != ChangeAction.Disable && change.Action != ChangeAction.Uninstall)
                        _installedThisSession = true; // new or re-enabled files only load after a restart
                }
                catch (Exception e)
                {
                    Fail($"Could not {change.Action} {change.Package}: {e.Message}");
                }
                Refresh();
                return;
            }

            _pending.Add(change);
            SavePending();
            Plugin.Log.LogInfo($"{change.Action} {change.Package}: queued for next launch");
        }

        private void SavePending()
        {
            try { PendingChanges.Save(_root, _pending); }
            catch (Exception e) { Fail($"Could not save pending changes: {e.Message}"); }
        }

        private static void DeleteStaged(PendingChange c)
        {
            if (c.Zip == null) return;
            try { if (File.Exists(c.Zip)) File.Delete(c.Zip); } catch (IOException) { }
        }

        // ---------------------------------------------------------------- install new

        public InstallPlan Plan(PackageInfo target)
        {
            var plan = new InstallPlan { Target = target };
            Visit(target, plan, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return plan;
        }

        private void Visit(PackageInfo p, InstallPlan plan, HashSet<string> visited)
        {
            if (!visited.Add(p.FullName)) return;

            foreach (var dep in p.Dependencies)
            {
                var depName = PackageFiles.FullNameFromDependency(dep);
                if (IsInstalled(depName) || visited.Contains(depName)) continue;

                var depPkg = _client.Find(depName);
                if (depPkg == null) plan.Unresolved.Add(dep);
                else Visit(depPkg, plan, visited);
            }

            if (!IsInstalled(p.FullName))
                plan.Packages.Add(p); // post-order: dependencies land before dependents
        }

        public void Install(InstallPlan plan)
        {
            if (plan.Packages.Count == 0) return;
            foreach (var p in plan.Packages) _inProgress.Add(p.FullName);
            _host.StartCoroutine(InstallRoutine(plan));
        }

        private IEnumerator InstallRoutine(InstallPlan plan)
        {
            LastError = null;
            Directory.CreateDirectory(_downloadDir);

            foreach (var p in plan.Packages)
            {
                var zipPath = Path.Combine(_downloadDir, $"{p.FullName}-{p.Version}.zip");
                CurrentTask = $"Downloading {p.Name} {p.Version}…";

                string error = null;
                yield return Download(p.DownloadUrl, zipPath, e => error = e);
                if (error != null)
                {
                    AbortInstall(plan, $"Download of {p.FullName} failed: {error}");
                    yield break;
                }

                CurrentTask = $"Installing {p.Name}…";
                Exception failure = null;
                var done = 0;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { PackageFiles.Extract(zipPath, p.FullName, _root); }
                    catch (Exception e) { failure = e; }
                    finally { Interlocked.Exchange(ref done, 1); }
                });
                while (Volatile.Read(ref done) == 0)
                    yield return null;

                try { File.Delete(zipPath); } catch (IOException) { }

                if (failure != null)
                {
                    Plugin.Log.LogError(failure);
                    AbortInstall(plan, $"Installing {p.FullName} failed: {failure.Message}");
                    yield break;
                }

                _inProgress.Remove(p.FullName);
                _installedThisSession = true;
                Plugin.Log.LogInfo($"Installed {p.FullName} {p.Version}");
            }

            CurrentTask = null;
            Refresh();
            SyncModManager();
        }

        // ---------------------------------------------------------------- import a local zip

        /// <summary>Dependencies listed in a manifest that aren't installed; Found = available on Thunderstore.</summary>
        public List<(string Dependency, bool Found)> MissingDependencies(PackageManifest manifest) =>
            (manifest?.Dependencies ?? new List<string>())
                .Where(d => !string.IsNullOrEmpty(d))
                .Where(d => !IsInstalled(PackageFiles.FullNameFromDependency(d)))
                .Select(d => (d, _client.Find(PackageFiles.FullNameFromDependency(d)) != null))
                .ToList();

        /// <summary>An installed package with the same mod name but a different author (would load twice).</summary>
        public InstalledPackage SameModOtherAuthor(string owner, string name) =>
            _installed.Values.FirstOrDefault(p =>
                PackageFiles.TrySplitFullName(p.FullName, out var o, out var n) &&
                string.Equals(n, name, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(o, owner, StringComparison.OrdinalIgnoreCase));

        public bool IsInstalledPackage(string fullName) => _installed.ContainsKey(fullName);

        private static readonly System.Text.RegularExpressions.Regex NexusUrl =
            new System.Text.RegularExpressions.Regex(@"nexusmods\.com/valheim/mods/(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>The Nexus Mods mod id when this package was installed from Nexus Mods (recorded as its website).</summary>
        public static int? NexusModId(InstalledPackage p)
        {
            var m = NexusUrl.Match(p?.WebsiteUrl ?? "");
            return m.Success && int.TryParse(m.Groups[1].Value, out var id) ? id : (int?)null;
        }

        public InstalledPackage FindNexusInstall(int modId) =>
            _installed.Values.FirstOrDefault(p => NexusModId(p) == modId);

        /// <summary>
        /// The installed copy of a Nexus Mods mod: one installed from Nexus Mods, or the same mod installed another way
        /// (usually from Thunderstore). Thunderstore copies are matched by name: "Epic Loot" = EpicLoot, and when the
        /// uploader is also the package owner, "Jotunn the Valheim Library" = ValheimModding-Jotunn. Whole words only,
        /// so the old "JotunnLib" doesn't match Jotunn.
        /// </summary>
        public InstalledPackage FindInstalledCopy(Nexus.NexusMod mod)
        {
            var fromNexus = FindNexusInstall(mod.ModId);
            if (fromNexus != null) return fromNexus;

            var owners = new[] { mod.Uploader?.Name, mod.Author }.Select(Squash).Where(o => o.Length > 0).ToList();
            var words = (mod.Name ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(Squash).Where(w => w.Length > 0).ToList();
            var whole = string.Concat(words);
            if (whole.Length == 0) return null;

            InstalledPackage prefixMatch = null;
            foreach (var p in _installed.Values)
            {
                if (NexusModId(p) != null) continue; // from a different Nexus mod
                var name = Squash(p.Name);
                if (name.Length == 0) continue;
                if (name == whole) return p;

                if (prefixMatch == null && owners.Contains(Squash(p.Owner)))
                {
                    var prefix = "";
                    foreach (var w in words.Take(words.Count - 1))
                    {
                        prefix += w;
                        if (prefix == name) { prefixMatch = p; break; }
                        if (prefix.Length >= name.Length) break;
                    }
                }
            }
            return prefixMatch;
        }

        /// <summary>Lower case letters and digits only: "Valheim Modding" and "ValheimModding" compare equal.</summary>
        private static string Squash(string s) =>
            new string((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        /// <summary>
        /// An installed package (other than <paramref name="except"/>) that ships one of these .dll files: the same
        /// mod installed under another name, e.g. once from Thunderstore and once from Nexus Mods.
        /// </summary>
        public InstalledPackage FindByDlls(IEnumerable<string> dlls, string except = null)
        {
            var wanted = new HashSet<string>(dlls ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0) return null;
            foreach (var p in _installed.Values)
            {
                if (string.Equals(p.FullName, except, StringComparison.OrdinalIgnoreCase)) continue;
                var dir = Path.Combine(Paths.PluginPath, p.FullName);
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir, "*.dll*", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(PackageFiles.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                        name = name.Substring(0, name.Length - PackageFiles.DisabledSuffix.Length);
                    if (wanted.Contains(name)) return p;
                }
            }
            return null;
        }

        /// <summary>
        /// Installs a mod from a zip on disk (like r2modman's "Import local mod"). Replacing an installed mod goes
        /// through the same path as an update, so a loaded mod is swapped on the next launch. The user's zip is
        /// never modified or deleted.
        /// </summary>
        public void ImportLocal(string zipPath, PackageFiles.ZipInfo info, string owner, bool installDependencies, bool deleteZipWhenDone = false)
        {
            LastError = null;
            void Fail(string message)
            {
                if (deleteZipWhenDone) TryDeleteFile(zipPath); // our own download; the player's zip is never deleted
                this.Fail(message);
            }

            if (info?.Manifest == null || info.Error != null) { Fail(info?.Error ?? "Not a mod package."); return; }
            if (string.IsNullOrEmpty(owner) || !PackageFiles.ValidNamePart.IsMatch(owner))
            {
                Fail("The author name may only use letters, digits and _.");
                return;
            }

            var name = info.Manifest.Name;
            var version = info.Manifest.Version ?? "0.0.0";
            var fullName = $"{owner}-{name}";
            var other = SameModOtherAuthor(owner, name);
            if (other != null)
            {
                Fail($"{other.FullName} is already installed. Uninstall it first, or import with the author \"{other.Owner}\" to replace it.");
                return;
            }
            if (!PackageFiles.ValidNamePart.IsMatch(name ?? ""))
            {
                Fail("The mod name may only use letters, digits and _.");
                return;
            }
            if (!_inProgress.Add(fullName)) { Fail($"{fullName} is already being installed."); return; }

            _host.StartCoroutine(ImportRoutine(zipPath, info, fullName, version, installDependencies, deleteZipWhenDone));
        }

        private IEnumerator ImportRoutine(string zipPath, PackageFiles.ZipInfo info, string fullName, string version, bool installDependencies, bool deleteZipWhenDone)
        {
            CurrentTask = $"Importing {info.Manifest.Name} {version}…";
            yield return null;

            if (info.IsLoose || info.RewriteManifest)
            {
                // No manifest.json (or one to replace): install a copy with ours, so the mod is managed like any other package.
                Exception failure = null;
                var managed = Path.Combine(_downloadDir, $"{fullName}-{version}-managed.zip");
                var source = zipPath;
                var done = 0;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        Directory.CreateDirectory(_downloadDir);
                        PackageFiles.WriteManagedCopy(source, managed, info.StripPrefix, info.Manifest);
                    }
                    catch (Exception e) { failure = e; }
                    finally { Interlocked.Exchange(ref done, 1); }
                });
                while (Volatile.Read(ref done) == 0)
                    yield return null;

                if (deleteZipWhenDone) TryDeleteFile(zipPath);
                if (failure != null)
                {
                    _inProgress.Remove(fullName);
                    Plugin.Log.LogError(failure);
                    Fail($"Importing {fullName} failed: {failure.Message}");
                    yield break;
                }
                zipPath = managed;
                deleteZipWhenDone = true;
            }

            if (_installed.ContainsKey(fullName))
            {
                // Replace: stage a private copy, then reuse the update path (queued if the mod is loaded).
                string staged = null;
                try
                {
                    Directory.CreateDirectory(_stagingDir);
                    staged = Path.Combine(_stagingDir, $"{fullName}-{version}-local.zip");
                    File.Copy(zipPath, staged, overwrite: true);
                }
                catch (Exception e)
                {
                    _inProgress.Remove(fullName);
                    if (deleteZipWhenDone) TryDeleteFile(zipPath);
                    Fail($"Could not copy {Path.GetFileName(zipPath)}: {e.Message}");
                    yield break;
                }
                if (deleteZipWhenDone) TryDeleteFile(zipPath);
                _inProgress.Remove(fullName);
                CurrentTask = null;
                Request(new PendingChange
                {
                    Action = ChangeAction.Update, Package = fullName, Version = version, Zip = staged, StripPrefix = info.StripPrefix,
                });
            }
            else
            {
                Exception failure = null;
                var done = 0;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { PackageFiles.Extract(zipPath, fullName, _root, info.StripPrefix); }
                    catch (Exception e) { failure = e; }
                    finally { Interlocked.Exchange(ref done, 1); }
                });
                while (Volatile.Read(ref done) == 0)
                    yield return null;

                if (deleteZipWhenDone) TryDeleteFile(zipPath);
                _inProgress.Remove(fullName);
                CurrentTask = null;
                if (failure != null)
                {
                    Plugin.Log.LogError(failure);
                    Fail($"Importing {fullName} failed: {failure.Message}");
                    Refresh();
                    yield break;
                }
                _installedThisSession = true;
                Plugin.Log.LogInfo($"Imported {fullName} {version} from {zipPath}");
                Refresh();
                SyncModManager();
            }

            if (installDependencies)
                InstallDependencies(fullName, info.Manifest.Dependencies);
        }

        /// <summary>Installs from Thunderstore whichever of these dependencies (and their own) aren't installed.</summary>
        private void InstallDependencies(string fullName, IEnumerable<string> dependencies)
        {
            var plan = new InstallPlan();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullName };
            foreach (var dep in dependencies ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrEmpty(dep)) continue;
                var depName = PackageFiles.FullNameFromDependency(dep);
                if (IsInstalled(depName) || visited.Contains(depName)) continue;
                var pkg = _client.Find(depName);
                if (pkg == null) plan.Unresolved.Add(dep);
                else Visit(pkg, plan, visited);
            }
            if (plan.Unresolved.Count > 0)
                Plugin.Log.LogWarning($"{fullName}: dependencies not found on Thunderstore: {string.Join(", ", plan.Unresolved)}");
            Install(plan);
        }

        // ---------------------------------------------------------------- missing dependencies of installed mods

        private Dictionary<string, List<(string Dependency, bool Found)>> _missing;
        private int _missingRevision = -1;

        /// <summary>
        /// Dependencies of an installed mod that aren't installed (Found = available on Thunderstore). Worked out once
        /// per change to the installed list or the Thunderstore catalog, not every frame.
        /// </summary>
        public List<(string Dependency, bool Found)> MissingFor(InstalledPackage p)
        {
            if (_missing == null || _missingRevision != _client.Revision)
            {
                _missing = new Dictionary<string, List<(string, bool)>>(StringComparer.OrdinalIgnoreCase);
                _missingRevision = _client.Revision;
            }
            if (!_missing.TryGetValue(p.FullName, out var list))
            {
                list = p.Dependencies
                    .Where(d => !string.IsNullOrEmpty(d))
                    .Where(d => !IsInstalled(PackageFiles.FullNameFromDependency(d)))
                    .Select(d => (d, _client.Find(PackageFiles.FullNameFromDependency(d)) != null))
                    .ToList();
                _missing[p.FullName] = list;
            }
            return list;
        }

        /// <summary>True while any of these dependencies is being downloaded.</summary>
        public bool AnyWorking(IEnumerable<(string Dependency, bool Found)> missing) =>
            missing.Any(m => _inProgress.Contains(PackageFiles.FullNameFromDependency(m.Dependency)));

        public void InstallMissing(InstalledPackage p) => InstallDependencies(p.FullName, p.Dependencies);

        private void AbortInstall(InstallPlan plan, string message)
        {
            foreach (var p in plan.Packages) _inProgress.Remove(p.FullName);
            Fail(message);
            Refresh();
            SyncModManager(); // record whatever finished installing before the failure
        }

        // ---------------------------------------------------------------- helpers

        private static IEnumerator Download(string url, string path, Action<string> onError)
        {
            using (var req = UnityWebRequest.Get(url))
            {
                req.downloadHandler = new DownloadHandlerFile(path) { removeFileOnAbort = true };
                req.SetRequestHeader("User-Agent", ThunderstoreClient.UserAgent);
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                    onError(req.error);
            }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        private void Fail(string message)
        {
            LastError = message;
            CurrentTask = null;
            Plugin.Log.LogError(message);
        }

        /// <summary>Adds any plugin folders missing from r2modman's mods.yml.</summary>
        public void SyncModManager()
        {
            if (_modsYml == null) return;
            try
            {
                var added = R2ModmanProfile.Sync(_modsYml, Paths.PluginPath, Plugin.Log.LogWarning);
                if (added.Count > 0)
                    Plugin.Log.LogInfo($"Added to r2modman's mod list: {string.Join(", ", added)}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Could not update r2modman's mods.yml: {e}");
            }
        }

        public enum RestartMode { Auto, QuitOnly }

        /// <summary>False when the Restart button will only quit (QuitOnly, or a platform we can't relaunch on).</summary>
        public static bool CanRelaunch =>
            Plugin.Instance.RestartBehaviour.Value == RestartMode.Auto &&
            GamePlatform.Current != PlatformKind.Unknown;

        /// <summary>Relaunching works but hasn't been confirmed on this platform.</summary>
        public static bool RelaunchIsExperimental =>
            GamePlatform.Current == PlatformKind.Proton || GamePlatform.Current == PlatformKind.MacOS;

        /// <summary>
        /// Relaunches Valheim with the same arguments (keeps r2modman's doorstop args), then quits.
        /// How BepInEx gets loaded differs per platform, so the new process's environment is prepared to match.
        /// </summary>
        public static void RestartGame()
        {
            if (!CanRelaunch)
            {
                Plugin.Log.LogInfo($"Quitting (restart mode {Plugin.Instance.RestartBehaviour.Value}, {GamePlatform.Describe(GamePlatform.Current)}); relaunch from the mod manager.");
                Application.Quit();
                return;
            }

            try
            {
                var platform = GamePlatform.Current;
                var args = Environment.GetCommandLineArgs();
                var exe = GameExecutable(platform);
                var argLine = string.Join(" ", args.Skip(1).Select(Quote));
                Plugin.Log.LogInfo($"Restarting on {GamePlatform.Describe(platform)}: \"{exe}\" {argLine}");
                var psi = new ProcessStartInfo(exe, argLine)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(exe),
                };
                var env = psi.EnvironmentVariables;

                if (platform == PlatformKind.Windows || platform == PlatformKind.Proton)
                {
                    // Windows Doorstop is configured by doorstop_config.ini / command-line args; its DOORSTOP_*
                    // variables only describe this process. DOORSTOP_INITIALIZED in particular makes a child think
                    // it was already injected and skip BepInEx, so drop them all (confirmed working on Windows).
                    var cleared = env.Keys.Cast<string>().Where(k => k.StartsWith("DOORSTOP_", StringComparison.OrdinalIgnoreCase)).ToList();
                    foreach (var key in cleared) env.Remove(key);
                    Plugin.Log.LogInfo($"Cleared inherited env vars: {string.Join(", ", cleared)}");
                }
                else
                {
                    // Linux/macOS Doorstop is configured through the environment (LD_PRELOAD / DYLD_INSERT_LIBRARIES
                    // plus DOORSTOP_ENABLED / DOORSTOP_TARGET_ASSEMBLY). Keep all of it; only drop the "already
                    // injected" marker.
                    env.Remove("DOORSTOP_INITIALIZED");
                    EnsureUnixDoorstop(env, platform);
                }

                // The new game applies queued uninstalls before this one has finished closing; tell it to wait.
                env[PendingChanges.WaitPidVariable] = Process.GetCurrentProcess().Id.ToString();

                Process.Start(psi);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Relaunch failed, quitting instead (start Valheim again from the mod manager): {e}");
            }
            Application.Quit();
        }

        private static string GameExecutable(PlatformKind platform)
        {
            string exe = null;
            try { exe = Process.GetCurrentProcess().MainModule.FileName; } catch (Exception) { }

            if (platform == PlatformKind.Linux &&
                (exe == null || !File.Exists(exe) || !Path.GetFileName(exe).StartsWith("valheim", StringComparison.OrdinalIgnoreCase)))
            {
                var native = Path.Combine(Paths.GameRootPath, "valheim.x86_64");
                if (File.Exists(native)) exe = native;
            }
            return exe ?? Paths.ExecutablePath;
        }

        /// <summary>
        /// Doorstop may have removed its preload entry from this process's environment after loading.
        /// Put back what a fresh launch needs if it's missing, so the relaunched game still loads BepInEx.
        /// </summary>
        private static void EnsureUnixDoorstop(System.Collections.Specialized.StringDictionary env, PlatformKind platform)
        {
            var preloadVar = platform == PlatformKind.MacOS ? "DYLD_INSERT_LIBRARIES" : "LD_PRELOAD";
            var preload = env[preloadVar] ?? "";
            if (preload.IndexOf("doorstop", StringComparison.OrdinalIgnoreCase) < 0)
            {
                var lib = FindDoorstopLibrary(platform);
                if (lib != null)
                {
                    env[preloadVar] = preload.Length > 0 ? lib + ":" + preload : lib;
                    Plugin.Log.LogInfo($"Restored {preloadVar} with {lib}");
                }
                else
                {
                    Plugin.Log.LogWarning($"{preloadVar} has no Doorstop library and none was found; the relaunched game may start without mods.");
                }
            }

            if (string.IsNullOrEmpty(env["DOORSTOP_ENABLED"])) env["DOORSTOP_ENABLED"] = "1";
            if (string.IsNullOrEmpty(env["DOORSTOP_TARGET_ASSEMBLY"]))
                env["DOORSTOP_TARGET_ASSEMBLY"] = Path.Combine(Path.Combine(Paths.BepInExRootPath, "core"), "BepInEx.Preloader.dll");
        }

        private static string FindDoorstopLibrary(PlatformKind platform)
        {
            var pattern = platform == PlatformKind.MacOS ? "libdoorstop*.dylib" : "libdoorstop*.so";
            var profileRoot = Path.GetDirectoryName(Paths.BepInExRootPath);
            foreach (var dir in new[] { profileRoot, Paths.GameRootPath }.Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d)).Distinct())
            {
                try
                {
                    var hit = Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly).FirstOrDefault()
                              ?? Directory.GetFiles(dir, pattern, SearchOption.AllDirectories).FirstOrDefault();
                    if (hit != null) return hit;
                }
                catch (Exception) { }
            }
            return null;
        }

        private static string Quote(string a) =>
            a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\"";
    }
}
