using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace InGameModBrowser.Shared
{
    /// <summary>
    /// Keeps an r2modman / Thunderstore Mod Manager profile's mods.yml in step with BepInEx/plugins,
    /// so mods managed from inside the game show up correctly in the mod manager.
    /// Works on the text line by line so entries written by r2modman are preserved exactly.
    /// </summary>
    public static class R2ModmanProfile
    {
        public const string BackupSuffix = ".ingamemodmanager.bak";

        // Top-level "name:" of an entry (two-space indent); nested/folded lines are indented further.
        private static readonly Regex EntryName = new Regex(@"^  name:[ \t]*['""]?([^'""\r\n]+?)['""]?[ \t]*\r?$", RegexOptions.Multiline);
        private static readonly Regex EnabledLine = new Regex(@"^  enabled:[ \t]*(true|false)[ \t]*(\r?)$", RegexOptions.Multiline);

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        /// <summary>mods.yml next to the BepInEx folder, or null when not running from a mod manager profile.</summary>
        public static string FindModsYml(string bepInExRoot)
        {
            var profileDir = Path.GetDirectoryName(Path.GetFullPath(bepInExRoot).TrimEnd('\\', '/'));
            if (profileDir == null) return null;
            var path = Path.Combine(profileDir, "mods.yml");
            return File.Exists(path) ? path : null;
        }

        public static HashSet<string> ListedPackages(string modsYmlText) =>
            new HashSet<string>(
                EntryName.Matches(modsYmlText).Cast<Match>().Select(m => m.Groups[1].Value.Trim()),
                StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Adds an entry for every enabled Owner-Name folder in plugins that has a manifest.json but isn't
        /// listed yet. Existing entries are never modified. Returns the names added.
        /// </summary>
        public static List<string> Sync(string modsYml, string pluginsDir, Action<string> warn = null)
        {
            var text = File.ReadAllText(modsYml);
            var listed = ListedPackages(text);
            var added = new List<string>();
            var entries = new StringBuilder();

            foreach (var dir in Directory.GetDirectories(pluginsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var folder = Path.GetFileName(dir);
                if (!PackageFiles.TrySplitFullName(folder, out var owner, out var packageName) || listed.Contains(folder))
                    continue;

                var manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;

                var manifest = PackageFiles.ReadManifest(manifestPath);
                if (manifest == null)
                {
                    warn?.Invoke($"Not adding {folder} to mods.yml: unreadable manifest.json");
                    continue;
                }

                // File times come from the zip, so use the folder's creation time as the install time.
                entries.Append(Entry(folder, owner, packageName, manifest, Directory.GetCreationTimeUtc(dir)));
                added.Add(folder);
            }

            if (added.Count == 0) return added;

            var trimmed = text.Trim();
            var updated = trimmed.Length == 0 || trimmed == "[]"
                ? entries.ToString()
                : text.TrimEnd('\r', '\n') + "\n" + entries;

            WriteSafely(modsYml, updated);
            return added;
        }

        /// <summary>Removes a package's entry. Returns false if it wasn't listed.</summary>
        public static bool RemoveEntry(string modsYml, string fullName)
        {
            var blocks = SplitEntries(File.ReadAllText(modsYml), out var header);
            var kept = blocks.Where(b => !IsEntryFor(b, fullName)).ToList();
            if (kept.Count == blocks.Count) return false;

            var body = header + string.Concat(kept);
            WriteSafely(modsYml, body.Trim().Length == 0 ? "[]\n" : body);
            return true;
        }

        /// <summary>Sets a package's "enabled" flag. Returns false if it wasn't listed.</summary>
        public static bool SetEnabled(string modsYml, string fullName, bool enabled)
        {
            var blocks = SplitEntries(File.ReadAllText(modsYml), out var header);
            var changed = false;
            for (var i = 0; i < blocks.Count; i++)
            {
                if (!IsEntryFor(blocks[i], fullName)) continue;
                blocks[i] = EnabledLine.Replace(blocks[i], m => $"  enabled: {(enabled ? "true" : "false")}{m.Groups[2].Value}", 1);
                changed = true;
            }
            if (!changed) return false;

            WriteSafely(modsYml, header + string.Concat(blocks));
            return true;
        }

        /// <summary>Splits the top-level YAML list into entry blocks (each starts with "- " at column 0).</summary>
        private static List<string> SplitEntries(string text, out string header)
        {
            var blocks = new List<string>();
            var headerSb = new StringBuilder();
            StringBuilder current = null;

            foreach (var line in SplitKeepingNewlines(text))
            {
                if (line.StartsWith("- "))
                {
                    if (current != null) blocks.Add(current.ToString());
                    current = new StringBuilder();
                }
                (current ?? headerSb).Append(line);
            }
            if (current != null) blocks.Add(current.ToString());

            header = headerSb.ToString().Trim() == "[]" ? "" : headerSb.ToString();
            return blocks;
        }

        private static IEnumerable<string> SplitKeepingNewlines(string text)
        {
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') continue;
                yield return text.Substring(start, i - start + 1);
                start = i + 1;
            }
            if (start < text.Length) yield return text.Substring(start) + "\n";
        }

        private static bool IsEntryFor(string block, string fullName)
        {
            var m = EntryName.Match(block);
            return m.Success && string.Equals(m.Groups[1].Value.Trim(), fullName, StringComparison.OrdinalIgnoreCase);
        }

        private static string Entry(string fullName, string owner, string packageName, PackageManifest manifest, DateTime installedUtc)
        {
            var dependencies = manifest.Dependencies?.Where(d => !string.IsNullOrEmpty(d)).ToArray() ?? Array.Empty<string>();
            ParseVersion(manifest.Version ?? "0.0.0", out var major, out var minor, out var patch);
            var installedAt = new DateTimeOffset(installedUtc).ToUnixTimeMilliseconds();

            var sb = new StringBuilder();
            sb.Append("- manifestVersion: 1\n");
            sb.Append("  name: ").Append(fullName).Append('\n');
            sb.Append("  authorName: ").Append(Quote(owner)).Append('\n');
            sb.Append("  websiteUrl: ").Append(Quote($"https://thunderstore.io/c/valheim/p/{owner}/{packageName}/")).Append('\n');
            sb.Append("  displayName: ").Append(Quote(manifest.Name ?? packageName)).Append('\n');
            sb.Append("  description: ").Append(Quote(manifest.Description)).Append('\n');
            sb.Append("  gameVersion: '0'\n");
            sb.Append("  networkMode: both\n");
            sb.Append("  packageType: other\n");
            sb.Append("  installMode: managed\n");
            sb.Append("  installedAtTime: ").Append(installedAt).Append('\n');
            sb.Append("  loaders: []\n");
            if (dependencies.Length == 0)
            {
                sb.Append("  dependencies: []\n");
            }
            else
            {
                sb.Append("  dependencies:\n");
                foreach (var d in dependencies) sb.Append("    - ").Append(Quote(d)).Append('\n');
            }
            sb.Append("  incompatibilities: []\n");
            sb.Append("  optionalDependencies: []\n");
            sb.Append("  versionNumber:\n");
            sb.Append("    major: ").Append(major).Append('\n');
            sb.Append("    minor: ").Append(minor).Append('\n');
            sb.Append("    patch: ").Append(patch).Append('\n');
            sb.Append("  enabled: true\n");
            sb.Append("  onlineSource: true\n");
            sb.Append("  trustedPackage: false\n");
            return sb.ToString();
        }

        /// <summary>YAML single-quoted scalar on one line.</summary>
        private static string Quote(string s)
        {
            var oneLine = Regex.Replace(s ?? "", @"\s*[\r\n]+\s*", " ").Trim();
            return "'" + oneLine.Replace("'", "''") + "'";
        }

        private static void ParseVersion(string v, out int major, out int minor, out int patch)
        {
            var parts = v.Split('.');
            major = parts.Length > 0 && int.TryParse(parts[0], out var a) ? a : 0;
            minor = parts.Length > 1 && int.TryParse(parts[1], out var b) ? b : 0;
            patch = parts.Length > 2 && int.TryParse(parts[2], out var c) ? c : 0;
        }

        /// <summary>Backs up the current file, writes to a temp file, then swaps it in.</summary>
        private static void WriteSafely(string path, string content)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);
            File.Copy(path, path + BackupSuffix, overwrite: true);
            File.Copy(tmp, path, overwrite: true);
            File.Delete(tmp);
        }
    }
}
