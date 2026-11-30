using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace InGameModBrowser.Shared
{
    // Shared by the plugin and the preloader patcher. Must not use Unity or Newtonsoft.Json: the patcher
    // runs before plugins load, and loading Newtonsoft that early could shadow a newer copy a mod ships.

    [DataContract]
    public class PackageManifest
    {
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "version_number")] public string Version;
        [DataMember(Name = "description")] public string Description;
        [DataMember(Name = "website_url")] public string WebsiteUrl;
        [DataMember(Name = "dependencies")] public List<string> Dependencies;
    }

    /// <summary>A Thunderstore package found in the BepInEx folder.</summary>
    public class InstalledPackage
    {
        public string FullName;
        public string Owner;
        public string Name;
        public string Version;
        public string Description;
        public string[] Dependencies = Array.Empty<string>();
        public bool Enabled;
    }

    /// <summary>File-level operations on installed packages, using r2modman's layout and conventions.</summary>
    public static class PackageFiles
    {
        /// <summary>BepInEx subfolders that hold per-package Owner-Name folders.</summary>
        public static readonly string[] PackageDirs = { "plugins", "patchers", "monomod" };

        /// <summary>r2modman disables a mod by appending this to every file name.</summary>
        public const string DisabledSuffix = ".old";

        private static readonly Regex PackageFolder = new Regex(@"^([A-Za-z0-9_]+)-([A-Za-z0-9_]+)$");

        public static bool TrySplitFullName(string fullName, out string owner, out string name)
        {
            var m = PackageFolder.Match(fullName ?? "");
            owner = m.Success ? m.Groups[1].Value : null;
            name = m.Success ? m.Groups[2].Value : null;
            return m.Success;
        }

        /// <summary>"Owner-Name-1.2.3" → "Owner-Name".</summary>
        public static string FullNameFromDependency(string dependency)
        {
            var i = dependency.LastIndexOf('-');
            return i > 0 ? dependency.Substring(0, i) : dependency;
        }

        /// <summary>All Owner-Name packages under BepInEx/plugins, enabled or disabled.</summary>
        public static List<InstalledPackage> ReadInstalled(string bepInExRoot)
        {
            var result = new List<InstalledPackage>();
            var plugins = Path.Combine(bepInExRoot, "plugins");
            if (!Directory.Exists(plugins)) return result;

            foreach (var dir in Directory.GetDirectories(plugins))
            {
                var folder = Path.GetFileName(dir);
                if (!TrySplitFullName(folder, out var owner, out var name)) continue;

                var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                if (files.Length == 0) continue;

                var manifestPath = new[] { "manifest.json", "manifest.json" + DisabledSuffix }
                    .Select(f => Path.Combine(dir, f)).FirstOrDefault(File.Exists);
                var manifest = manifestPath != null ? ReadManifest(manifestPath) : null;

                result.Add(new InstalledPackage
                {
                    FullName = folder,
                    Owner = owner,
                    Name = manifest?.Name ?? name,
                    Version = manifest?.Version,
                    Description = manifest?.Description ?? "",
                    Dependencies = manifest?.Dependencies?.Where(d => !string.IsNullOrEmpty(d)).ToArray() ?? Array.Empty<string>(),
                    Enabled = files.Any(f => !f.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase)),
                });
            }
            return result;
        }

        public static PackageManifest ReadManifest(string path)
        {
            try
            {
                // Round-trip through a string to drop any BOM the author's editor added.
                var bytes = Encoding.UTF8.GetBytes(File.ReadAllText(path));
                using (var ms = new MemoryStream(bytes))
                    return (PackageManifest)new DataContractJsonSerializer(typeof(PackageManifest)).ReadObject(ms);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Extracts a Thunderstore zip the way r2modman does: plugins/, patchers/, monomod/ → BepInEx/&lt;dir&gt;/Owner-Name/…,
        /// config/ → BepInEx/config/ (existing files kept), core/ ignored, anything else → BepInEx/plugins/Owner-Name/.
        /// </summary>
        public static void Extract(string zipPath, string fullName, string bepInExRoot, string stripPrefix = null)
        {
            var root = Path.GetFullPath(bepInExRoot).TrimEnd('\\', '/');
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName.Replace('\\', '/');
                    if (stripPrefix != null)
                    {
                        if (!name.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        name = name.Substring(stripPrefix.Length);
                    }
                    var target = MapEntry(name, fullName, root, out var isConfig);
                    if (target == null) continue;

                    var full = Path.GetFullPath(target);
                    if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Unsafe path in archive: {entry.FullName}");

                    if (isConfig && File.Exists(full)) continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    entry.ExtractToFile(full, overwrite: true);
                }
            }
        }

        /// <summary>What a mod zip on disk contains, read without extracting it.</summary>
        public class ZipInfo
        {
            public PackageManifest Manifest;
            public string StripPrefix;     // "Folder/" when the zip wraps everything in one top-level folder
            public string SuggestedOwner;  // from a Thunderstore download name: Owner-Name-1.2.3.zip
            public string Error;
        }

        private static readonly Regex ThunderstoreZipName = new Regex(@"^([A-Za-z0-9_]+)-([A-Za-z0-9_]+)-\d+\.\d+\.\d+$");
        public static readonly Regex ValidNamePart = new Regex(@"^[A-Za-z0-9_]+$");

        /// <summary>
        /// Reads manifest.json from a Thunderstore-style zip: at the root, or inside a single top-level folder
        /// (what you get from zipping a mod's folder).
        /// </summary>
        public static ZipInfo InspectZip(string zipPath)
        {
            var info = new ZipInfo();
            try
            {
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    var manifests = zip.Entries
                        .Select(e => e.FullName.Replace('\\', '/'))
                        .Where(n => n.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase) &&
                                    (n.Length == "manifest.json".Length || n[n.Length - "manifest.json".Length - 1] == '/'))
                        .ToList();
                    var path = manifests.FirstOrDefault(n => n.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                               ?? (manifests.Count(n => n.Count(c => c == '/') == 1) == 1 ? manifests.First(n => n.Count(c => c == '/') == 1) : null);
                    if (path == null)
                    {
                        info.Error = manifests.Count == 0
                            ? "This zip has no manifest.json, so it isn't a Thunderstore mod package."
                            : "Couldn't tell which manifest.json in this zip belongs to the mod.";
                        return info;
                    }
                    if (path.Contains("/")) info.StripPrefix = path.Substring(0, path.Length - "manifest.json".Length);

                    var entry = zip.Entries.First(e => e.FullName.Replace('\\', '/') == path);
                    using (var reader = new StreamReader(entry.Open()))
                    {
                        var bytes = Encoding.UTF8.GetBytes(reader.ReadToEnd()); // drops any BOM
                        using (var ms = new MemoryStream(bytes))
                            info.Manifest = (PackageManifest)new DataContractJsonSerializer(typeof(PackageManifest)).ReadObject(ms);
                    }
                }
            }
            catch (Exception e)
            {
                info.Error = $"Couldn't read this zip: {e.Message}";
                return info;
            }

            if (info.Manifest == null || string.IsNullOrEmpty(info.Manifest.Name))
                info.Error = "manifest.json has no mod name.";
            else if (!ValidNamePart.IsMatch(info.Manifest.Name))
                info.Error = $"The mod name \"{info.Manifest.Name}\" may only use letters, digits and _.";

            var m = ThunderstoreZipName.Match(Path.GetFileNameWithoutExtension(zipPath));
            if (m.Success && info.Manifest != null && string.Equals(m.Groups[2].Value, info.Manifest.Name, StringComparison.OrdinalIgnoreCase))
                info.SuggestedOwner = m.Groups[1].Value;
            return info;
        }

        public static string MapEntry(string entryName, string fullName, string root, out bool isConfig)
        {
            isConfig = false;
            var p = entryName.Replace('\\', '/');
            if (p.Length == 0 || p.EndsWith("/")) return null;
            if (p.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase)) p = p.Substring("BepInEx/".Length);

            var slash = p.IndexOf('/');
            var first = slash >= 0 ? p.Substring(0, slash).ToLowerInvariant() : "";
            var rest = slash >= 0 ? p.Substring(slash + 1) : p;

            switch (first)
            {
                case "plugins":
                case "patchers":
                case "monomod":
                    return Path.Combine(root, first, fullName, rest);
                case "config":
                    isConfig = true;
                    return Path.Combine(root, "config", rest);
                case "core":
                    return null;
                default:
                    return Path.Combine(root, "plugins", fullName, p);
            }
        }

        /// <summary>Deletes the package's folders. Config files are left alone, like r2modman.</summary>
        public static void Delete(string bepInExRoot, string fullName)
        {
            var dirs = PackageFolders(bepInExRoot, fullName);
            // All or nothing: if any file is still in use, leave the package intact instead of half-deleting it.
            EnsureNotLocked(dirs);
            foreach (var dir in dirs)
                Directory.Delete(dir, recursive: true);
        }

        /// <summary>Throws IOException naming the first file another process still has open.</summary>
        public static void EnsureNotLocked(IEnumerable<string> dirs)
        {
            foreach (var dir in dirs)
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attr = File.GetAttributes(file);
                    if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
                    using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    throw new IOException($"{Path.GetFileName(file)} is in use", e);
                }
            }
        }

        /// <summary>Disables by appending ".old" to every file (r2modman's convention); enabling strips it.</summary>
        public static void SetEnabled(string bepInExRoot, string fullName, bool enabled)
        {
            var dirs = PackageFolders(bepInExRoot, fullName);
            EnsureNotLocked(dirs);
            foreach (var dir in dirs)
            {
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var isDisabled = file.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);
                    string target;
                    if (enabled && isDisabled) target = file.Substring(0, file.Length - DisabledSuffix.Length);
                    else if (!enabled && !isDisabled) target = file + DisabledSuffix;
                    else continue;

                    if (File.Exists(target)) File.Delete(target);
                    File.Move(file, target);
                }
            }
        }

        private static IEnumerable<string> PackageFolders(string bepInExRoot, string fullName)
        {
            if (!TrySplitFullName(fullName, out _, out _))
                throw new ArgumentException($"Not a package name: {fullName}");
            return PackageDirs.Select(d => Path.Combine(bepInExRoot, d, fullName)).Where(Directory.Exists).ToList();
        }

        /// <summary>Compares dotted numeric versions; negative when a &lt; b.</summary>
        public static int CompareVersions(string a, string b)
        {
            var pa = (a ?? "").Split('.');
            var pb = (b ?? "").Split('.');
            for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                var x = i < pa.Length && int.TryParse(pa[i], out var xi) ? xi : 0;
                var y = i < pb.Length && int.TryParse(pb[i], out var yi) ? yi : 0;
                if (x != y) return x.CompareTo(y);
            }
            return 0;
        }
    }
}
