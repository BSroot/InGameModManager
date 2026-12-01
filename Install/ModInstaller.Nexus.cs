using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using InGameModBrowser.Nexus;
using InGameModBrowser.Shared;

namespace InGameModBrowser.Install
{
    /// <summary>
    /// Installing from Nexus Mods: from the Nexus tab (Premium members only; Nexus hands out API download links to nobody
    /// else), or from the website's "Mod Manager Download" button (nxm:// links, any account).
    /// The file goes through the same path as "Import local mod": plain BepInEx zips get a generated manifest.json
    /// whose website is the Nexus page, which is how the Installed tab later knows to check Nexus for updates.
    /// </summary>
    public partial class ModInstaller
    {
        private static string NexusKey(int modId) => "nexus:" + modId;

        public bool IsWorkingOnNexus(int modId) => _inProgress.Contains(NexusKey(modId));

        public void InstallFromNexus(NexusMod mod, NexusFile file, NexusAuth auth, NexusClient client)
        {
            LastError = null;
            if (file.IsKnownNotZip)
            {
                Fail($"{file.Name} is a {file.Extension} archive. Only .zip files can be installed here; " +
                     "download it on Nexus Mods and install it by hand.");
                return;
            }
            if (!_inProgress.Add(NexusKey(mod.ModId))) return;
            _host.StartCoroutine(NexusRoutine(mod, file, auth, client));
        }

        /// <summary>
        /// Installs the file from an nxm:// link (the "Mod Manager Download" button on nexusmods.com). The link's key
        /// lets any logged-in account download that file, Premium or not.
        /// </summary>
        public void InstallFromNxm(NxmLink link, NexusAuth auth, NexusClient client)
        {
            LastError = null;
            if (!link.IsForValheim)
            {
                Fail($"That Nexus Mods link is for {link.Game}, not Valheim.");
                return;
            }
            if (link.Expired)
            {
                Fail("That Nexus Mods download link has expired. Click \"Mod Manager Download\" on the website again.");
                return;
            }
            if (!NexusAuth.Available || !auth.LoggedIn)
            {
                Fail(NexusAuth.Available
                    ? "Log in with Nexus Mods (Nexus Mods tab) to install from \"Mod Manager Download\" links."
                    : "Installing from \"Mod Manager Download\" links needs a Nexus Mods login, which isn't available in this version yet.");
                return;
            }
            if (!_inProgress.Add(NexusKey(link.ModId))) return;
            _host.StartCoroutine(NxmRoutine(link, auth, client));
        }

        private IEnumerator NxmRoutine(NxmLink link, NexusAuth auth, NexusClient client)
        {
            CurrentTask = $"Looking up Nexus Mods mod {link.ModId}…";
            NexusMod mod = null;
            string error = null;
            yield return client.GetMod(link.ModId, m => mod = m, e => error = e);
            if (error == null)
            {
                yield return client.WaitForFiles(link.ModId);
                error = client.FilesError(link.ModId);
            }
            if (error != null)
            {
                _inProgress.Remove(NexusKey(link.ModId));
                Fail(error);
                yield break;
            }

            var file = client.GetFiles(link.ModId).Find(f => f.FileId == link.FileId)
                       ?? new NexusFile { FileId = link.FileId, Name = mod.Name, Version = mod.Version };
            if (file.IsKnownNotZip)
            {
                _inProgress.Remove(NexusKey(link.ModId));
                Fail($"{file.Name} is a {file.Extension} archive. Only .zip files can be installed here; " +
                     "download it on Nexus Mods and install it by hand.");
                yield break;
            }
            Plugin.Log.LogInfo($"Installing {mod.Name} ({file.Name} {file.Version}) from a Nexus Mods link.");
            yield return NexusRoutine(mod, file, auth, client, link);
        }

        private IEnumerator NexusRoutine(NexusMod mod, NexusFile file, NexusAuth auth, NexusClient client, NxmLink link = null)
        {
            var key = NexusKey(mod.ModId);
            string error = null, token = null, url = null;

            CurrentTask = $"Asking Nexus Mods for {mod.Name}…";
            yield return auth.WithAccessToken(t => token = t, e => error = e);
            if (error == null)
                yield return client.GetDownloadUrl(mod.ModId, file.FileId, token, u => url = u, e => error = e, link);
            if (error != null)
            {
                _inProgress.Remove(key);
                Fail(error);
                yield break;
            }

            Directory.CreateDirectory(_downloadDir);
            var zip = Path.Combine(_downloadDir, $"nexus-{mod.ModId}-{file.FileId}.zip");
            CurrentTask = $"Downloading {mod.Name} {file.Version}…";
            yield return Download(url, zip, e => error = e);
            if (error != null)
            {
                _inProgress.Remove(key);
                TryDeleteFile(zip);
                Fail($"Download of {mod.Name} failed: {error}");
                yield break;
            }

            if (!IsZipFile(zip))
            {
                _inProgress.Remove(key);
                TryDeleteFile(zip);
                Fail($"{file.Name} isn't a .zip archive (probably .7z or .rar), so it can't be installed here. " +
                     "Download it on Nexus Mods and install it by hand.");
                yield break;
            }

            PackageFiles.ZipInfo info = null;
            var done = 0;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { info = PackageFiles.InspectZip(zip); }
                finally { Interlocked.Exchange(ref done, 1); }
            });
            while (Volatile.Read(ref done) == 0)
                yield return null;
            _inProgress.Remove(key);

            if (info.Error != null)
            {
                TryDeleteFile(zip);
                Fail($"{mod.Name}: {info.Error}");
                yield break;
            }

            var owner = PackageFiles.SanitizeName(mod.Uploader?.Name ?? mod.Author, "Nexus");
            // Already installed under another name (e.g. from Thunderstore): install over that copy, so it's one mod
            // and anything that depends on it by name still finds it.
            var copy = FindInstalledCopy(mod);
            if (copy != null && (info.IsLoose || string.Equals(copy.Name, info.Manifest.Name, StringComparison.OrdinalIgnoreCase)))
                owner = copy.Owner;
            if (info.IsLoose)
            {
                info.Manifest.Name = copy?.Name ?? PackageFiles.SanitizeName(mod.Name, "NexusMod" + mod.ModId);
                info.Manifest.Version = PackageFiles.NormalizeVersion(!string.IsNullOrEmpty(file.Version) ? file.Version : mod.Version);
                info.Manifest.Description = Shorten(mod.Summary, 250);
                info.Manifest.WebsiteUrl = NexusClient.ModPageUrl(mod.ModId);
            }
            else
            {
                // A Thunderstore-style package: its manifest names the author's website. Record the Nexus page
                // instead, so the mod is known to come from Nexus Mods (labels, update checks, the Nexus tab).
                info.Manifest.WebsiteUrl = NexusClient.ModPageUrl(mod.ModId);
                info.RewriteManifest = true;
            }

            var fullName = $"{owner}-{info.Manifest.Name}";

            // Already installed at this version or a newer one: ask before replacing it. Newer files just install
            // (that's an update). Packages keep their own website, so this is the first point we can tell.
            if (_installed.TryGetValue(fullName, out var current) &&
                PendingFor(fullName)?.Action != ChangeAction.Uninstall &&
                !IsNewer(info.Manifest.Version, current))
            {
                CurrentTask = null;
                if (ReinstallPrompt != null && ReinstallPrompt.Zip != zip) TryDeleteFile(ReinstallPrompt.Zip); // a newer request replaces an unanswered one
                ReinstallPrompt = new NexusReinstallPrompt
                {
                    ModName = mod.Name, Zip = zip, Info = info, Owner = owner,
                    InstalledVersion = current.Version, NewVersion = info.Manifest.Version, InstalledEnabled = current.Enabled,
                };
                Plugin.Log.LogInfo($"{mod.Name} v{current.Version} is already installed; asking before installing v{info.Manifest.Version}.");
                yield break;
            }

            yield return FinishNexusInstall(mod.Name, zip, info, owner);
        }

        /// <summary>The checks after "is it already installed": same mod under another name, then missing dependencies.</summary>
        private IEnumerator FinishNexusInstall(string modName, string zip, PackageFiles.ZipInfo info, string owner)
        {
            var fullName = $"{owner}-{info.Manifest.Name}";
            var duplicate = FindByDlls(info.Dlls, except: fullName);
            if (duplicate != null)
            {
                TryDeleteFile(zip);
                Fail($"{modName} looks like it's already installed as {duplicate.FullName} (same .dll). " +
                     "Uninstall that one first so the mod doesn't load twice.");
                yield break;
            }

            // Packages made for Thunderstore list their dependencies; ask before installing anything that's missing.
            if (!info.IsLoose && (info.Manifest.Dependencies?.Count ?? 0) > 0)
            {
                if (_client.State != Thunderstore.LoadState.Ready)
                {
                    CurrentTask = $"Checking {modName}'s dependencies on Thunderstore…";
                    _client.EnsureLoaded();
                    while (_client.State == Thunderstore.LoadState.NotLoaded || _client.IsBusy) yield return null;
                }
                var missing = MissingDependencies(info.Manifest);
                if (missing.Count > 0)
                {
                    CurrentTask = null;
                    if (DependencyPrompt != null && DependencyPrompt.Zip != zip) TryDeleteFile(DependencyPrompt.Zip); // a newer install replaces an unanswered one
                    DependencyPrompt = new NexusDependencyPrompt
                    {
                        ModName = modName, Zip = zip, Info = info, Owner = owner, Missing = missing,
                    };
                    Plugin.Log.LogInfo($"{modName} needs mods that aren't installed: {string.Join(", ", missing.Select(m => m.Dependency))}");
                    yield break;
                }
            }

            CurrentTask = null;
            ImportLocal(zip, info, owner, installDependencies: false, deleteZipWhenDone: true);
        }

        /// <summary>A downloaded Nexus Mods file waiting for the player to decide about its missing dependencies.</summary>
        public class NexusDependencyPrompt
        {
            public string ModName, Zip, Owner;
            public PackageFiles.ZipInfo Info;
            public List<(string Dependency, bool Found)> Missing;
            public bool AnyFound => Missing.Any(m => m.Found);
        }

        /// <summary>Set while a Nexus install is paused to ask about missing dependencies (shown in the Mods window).</summary>
        public NexusDependencyPrompt DependencyPrompt { get; private set; }

        /// <summary>Finishes the paused install, with or without the dependencies Thunderstore has.</summary>
        public void AnswerDependencyPrompt(bool installDependencies)
        {
            var p = DependencyPrompt;
            if (p == null) return;
            DependencyPrompt = null;
            ImportLocal(p.Zip, p.Info, p.Owner, installDependencies && p.AnyFound, deleteZipWhenDone: true);
        }

        /// <summary>Drops the paused install and its download.</summary>
        public void CancelDependencyPrompt()
        {
            var p = DependencyPrompt;
            if (p == null) return;
            DependencyPrompt = null;
            TryDeleteFile(p.Zip);
            Plugin.Log.LogInfo($"Cancelled installing {p.ModName}.");
        }

        /// <summary>True when <paramref name="version"/> is newer than what's installed (unknown installed version counts as older).</summary>
        private static bool IsNewer(string version, InstalledPackage installed) =>
            string.IsNullOrEmpty(installed.Version) ||
            PackageFiles.CompareVersions(PackageFiles.NormalizeVersion(version), PackageFiles.NormalizeVersion(installed.Version)) > 0;

        /// <summary>A downloaded Nexus Mods file that's the same version as, or older than, the installed copy.</summary>
        public class NexusReinstallPrompt
        {
            public string ModName, Zip, Owner, InstalledVersion, NewVersion;
            public bool InstalledEnabled;
            public PackageFiles.ZipInfo Info;
            public bool SameVersion =>
                PackageFiles.CompareVersions(PackageFiles.NormalizeVersion(NewVersion), PackageFiles.NormalizeVersion(InstalledVersion)) == 0;
        }

        /// <summary>Set while a Nexus install is paused to ask whether to reinstall or downgrade (shown in the Mods window).</summary>
        public NexusReinstallPrompt ReinstallPrompt { get; private set; }

        /// <summary>Goes ahead (replacing the installed copy) or drops the download.</summary>
        public void AnswerReinstallPrompt(bool install)
        {
            var p = ReinstallPrompt;
            if (p == null) return;
            ReinstallPrompt = null;
            if (install)
            {
                Plugin.Log.LogInfo($"Replacing {p.ModName} v{p.InstalledVersion} with v{p.NewVersion}.");
                _host.StartCoroutine(FinishNexusInstall(p.ModName, p.Zip, p.Info, p.Owner));
            }
            else
            {
                TryDeleteFile(p.Zip);
                Plugin.Log.LogInfo($"Kept {p.ModName} v{p.InstalledVersion}.");
            }
        }

        private static bool IsZipFile(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                    return fs.ReadByte() == 'P' && fs.ReadByte() == 'K';
            }
            catch (IOException) { return false; }
        }

        private static string Shorten(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s ?? "" : s.Substring(0, max - 1) + "…";
    }
}
