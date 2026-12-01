using System;
using System.Collections;
using System.IO;
using System.Threading;
using InGameModBrowser.Nexus;
using InGameModBrowser.Shared;

namespace InGameModBrowser.Install
{
    /// <summary>
    /// Installing from Nexus Mods (Premium members only; Nexus hands out API download links to nobody else).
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

        private IEnumerator NexusRoutine(NexusMod mod, NexusFile file, NexusAuth auth, NexusClient client)
        {
            var key = NexusKey(mod.ModId);
            string error = null, token = null, url = null;

            CurrentTask = $"Asking Nexus Mods for {mod.Name}…";
            yield return auth.WithAccessToken(t => token = t, e => error = e);
            if (error == null)
                yield return client.GetDownloadUrl(mod.ModId, file.FileId, token, u => url = u, e => error = e);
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
            if (info.IsLoose)
            {
                info.Manifest.Name = PackageFiles.SanitizeName(mod.Name, "NexusMod" + mod.ModId);
                info.Manifest.Version = PackageFiles.NormalizeVersion(!string.IsNullOrEmpty(file.Version) ? file.Version : mod.Version);
                info.Manifest.Description = Shorten(mod.Summary, 250);
                info.Manifest.WebsiteUrl = NexusClient.ModPageUrl(mod.ModId);
            }

            var fullName = $"{owner}-{info.Manifest.Name}";
            var duplicate = FindByDlls(info.Dlls, except: fullName);
            if (duplicate != null)
            {
                TryDeleteFile(zip);
                Fail($"{mod.Name} looks like it's already installed as {duplicate.FullName} (same .dll). " +
                     "Uninstall that one first so the mod doesn't load twice.");
                yield break;
            }

            CurrentTask = null;
            ImportLocal(zip, info, owner, installDependencies: false, deleteZipWhenDone: true);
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
